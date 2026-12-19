using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MFT;
using MFT.Attributes;
using MFT.Other;
using RawCopy;
using Serilog;
using File = System.IO.File;
using FileAccess = System.IO.FileAccess;
using FileMode = System.IO.FileMode;
using FileShare = System.IO.FileShare;
using FileStream = System.IO.FileStream;
using MemoryStream = System.IO.MemoryStream;
using Path = System.IO.Path;
using Stream = System.IO.Stream;

namespace MFTECmd;

/// <summary>
/// --inv: the compact inventory of in-use files, written with <see cref="MftScanner" /> so that memory does not
/// grow with the number of records.
/// </summary>
/// <remarks>
/// Writes two files. The Arrow file appears only once it is complete; until then it has a .partial suffix, and a
/// failed run deletes it. The JSON manifest beside it is written either way and says whether the run completed,
/// with the counts a reader needs to judge the result. With --upload the same two are made in memory and sent
/// instead (<see cref="Upload" />).
/// </remarks>
internal static class InventoryExport
{
    public const string Profile = "inventory";
    public const int ProfileVersion = 1;

    /// <summary>What the manifest says until the run ends, so a run that was killed is not taken as complete.</summary>
    private const string Unfinished = "The run did not finish.";

    private static readonly HashSet<AttributeType> Needed = new()
    {
        AttributeType.StandardInformation, AttributeType.FileName, AttributeType.Data, AttributeType.ReparsePoint
    };

    public static bool Run(string source, string outputDirectory, MftArrowCompression compression)
    {
        var started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var name = Name(started);
        var arrowPath = Path.Combine(outputDirectory, name + ".arrow");
        var partialPath = arrowPath + ".partial";
        var manifestPath = Path.Combine(outputDirectory, name + ".json");
        var manifest = NewManifest(source, name, compression, started);

        try
        {
            EnsureDirectory(outputDirectory);
        }
        catch (Exception e)
        {
            // Without the directory there is nowhere to put a manifest either.
            Log.Error(e, "Cannot use the output directory {Directory}. Error: {Message}", outputDirectory, e.Message);
            return false;
        }

        // Creating the manifest first claims the file names. A second run started in the same second stops here,
        // before it can touch the first run's files.
        try
        {
            using var claim = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = new UTF8Encoding(false).GetBytes(manifest.ToString());
            claim.Write(bytes, 0, bytes.Length);
        }
        catch (Exception e)
        {
            Log.Error(e, "Cannot create the manifest {ManifestPath}; another run may have started in the same second. Error: {Message}",
                manifestPath, e.Message);
            return false;
        }

        var completed = Export(source, compression, manifest, started, clock, new FileSink(partialPath, arrowPath),
            out var written);
        try
        {
            File.WriteAllText(manifestPath, manifest.ToString(), new UTF8Encoding(false));
        }
        catch (Exception e)
        {
            // The manifest is what says the Arrow file can be trusted, so a run without one has failed.
            Log.Error(e, "Could not write the manifest {ManifestPath}. Error: {Message}", manifestPath, e.Message);
            completed = false;
        }

        Log.Information("");
        Log.Information("Inventory {Result}: {Rows:N0} rows in {Seconds:N1} seconds, peak working set {Peak:N0} MB",
            completed ? "complete" : "FAILED", written, clock.Elapsed.TotalSeconds,
            Process.GetCurrentProcess().PeakWorkingSet64 / 1048576);
        Log.Information("\tManifest: {ManifestPath}", manifestPath);
        return completed;
    }

    /// <summary>
    /// --upload: makes the inventory in memory and sends the Arrow file, then the manifest, so that nothing is
    /// written to disk and a retry resends the same bytes. Ends with one JSON status line on standard output.
    /// </summary>
    public static bool Upload(string source, InventoryUploader uploader, MftArrowCompression compression)
    {
        var started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        var name = Name(started);
        var manifest = NewManifest(source, name, compression, started);
        var sink = new MemorySink();

        var completed = Export(source, compression, manifest, started, clock, sink, out var written);
        var error = completed ? null : manifest.Get("error") as string;
        var scanSeconds = clock.Elapsed.TotalSeconds;
        long sent = 0;
        var arrowReceived = false;
        if (completed)
        {
            // A failed inventory is not sent: the server would refuse a manifest whose Arrow file it does not have.
            try
            {
                var arrow = sink.Bytes;
                uploader.Put(name + ".arrow", arrow);
                sent += arrow.Count;
                arrowReceived = true;
                var manifestBytes = new UTF8Encoding(false).GetBytes(manifest.ToString());
                uploader.Put(name + ".json", new ArraySegment<byte>(manifestBytes));
                sent += manifestBytes.Length;
            }
            catch (UploadException e)
            {
                error = e.Message;
                if (arrowReceived)
                {
                    // The service now holds this scan's inventory without its manifest, and a new run makes new
                    // file names, which it would refuse as a second inventory.
                    error += ". The Arrow file was received, so run again with a new --scan-id";
                }

                Log.Error("Upload failed: {Message}", error);
                completed = false;
            }
        }

        var self = Process.GetCurrentProcess();
        Log.Information("");
        Log.Information("Inventory {Result}: {Rows:N0} rows, {Bytes:N0} bytes sent in {Seconds:N1} seconds, peak working set {Peak:N0} MB",
            completed ? "uploaded" : "FAILED", written, sent, clock.Elapsed.TotalSeconds,
            self.PeakWorkingSet64 / 1048576);

        var status = new Json();
        status.Add("status", completed ? "uploaded" : "failed");
        status.Add("scan", uploader.ScanId);
        status.Add("computer", Environment.MachineName);
        status.Add("rows", written);
        status.Add("bytesSent", sent);
        status.Add("scanSeconds", Math.Round(scanSeconds, 1));
        status.Add("totalSeconds", Math.Round(clock.Elapsed.TotalSeconds, 1));
        status.Add("peakWorkingSetBytes", self.PeakWorkingSet64);
        status.Add("error", error);
        WriteStatus(status);
        return completed;
    }

    /// <summary>Whether this run has printed its upload status line.</summary>
    public static bool StatusWritten { get; private set; }

    /// <summary>The status line for an upload that could not start.</summary>
    public static void UploadNotStarted(string scanId, string error)
    {
        var status = new Json();
        status.Add("status", "failed");
        status.Add("scan", scanId);
        status.Add("computer", Environment.MachineName);
        status.Add("error", error);
        WriteStatus(status);
    }

    private static void WriteStatus(Json status)
    {
        Console.Out.WriteLine(status.ToLine());
        StatusWritten = true;
    }

    private static string Name(DateTimeOffset started)
    {
        return $"{started:yyyyMMddHHmmss}_MFTECmd_$MFT_Inventory";
    }

    private static string Exporter => $"MFTECmd {Assembly.GetExecutingAssembly().GetName().Version}";

    /// <summary>The manifest as it stands until the run ends, so a run that was killed is not taken as complete.</summary>
    private static Json NewManifest(string source, string name, MftArrowCompression compression,
        DateTimeOffset started)
    {
        var manifest = new Json();
        manifest.Add("profile", Profile);
        manifest.Add("profileVersion", ProfileVersion);
        manifest.Add("exporter", Exporter);
        manifest.Add("completed", false);
        manifest.Add("error", Unfinished);
        manifest.Add("source", source);
        manifest.Add("computer", Environment.MachineName);
        manifest.Add("arrowFile", name + ".arrow");
        manifest.Add("compression", compression.ToString());
        manifest.Add("scanStartedUtc", started.ToString("o", CultureInfo.InvariantCulture));
        return manifest;
    }

    /// <summary>
    /// Reads source and writes its inventory to sink, filling in the rest of manifest. Returns whether the
    /// inventory is complete, which manifest's completed and error also say.
    /// </summary>
    private static bool Export(string source, MftArrowCompression compression, Json manifest, DateTimeOffset started,
        Stopwatch clock, IArrowSink sink, out long written)
    {
        var mft = new Json();
        var rows = new Json();
        MftScanner scanner = null;
        long streamRows = 0, unknownPath = 0, unknownSize = 0, unknownAllocated = 0, nameless = 0;
        written = 0;
        try
        {
            using var stream = Open(source, out var live);
            manifest.Add("sourceKind", live ? "volume" : "file");
            manifest.Add("volume", live ? VolumeInfo(source) : null);

            Log.Information("Reading {Source} for folder names (pass 1 of 2)...", source);
            scanner = new MftScanner(stream, Needed);
            var firstPass = clock.Elapsed.TotalSeconds;
            manifest.Add("firstPassSeconds", Math.Round(firstPass, 1));
            Log.Information(
                "\tFound {InUse:N0} in-use records, {Folders:N0} folders and {Extensions:N0} extension records in {Seconds:N1} seconds",
                scanner.InUseCount, scanner.FolderCount, scanner.ExtensionRecordCount, firstPass);

            var metadata = new Dictionary<string, string>
            {
                ["mftecmd.profile"] = Profile,
                ["mftecmd.profile_version"] = ProfileVersion.ToString(CultureInfo.InvariantCulture),
                ["mftecmd.exporter"] = Exporter,
                ["mftecmd.source"] = source,
                ["mftecmd.scan_started_utc"] = started.ToString("o", CultureInfo.InvariantCulture)
            };

            Log.Information("Writing {Target} (pass 2 of 2)...", sink.Name);
            using (var writer = new InventoryArrowWriter(sink.Open(scanner.InUseCount), sink.LeaveOpen, metadata,
                       compression))
            {
                foreach (var record in scanner.GetInUseRecords())
                {
                    var before = writer.Rows;
                    WriteRecord(writer, scanner, record, ref streamRows, ref unknownPath, ref unknownSize,
                        ref unknownAllocated);
                    if (writer.Rows == before)
                    {
                        nameless++;
                    }
                }

                writer.Complete();
                written = writer.Rows;
            }

            sink.Completed();
            manifest.Set("completed", true);
            manifest.Set("error", null);
        }
        catch (Exception e)
        {
            Log.Error(e, "Error writing the inventory. Error: {Message}", e.Message);
            manifest.Set("error", e.Message);
            sink.Failed();
        }

        if (scanner != null)
        {
            mft.Add("recordSize", scanner.RecordSize);
            mft.Add("records", scanner.RecordCount);
            mft.Add("inUse", scanner.InUseCount);
            mft.Add("folders", scanner.FolderCount);
            mft.Add("extensionRecords", scanner.ExtensionRecordCount);
            mft.Add("badRecords", scanner.BadRecordCount);
            mft.Add("unreadableRecords", scanner.UnreadableRecordCount);
            mft.Add("incompleteRecords", scanner.IncompleteRecordCount);
            mft.Add("recordsWithoutName", nameless);
            mft.Add("unresolvedFolders", scanner.UnresolvedFolderCount);
            manifest.Add("mft", mft);
        }

        rows.Add("total", written);
        rows.Add("streamRows", streamRows);
        rows.Add("unknownParentPath", unknownPath);
        rows.Add("unknownFileSize", unknownSize);
        rows.Add("unknownAllocatedSize", unknownAllocated);
        manifest.Add("rows", rows);

        var self = Process.GetCurrentProcess();
        manifest.Add("totalSeconds", Math.Round(clock.Elapsed.TotalSeconds, 1));
        manifest.Add("peakWorkingSetBytes", self.PeakWorkingSet64);
        manifest.Add("peakPrivateBytes", self.PeakPagedMemorySize64);
        manifest.Add("scanFinishedUtc", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        return manifest.Get("completed") is true;
    }

    /// <summary>Where the Arrow file goes while it is written.</summary>
    private interface IArrowSink
    {
        string Name { get; }

        /// <summary>Whether the writer must leave the stream open when it is done.</summary>
        bool LeaveOpen { get; }

        Stream Open(long inUseRecords);
        void Completed();
        void Failed();
    }

    /// <summary>A file with a .partial suffix until it is complete; a failed run deletes it.</summary>
    private sealed class FileSink : IArrowSink
    {
        private readonly string _partialPath;
        private readonly string _path;

        public FileSink(string partialPath, string path)
        {
            _partialPath = partialPath;
            _path = path;
        }

        public string Name => _path;
        public bool LeaveOpen => false;

        public Stream Open(long inUseRecords)
        {
            return new FileStream(_partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        }

        public void Completed()
        {
            File.Move(_partialPath, _path);
        }

        public void Failed()
        {
            TryDelete(_partialPath);
        }
    }

    /// <summary>A buffer in memory, sized from the first pass so that it rarely has to grow.</summary>
    private sealed class MemorySink : IArrowSink
    {
        /// <summary>
        /// Measured at about 35 bytes a row compressed with Zstd, and there are about as many rows as in-use
        /// records. An estimate that is too small costs one copy as the buffer grows.
        /// </summary>
        private const int BytesPerRecord = 40;

        private MemoryStream _buffer;

        public string Name => "memory";
        public bool LeaveOpen => true;

        public ArraySegment<byte> Bytes => new(_buffer.GetBuffer(), 0, (int)_buffer.Length);

        public Stream Open(long inUseRecords)
        {
            var capacity = Math.Min(Math.Max(inUseRecords * BytesPerRecord, 1 << 20), int.MaxValue / 2);
            _buffer = new MemoryStream((int)capacity);
            return _buffer;
        }

        public void Completed()
        {
        }

        public void Failed()
        {
            _buffer = null;
        }
    }

    private static void WriteRecord(InventoryArrowWriter writer, MftScanner scanner, FileRecord record,
        ref long streamRows, ref long unknownPath, ref long unknownSize, ref long unknownAllocated)
    {
        StandardInfo si = null;
        uint? tag = null;
        var tagSeen = false;
        foreach (var attribute in record.Attributes)
        {
            if (attribute is StandardInfo s && si == null)
            {
                si = s;
            }
            else if (attribute is ReparsePoint rp && !tagSeen)
            {
                tag = rp.RawTag;
                tagSeen = true;
            }
        }

        var isDirectory = record.IsDirectory();
        var streams = record.GetDataStreams();
        var primary = streams.Count > 0 && streams[0].IsPrimary ? streams[0] : null;
        var fileAllocated = record.GetFileAllocatedSize();

        // Same order as the --flo listing: by name type.
        foreach (var fn in record.Attributes.OfType<FileName>().Where(t => t.FileInfo.NameType != NameTypes.Dos)
                     .OrderBy(t => t.FileInfo.NameType))
        {
            var parent = fn.FileInfo.ParentMftRecord;
            var row = new InventoryRow
            {
                EntryNumber = record.EntryNumber,
                SequenceNumber = record.SequenceNumber,
                ParentEntryNumber = parent.MftEntryNumber,
                ParentSequenceNumber = parent.MftSequenceNumber,
                ParentPath = scanner.GetFullParentPath(parent.MftEntryNumber, parent.MftSequenceNumber),
                FileName = fn.FileInfo.FileName,
                Extension = isDirectory ? null : Extension(fn.FileInfo.FileName),
                IsDirectory = isDirectory,
                IsAds = false,
                FileSize = isDirectory ? 0 : primary?.LogicalSize,
                AllocatedSize = isDirectory ? 0 : primary?.AllocatedSize,
                FileAllocatedSize = fileAllocated,
                FileAttributes = si == null ? null : (uint?)(uint)si.Flags,
                ReparseTag = tag,
                // Like --flo: $STANDARD_INFORMATION's times, or $FILE_NAME's when there is none.
                Created0x10 = si != null ? si.CreatedOn : fn.FileInfo.CreatedOn,
                LastModified0x10 = si != null ? si.ContentModifiedOn : fn.FileInfo.ContentModifiedOn,
                NameType = fn.FileInfo.NameType
            };

            var pathUnknown = row.ParentPath.StartsWith(@".\PathUnknown", StringComparison.Ordinal);
            Count(writer, row, pathUnknown, ref unknownPath, ref unknownSize, ref unknownAllocated);

            foreach (var stream in streams)
            {
                if (stream.IsPrimary)
                {
                    continue;
                }

                row.FileName = $"{fn.FileInfo.FileName}:{stream.Name}";
                row.Extension = isDirectory ? null : Extension(stream.Name);
                row.IsAds = true;
                row.FileSize = stream.LogicalSize;
                row.AllocatedSize = stream.AllocatedSize;
                row.FileAllocatedSize = null;
                Count(writer, row, pathUnknown, ref unknownPath, ref unknownSize, ref unknownAllocated);
                streamRows++;
            }
        }
    }

    private static void Count(InventoryArrowWriter writer, in InventoryRow row, bool pathUnknown,
        ref long unknownPath, ref long unknownSize, ref long unknownAllocated)
    {
        writer.Append(row);
        unknownPath += pathUnknown ? 1 : 0;
        unknownSize += row.FileSize.HasValue ? 0 : 1;
        unknownAllocated += row.AllocatedSize.HasValue ? 0 : 1;
    }

    private static string Extension(string name)
    {
        try
        {
            return Path.GetExtension(name);
        }
        catch (Exception)
        {
            // Names NTFS allows can still be invalid for Path.
            return null;
        }
    }

    /// <summary>
    /// Opens an $MFT file directly, or reads a live volume's $MFT through RawCopy when Windows refuses that.
    /// </summary>
    private static Stream Open(string source, out bool live)
    {
        try
        {
            live = false;
            return new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20);
        }
        catch (UnauthorizedAccessException)
        {
            Log.Warning("{File} is in use. Rerouting...", source);
            live = true;
            return Helper.GetRawFiles(new List<string> { source }).First().FileStream;
        }
    }

    private static void EnsureDirectory(string path)
    {
        if (!System.IO.Directory.Exists(path))
        {
            Log.Information("Path to {Arrow} doesn't exist. Creating...", path);
            System.IO.Directory.CreateDirectory(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not delete the incomplete file {Path}", path);
        }
    }

    /// <summary>The volume an $MFT came from. Each value the system will not give is left out.</summary>
    private static Json VolumeInfo(string source)
    {
        var info = new Json();
        var root = Path.GetPathRoot(Path.GetFullPath(source));
        info.Add("root", root);

        var guid = new StringBuilder(64);
        if (GetVolumeNameForVolumeMountPointW(root, guid, guid.Capacity))
        {
            info.Add("volumeGuidPath", guid.ToString());
        }

        var fileSystem = new StringBuilder(64);
        if (GetVolumeInformationW(root, null, 0, out var serial, out _, out _, fileSystem, fileSystem.Capacity))
        {
            info.Add("serialNumber", $"{serial >> 16:X4}-{serial & 0xFFFF:X4}");
            info.Add("fileSystem", fileSystem.ToString());
        }

        if (GetDiskFreeSpaceW(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
        {
            info.Add("clusterSize", (long)sectorsPerCluster * bytesPerSector);
            info.Add("sectorSize", bytesPerSector);
        }

        if (GetDiskFreeSpaceExW(root, out _, out var total, out var free))
        {
            info.Add("capacityBytes", total);
            info.Add("freeBytes", free);
        }

        return info;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName,
        int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder name, int nameLength,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder fileSystem, int fileSystemLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string root, out ulong freeToCaller, out ulong total,
        out ulong free);

    /// <summary>A JSON object that keeps its keys in the order added. Enough for the manifest, no more.</summary>
    private sealed class Json
    {
        private readonly List<KeyValuePair<string, object>> _values = new();

        public void Add(string key, object value)
        {
            _values.Add(new KeyValuePair<string, object>(key, value));
        }

        public void Set(string key, object value)
        {
            var i = _values.FindIndex(t => t.Key == key);
            _values[i] = new KeyValuePair<string, object>(key, value);
        }

        public object Get(string key)
        {
            return _values.First(t => t.Key == key).Value;
        }

        public override string ToString()
        {
            var sb = new StringBuilder();
            Write(sb, 0, false);
            sb.Append("\r\n");
            return sb.ToString();
        }

        /// <summary>The object on one line, with no line break at the end.</summary>
        public string ToLine()
        {
            var sb = new StringBuilder();
            Write(sb, 0, true);
            return sb.ToString();
        }

        private void Write(StringBuilder sb, int depth, bool line)
        {
            var pad = new string(' ', (depth + 1) * 2);
            sb.Append('{');
            for (var i = 0; i < _values.Count; i++)
            {
                if (line)
                {
                    sb.Append(i == 0 ? "" : ",");
                }
                else
                {
                    sb.Append(i == 0 ? "\r\n" : ",\r\n").Append(pad);
                }

                Text(sb, _values[i].Key);
                sb.Append(line ? ":" : ": ");
                var value = _values[i].Value;
                switch (value)
                {
                    case null:
                        sb.Append("null");
                        break;
                    case bool b:
                        sb.Append(b ? "true" : "false");
                        break;
                    case string s:
                        Text(sb, s);
                        break;
                    case Json j:
                        j.Write(sb, depth + 1, line);
                        break;
                    case IFormattable f:
                        sb.Append(f.ToString(null, CultureInfo.InvariantCulture));
                        break;
                    default:
                        Text(sb, value.ToString());
                        break;
                }
            }

            if (!line)
            {
                sb.Append("\r\n").Append(new string(' ', depth * 2));
            }

            sb.Append('}');
        }

        private static void Text(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append($"\\u{(int)c:x4}");
                        }
                        else
                        {
                            sb.Append(c);
                        }

                        break;
                }
            }

            sb.Append('"');
        }
    }
}
