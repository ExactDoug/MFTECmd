using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Serilog;

namespace MFTECmd;

/// <summary>A file the server refused, or one that could not be sent within the attempts allowed.</summary>
internal sealed class UploadException : Exception
{
    public UploadException(string message) : base(message)
    {
    }
}

/// <summary>
/// --upload: sends one scan's files to an upload service, each with PUT {base}/scans/{scan}/{name}.
/// </summary>
/// <remarks>
/// Each request carries a bearer token, the body's length and its SHA-256 (X-Content-SHA256), and asks for
/// 100-continue so that a refusal arrives before a large body is sent. 200 and 201 mean received; a server
/// answers 200 for a file it already has with the same checksum, so a retry is safe. 408, 429, 5xx, 507 and
/// failures to connect are retried after Retry-After or a growing delay. Every other answer is final.
/// </remarks>
internal sealed class InventoryUploader : IDisposable
{
    /// <summary>The variable the token is read from. It is never taken from the command line, which other
    /// users and job logs can see.</summary>
    public const string TokenVariable = "MFTECMD_UPLOAD_TOKEN";

    public const int DefaultAttempts = 6;

    private static readonly TimeSpan LongestDelay = TimeSpan.FromMinutes(10);

    private readonly int _attempts;
    private readonly Uri _base;
    private readonly HttpClient _client;
    private readonly string _token;

    private InventoryUploader(Uri baseUri, string token, string scanId, int attempts)
    {
        _base = baseUri;
        _token = token;
        _attempts = attempts;
        ScanId = scanId;
#if NETFRAMEWORK
        // .NET Framework 4.6.2 does not offer TLS 1.2 unless the system is configured to.
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
#endif
        // Redirects are not followed, so the token goes only to the address given. Each request has its own
        // time limit, sized to its body. The system's proxy settings apply.
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"MFTECmd/{typeof(InventoryUploader).Assembly.GetName().Version}");
    }

    /// <summary>The scan every file of this run is sent under.</summary>
    public string ScanId { get; }

    /// <summary>Delay before attempt n + 1 when the server gives none: 10 s, doubling, at most 5 minutes.</summary>
    public static TimeSpan Backoff(int attempt)
    {
        return TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, attempt - 1)));
    }

    public static bool Retryable(int status)
    {
        return status is 408 or 429 or 507 || status >= 500 && status != 501 && status != 505;
    }

    /// <summary>
    /// Checks the address, token and scan ID before anything is read, so a run that cannot upload stops at once.
    /// </summary>
    public static InventoryUploader Create(string url, string scanId, int attempts, out string problem)
    {
        if (!Uri.TryCreate(url?.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) ||
            !(baseUri.Scheme == Uri.UriSchemeHttps || baseUri.Scheme == Uri.UriSchemeHttp && baseUri.IsLoopback) ||
            baseUri.Query.Length > 0 || baseUri.Fragment.Length > 0 || baseUri.UserInfo.Length > 0)
        {
            // Plain http would expose the token, so it is only for testing on this machine.
            problem = "--upload must be an https:// address (http:// only to this machine), with no query, fragment or user name";
            return null;
        }

        var token = Environment.GetEnvironmentVariable(TokenVariable)?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            problem = $"--upload reads its token from the {TokenVariable} environment variable, which is not set";
            return null;
        }

        foreach (var c in token)
        {
            if (c < '!' || c > '~' || token.Length > 512)
            {
                problem = $"{TokenVariable} does not hold a token: it may use only printable ASCII, without spaces";
                return null;
            }
        }

        string scan;
        if (string.IsNullOrEmpty(scanId))
        {
            scan = Guid.NewGuid().ToString("N");
        }
        else if (Guid.TryParse(scanId, out var guid))
        {
            scan = guid.ToString("N");
        }
        else
        {
            problem = "--scan-id must be a GUID, with or without dashes";
            return null;
        }

        if (attempts < 1 || attempts > 20)
        {
            problem = "--upload-attempts must be from 1 to 20";
            return null;
        }

        problem = null;
        return new InventoryUploader(baseUri, token, scan, attempts);
    }

    /// <summary>Sends one file, retrying from the same bytes. Throws <see cref="UploadException" /> if it is
    /// refused or the attempts run out.</summary>
    public void Put(string name, ArraySegment<byte> body)
    {
        var uri = new Uri(_base, "scans/" + ScanId + "/" + Uri.EscapeDataString(name));
        var sha = Hex(body);
        // Time for the slowest link worth waiting for, 32 KB/s, plus two minutes.
        var limit = TimeSpan.FromSeconds(120 + body.Count / 32768.0);
        Log.Information("Uploading {Name} ({Bytes:N0} bytes)...", name, body.Count);

        string last = null;
        for (var attempt = 1; attempt <= _attempts; attempt++)
        {
            TimeSpan? wait = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, uri);
                request.Content = new ByteArrayContent(body.Array, body.Offset, body.Count);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                request.Headers.Add("X-Content-SHA256", sha);
                request.Headers.ExpectContinue = true;
                using var timeout = new CancellationTokenSource(limit);
                // Only the headers are waited for: the body is read only to explain a refusal, and only its start.
                using var response = _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .GetAwaiter().GetResult();
                using var abort = timeout.Token.Register(response.Dispose);
                var status = (int)response.StatusCode;
                if (status is 200 or 201)
                {
                    Log.Information("\t{Name}: {Answer}", name, status == 200 ? "already received" : "received");
                    return;
                }

                if (status is >= 300 and < 400)
                {
                    throw new UploadException(
                        $"{name} was refused ({status}): the server redirects to another address. Give --upload the final address");
                }

                var detail = Detail(response, _token);
                if (!Retryable(status))
                {
                    throw new UploadException($"{name} was refused ({status}): {detail}");
                }

                last = $"the server answered {status}: {detail}";
                wait = RetryAfter(response);
            }
            catch (UploadException)
            {
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or
                                          WebException)
            {
                if (TlsFailure(e))
                {
                    // A certificate the system does not trust, or no TLS version in common: trying again cannot help.
                    throw new UploadException($"{name} was not sent: the secure connection failed: {Reason(e)}");
                }

                last = e is OperationCanceledException ? $"no answer within {limit.TotalMinutes:N0} minutes" : Reason(e);
            }

            if (attempt == _attempts)
            {
                break;
            }

            var delay = wait ?? Backoff(attempt);
            if (delay > LongestDelay)
            {
                delay = LongestDelay;
            }

            Log.Warning("\t{Name}: {Problem}. Attempt {Next} of {Attempts} in {Seconds:N0} seconds", name, last,
                attempt + 1, _attempts, delay.TotalSeconds);
            Thread.Sleep(delay);
        }

        throw new UploadException($"{name} was not sent after {_attempts} attempts: {last}");
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private static bool TlsFailure(Exception e)
    {
        for (var x = e; x != null; x = x.InnerException)
        {
            // .NET 6 and 9 give an AuthenticationException; .NET Framework a WebException with one of these statuses.
            if (x is AuthenticationException ||
                x is WebException { Status: WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The start of the server's answer, enough to say why, on one line. At most 4 KB is read, so a
    /// broken server cannot make MFTECmd hold a large answer. The token is taken out, in case the server echoes
    /// the request back, since this text goes into job logs.</summary>
    private static string Detail(HttpResponseMessage response, string token)
    {
        try
        {
            using var stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            var buffer = new byte[4096];
            var length = 0;
            int read;
            while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
            {
                length += read;
            }

            var chars = Encoding.UTF8.GetString(buffer, 0, length).ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (char.IsControl(chars[i]))
                {
                    chars[i] = ' ';
                }
            }

            var text = new string(chars).Replace(token, "[token]").Trim();
            return text.Length > 300 ? text.Substring(0, 300) + "..." : text;
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>An exception's messages, innermost last, which is where the socket error is. A message already
    /// given in full is not repeated.</summary>
    private static string Reason(Exception e)
    {
        var text = e.Message.TrimEnd('.');
        for (var inner = e.InnerException; inner != null; inner = inner.InnerException)
        {
            var message = inner.Message.TrimEnd('.');
            if (!text.Contains(message))
            {
                text += ": " + message;
            }
        }

        return text;
    }

    private static string Hex(ArraySegment<byte> body)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(body.Array, body.Offset, body.Count);
        var sb = new StringBuilder(64);
        foreach (var b in hash)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString();
    }
}
