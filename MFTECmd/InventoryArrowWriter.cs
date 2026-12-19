using System;
using System.Collections.Generic;
using System.IO;
using Apache.Arrow;
using Apache.Arrow.Compression;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using MFT.Attributes;

namespace MFTECmd;

/// <summary>One row of the inventory: one stream of one name of one in-use file or folder.</summary>
public struct InventoryRow
{
    public uint EntryNumber;
    public ushort SequenceNumber;
    public uint ParentEntryNumber;
    public ushort ParentSequenceNumber;
    public string ParentPath;
    public string FileName;
    public string Extension;
    public bool IsDirectory;
    public bool IsAds;
    public ulong? FileSize;
    public ulong? AllocatedSize;
    public ulong? FileAllocatedSize;
    public uint? FileAttributes;
    public uint? ReparseTag;
    public DateTimeOffset? Created0x10;
    public DateTimeOffset? LastModified0x10;
    public NameTypes NameType;
}

/// <summary>
/// Writes the inventory profile: the 11 columns of the --flo Arrow listing, then seven more.
/// </summary>
/// <remarks>
/// The first 11 columns keep their names, order and types, so a reader of the --flo listing can read this file,
/// with one exception: FileSize is nullable here. An unknown size is null rather than the possibly stale size
/// from $FILE_NAME. The added columns are listed in <see cref="CreateSchema" />.
/// </remarks>
public sealed class InventoryArrowWriter : IDisposable
{
    public const int BatchSize = 10_000;

    private static readonly TimestampType Timestamp = new(TimeUnit.Microsecond, "UTC");

    private readonly bool _leaveOpen;
    private readonly Schema _schema;
    private readonly Stream _stream;
    private readonly ArrowFileWriter _writer;

    private UInt32Array.Builder _entry;
    private UInt32Array.Builder _parentEntry;
    private StringArray.Builder _parentPath;
    private StringArray.Builder _fileName;
    private StringArray.Builder _extension;
    private UInt64Array.Builder _fileSize;
    private BooleanArray.Builder _isDirectory;
    private TimestampArray.Builder _created;
    private TimestampArray.Builder _modified;
    private StringArray.Builder _nameType;
    private BooleanArray.Builder _inUse;
    private UInt16Array.Builder _sequence;
    private UInt16Array.Builder _parentSequence;
    private BooleanArray.Builder _isAds;
    private UInt64Array.Builder _allocated;
    private UInt64Array.Builder _fileAllocated;
    private UInt32Array.Builder _attributes;
    private UInt32Array.Builder _reparseTag;

    private int _count;
    private bool _disposed;

    public InventoryArrowWriter(string path, IReadOnlyDictionary<string, string> metadata,
        MftArrowCompression compression)
        : this(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20), false, metadata,
            compression)
    {
    }

    /// <summary>Writes to a stream; with leaveOpen, disposing the writer leaves the stream open.</summary>
    public InventoryArrowWriter(Stream stream, bool leaveOpen, IReadOnlyDictionary<string, string> metadata,
        MftArrowCompression compression)
    {
        _schema = CreateSchema(metadata);
        _stream = stream;
        _leaveOpen = leaveOpen;

        var options = new IpcOptions();
        if (compression != MftArrowCompression.None)
        {
            options.CompressionCodec = compression == MftArrowCompression.Zstd
                ? CompressionCodecType.Zstd
                : CompressionCodecType.Lz4Frame;
            options.CompressionCodecFactory = new CompressionCodecFactory();
        }

        _writer = new ArrowFileWriter(_stream, _schema, true, options);
        NewBuilders();
    }

    /// <summary>Rows written so far, including any not yet flushed.</summary>
    public long Rows { get; private set; }

    /// <summary>
    /// Schema version 1. After the 11 --flo columns:
    /// SequenceNumber and ParentSequenceNumber, which with the entry numbers identify a file and its parent;
    /// IsAds, true on a row for a named stream; AllocatedSize, that row's stream only;
    /// FileAllocatedSize, every stream of the file, on its unnamed-stream row only (null on stream rows);
    /// FileAttributes, the raw $STANDARD_INFORMATION flags; ReparseTag, the raw tag.
    /// A null ReparseTag with the reparse flag (0x400) set in FileAttributes means the tag could not be read.
    /// </summary>
    public static Schema CreateSchema(IReadOnlyDictionary<string, string> metadata)
    {
        var fields = new List<Field>
        {
            new("EntryNumber", UInt32Type.Default, false),
            new("ParentEntryNumber", UInt32Type.Default, false),
            new("ParentPath", StringType.Default, true),
            new("FileName", StringType.Default, false),
            new("Extension", StringType.Default, true),
            new("FileSize", UInt64Type.Default, true),
            new("IsDirectory", BooleanType.Default, false),
            new("Created0x10", Timestamp, true),
            new("LastModified0x10", Timestamp, true),
            new("NameType", StringType.Default, false),
            new("InUse", BooleanType.Default, false),
            new("SequenceNumber", UInt16Type.Default, false),
            new("ParentSequenceNumber", UInt16Type.Default, false),
            new("IsAds", BooleanType.Default, false),
            new("AllocatedSize", UInt64Type.Default, true),
            new("FileAllocatedSize", UInt64Type.Default, true),
            new("FileAttributes", UInt32Type.Default, true),
            new("ReparseTag", UInt32Type.Default, true)
        };

        var builder = new Schema.Builder();
        foreach (var field in fields)
        {
            builder.Field(field);
        }

        if (metadata != null)
        {
            foreach (var pair in metadata)
            {
                builder.Metadata(pair.Key, pair.Value);
            }
        }

        return builder.Build();
    }

    public void Append(in InventoryRow row)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(InventoryArrowWriter));
        }

        _entry.Append(row.EntryNumber);
        _parentEntry.Append(row.ParentEntryNumber);
        Append(_parentPath, row.ParentPath);
        _fileName.Append(row.FileName ?? string.Empty);
        Append(_extension, row.Extension);
        Append(_fileSize, row.FileSize);
        _isDirectory.Append(row.IsDirectory);
        Append(_created, row.Created0x10);
        Append(_modified, row.LastModified0x10);
        _nameType.Append(row.NameType.ToString());
        _inUse.Append(true);
        _sequence.Append(row.SequenceNumber);
        _parentSequence.Append(row.ParentSequenceNumber);
        _isAds.Append(row.IsAds);
        Append(_allocated, row.AllocatedSize);
        Append(_fileAllocated, row.FileAllocatedSize);
        Append(_attributes, row.FileAttributes);
        Append(_reparseTag, row.ReparseTag);

        Rows++;
        if (++_count == BatchSize)
        {
            Flush();
        }
    }

    /// <summary>Writes the last batch and the file footer. Without it, the file is not a valid Arrow file.</summary>
    public void Complete()
    {
        Flush();
        _writer.WriteEnd();
        _stream.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer.Dispose();
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    private void Flush()
    {
        if (_count == 0)
        {
            return;
        }

        var arrays = new IArrowArray[]
        {
            _entry.Build(), _parentEntry.Build(), _parentPath.Build(), _fileName.Build(), _extension.Build(),
            _fileSize.Build(), _isDirectory.Build(), _created.Build(), _modified.Build(), _nameType.Build(),
            _inUse.Build(), _sequence.Build(), _parentSequence.Build(), _isAds.Build(), _allocated.Build(),
            _fileAllocated.Build(), _attributes.Build(), _reparseTag.Build()
        };

        using (var batch = new RecordBatch(_schema, arrays, _count))
        {
            _writer.WriteRecordBatch(batch);
        }

        _count = 0;
        NewBuilders();
    }

    private void NewBuilders()
    {
        _entry = new UInt32Array.Builder().Reserve(BatchSize);
        _parentEntry = new UInt32Array.Builder().Reserve(BatchSize);
        _parentPath = new StringArray.Builder();
        _fileName = new StringArray.Builder();
        _extension = new StringArray.Builder();
        _fileSize = new UInt64Array.Builder().Reserve(BatchSize);
        _isDirectory = new BooleanArray.Builder().Reserve(BatchSize);
        _created = new TimestampArray.Builder(Timestamp).Reserve(BatchSize);
        _modified = new TimestampArray.Builder(Timestamp).Reserve(BatchSize);
        _nameType = new StringArray.Builder();
        _inUse = new BooleanArray.Builder().Reserve(BatchSize);
        _sequence = new UInt16Array.Builder().Reserve(BatchSize);
        _parentSequence = new UInt16Array.Builder().Reserve(BatchSize);
        _isAds = new BooleanArray.Builder().Reserve(BatchSize);
        _allocated = new UInt64Array.Builder().Reserve(BatchSize);
        _fileAllocated = new UInt64Array.Builder().Reserve(BatchSize);
        _attributes = new UInt32Array.Builder().Reserve(BatchSize);
        _reparseTag = new UInt32Array.Builder().Reserve(BatchSize);
    }

    private static void Append(StringArray.Builder builder, string value)
    {
        if (value != null)
        {
            builder.Append(value);
        }
        else
        {
            builder.AppendNull();
        }
    }

    private static void Append(UInt64Array.Builder builder, ulong? value)
    {
        if (value.HasValue)
        {
            builder.Append(value.Value);
        }
        else
        {
            builder.AppendNull();
        }
    }

    private static void Append(UInt32Array.Builder builder, uint? value)
    {
        if (value.HasValue)
        {
            builder.Append(value.Value);
        }
        else
        {
            builder.AppendNull();
        }
    }

    private static void Append(TimestampArray.Builder builder, DateTimeOffset? value)
    {
        if (value.HasValue)
        {
            builder.Append(value.Value);
        }
        else
        {
            builder.AppendNull();
        }
    }
}
