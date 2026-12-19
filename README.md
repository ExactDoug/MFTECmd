# MFTECmd

## Command Line Interface

    MFTECmd version 0.5.0.1
    
    Author: Eric Zimmerman (saericzimmerman@gmail.com)
    https://github.com/EricZimmerman/MFTECmd
    
            f               File to process ($MFT | $J | $LogFile | $Boot | $SDS). Required
    
            json            Directory to save JSON formatted results to. This or --csv required unless --de or --body is specified
            jsonf           File name to save JSON formatted results to. When present, overrides default name
            csv             Directory to save CSV formatted results to. This or --json required unless --de or --body is specified
            csvf            File name to save CSV formatted results to. When present, overrides default name
    
            body            Directory to save bodyfile formatted results to. --bdl is also required when using this option
            bodyf           File name to save body formatted results to. When present, overrides default name
            bdl             Drive letter (C, D, etc.) to use with bodyfile. Only the drive letter itself should be provided
            blf             When true, use LF vs CRLF for newlines. Default is FALSE
    
            dd              Directory to save exported FILE record. --do is also required when using this option
            do              Offset of the FILE record to dump as decimal or hex. Ex: 5120 or 0x1400 Use --de or --vl 1 to see offsets
    
            de              Dump full details for entry/sequence #. Format is 'Entry' or 'Entry-Seq' as decimal or hex. Example: 5, 624-5 or 0x270-0x5.
            fls             When true, displays contents of directory specified by --de. Ignored when --de points to a file.
            ds              Dump full details for Security Id as decimal or hex. Example: 624 or 0x270
    
            dt              The custom date/time format to use when displaying time stamps. Default is: yyyy-MM-dd HH:mm:ss.fffffff
            sn              Include DOS file name types. Default is FALSE
            fl              Generate condensed file listing. Requires --csv. Default is FALSE
            flo             Generate file listing ONLY (no full CSV). Optimized for ~38% faster processing. Requires --csv and/or --arrow
            arrow           Directory to save Apache Arrow IPC output file to. Can be combined with --flo
            arrowc          Compression for --arrow output: zstd, lz4, or none. Default is zstd
            inv             Write the compact inventory of in-use files to --arrow, with a JSON manifest. Low memory. See below
            at              When true, include all timestamps from 0x30 attribute vs only when they differ from 0x10. Default is FALSE
    
            vss             Process all Volume Shadow Copies that exist on drive specified by -f . Default is FALSE
            dedupe          Deduplicate -f & VSCs based on SHA-1. First file found wins. Default is FALSE
    
            debug           Show debug information during processing
            trace           Show trace information during processing


    Examples: MFTECmd.exe -f "C:\Temp\SomeMFT" --csv "c:\temp\out" --csvf MyOutputFile.csv
              MFTECmd.exe -f "C:\Temp\SomeMFT" --csv "c:\temp\out"
              MFTECmd.exe -f "C:\Temp\SomeMFT" --json "c:\temp\jsonout"
              MFTECmd.exe -f "C:\Temp\SomeMFT" --body "c:\temp\bout" --bdl c
              MFTECmd.exe -f "C:\Temp\SomeMFT" --de 5-5
              MFTECmd.exe -f "C:\Temp\SomeMFT" --csv "c:\temp\out" --flo
              MFTECmd.exe -f "C:\Temp\SomeMFT" --arrow "c:\temp\out" --flo
              MFTECmd.exe -f "C:\$MFT" --arrow "c:\temp\out" --inv

              Short options (single letter) are prefixed with a single dash. Long commands are prefixed with two dashes

### File Listing Only Mode (--flo)

The `--flo` option generates only the condensed file listing CSV without the full MFT record export. This mode is optimized for scenarios where you only need basic file metadata (path, extension, size, timestamps) and provides approximately 38% faster processing compared to the standard `--fl` option.

Output columns: FullPath, Extension, IsDirectory, FileSize, Created0x10, LastModified0x10

### Apache Arrow Output (--arrow)

The `--arrow` option writes an Apache Arrow IPC file alongside (or instead of) the CSV exports. Arrow is a
columnar binary format, so analytical databases load it without parsing text or inferring types.

```
MFTECmd.exe -f "C:\Temp\SomeMFT" --arrow "c:\temp\out"
MFTECmd.exe -f "C:\Temp\SomeMFT" --arrow "c:\temp\out" --flo
```

Output is written as `{timestamp}_MFTECmd_$MFT_Output.arrow`, streamed in batches of 10,000 records so
memory stays flat on large volumes.

#### Compression

Arrow IPC body compression is applied by default. `--arrowc` selects the codec:

| `--arrowc` | tdungan fixture (52,210 rows) | Bytes/row | vs uncompressed |
|------------|------------------------------|-----------|-----------------|
| `zstd` (default) | 1,434,514 | 27.48 | **4.58x smaller** |
| `lz4` | 2,245,202 | 43.00 | 2.93x smaller |
| `none` | 6,570,778 | 125.85 | baseline |

Compression covers record-batch buffers, not the FlatBuffers metadata, so any reader implementing the
Arrow IPC spec decompresses transparently. Verified round-trip with pyarrow and DuckDB: all three modes
produce byte-identical data across all 11 columns.

Use `--arrowc none` if a downstream reader predates Arrow IPC compression support.

#### Why columns are not dictionary-encoded

`ParentPath`, `Extension`, and `NameType` are highly repetitive (on the tdungan fixture, `ParentPath`
has 4,774 distinct values across 52,210 rows and `NameType` only 3), so dictionary encoding looks like
an obvious win and measures as one - roughly a further 30% on top of Zstd.

It is deliberately not used. The Arrow IPC **file** format permits only one non-delta dictionary batch
per dictionary id, and `Apache.Arrow` 22.1.0's `ArrowFileWriter` writes only the dictionary present in
the *first* record batch, silently discarding later, larger ones. Because an $MFT is streamed, new
paths and extensions keep appearing after batch 0, so every subsequent batch ends up referencing
indices past the end of the stored dictionary.

The resulting file has a valid schema and the correct row count, and only fails when a value is
actually read (`pyarrow` raises `ArrowIndexError: Index 1047 out of bounds`). That silent-corruption
mode is why this is off rather than opt-in. Zstd captures most of the same redundancy safely.

#### Schema

The same 11 columns are emitted whether or not `--flo` is used, so downstream queries do not need to know
which mode produced the file:

| Column | Arrow type |
|--------|------------|
| EntryNumber | uint32 |
| ParentEntryNumber | uint32 |
| ParentPath | string |
| FileName | string |
| Extension | string |
| FileSize | uint64 |
| IsDirectory | bool |
| Created0x10 | timestamp[us, tz=UTC] |
| LastModified0x10 | timestamp[us, tz=UTC] |
| NameType | string |
| InUse | bool |

#### Combining with --flo

`--arrow` works on the `--flo` fast path. Every Arrow column is available there without re-enabling any
filtered attribute: `EntryNumber` and `InUse` come from the record header, and `ParentEntryNumber` and
`NameType` from the FileName attribute that `--flo` already parses. Output is verified identical to the
full path, row for row and column for column.

`--flo` requires an output destination, which `--csv`, `--arrow`, or both will satisfy. Passing only
`--arrow` writes the Arrow file and no CSV at all.

#### Reading the output

```python
import duckdb, pyarrow as pa, pyarrow.ipc as ipc

with pa.memory_map("20260827_MFTECmd_$MFT_Output.arrow", "rb") as src:
    mft = ipc.open_file(src).read_all()

duckdb.sql("SELECT Extension, count(*), sum(FileSize) FROM mft GROUP BY 1 ORDER BY 3 DESC")
```

`--arrow` is ignored by `--json` and `--body`, which require the full CSV processing path.

### Compact Inventory (--inv)

`--inv` writes an inventory of the files and folders in use on a volume: what a backup needs to see, without
the forensic detail.

```
MFTECmd.exe -f "C:\$MFT" --arrow "c:\temp\out" --inv
```

It does not load the `$MFT` the way every other mode does. That keeps every record in memory, which for a
volume of 2.89 million records is projected at about 5 GB. `--inv` reads the `$MFT` twice with the MFT
library's `MftScanner` instead:

1. **First pass.** Keeps each folder's name and parent, and the extension records that hold part of another
   record.
2. **Second pass.** Writes each in-use record as it is read.

A prototype of this design peaked at 331-383 MB on that volume.

`--inv` writes only the inventory. It cannot be combined with `--csv`, `--json`, `--body`, `--fl`, `--flo`,
`--dd`, `--de`, `--dr`, `--rs`, `--vss`, `--sn`, `--at` or `-m`. DOS 8.3 names are always left out. `--arrowc`
still applies.

#### Output

- **`{timestamp}_MFTECmd_$MFT_Inventory.arrow`.** It exists only once complete. While it is being written it
  has a `.partial` suffix, and a failed run deletes it.
- **`{timestamp}_MFTECmd_$MFT_Inventory.json`.** The manifest. It is created first, which claims the file
  names: a second run started in the same second stops without touching them. It says the run did not finish
  until the end, when it is rewritten whether or not the run succeeded. It holds:
  - `completed` and `error`;
  - the profile and its version, the exporter, the source, the computer, and start and finish times;
  - for a live volume, its root, volume GUID path, serial number, file system, cluster size, capacity and free
    space;
  - counts of records, folders, extension records, BAAD, unreadable and incomplete records, records without a
    name, and folders that could not be found;
  - row counts, including rows whose path, size or allocation is unknown;
  - time and peak memory.

The Arrow schema metadata carries `mftecmd.profile` (`inventory`), `mftecmd.profile_version` (`1`),
`mftecmd.exporter`, `mftecmd.source` and `mftecmd.scan_started_utc`, so the file can be identified without its
manifest.

The exit code is 1 if the inventory fails.

`completed: true` means the Arrow file is whole: every in-use record was read or counted. It does not mean every
record was readable. Check `badRecords`, `unreadableRecords`, `incompleteRecords`, `unresolvedFolders` and the
`unknown...` row counts before relying on a total. A record that could not be read has no rows.

#### Uploading (--upload)

```
set MFTECMD_UPLOAD_TOKEN=<token>
MFTECmd.exe -f "C:\$MFT" --inv --upload "https://upload.example/api/v1" --scan-id 0f8fad5b-d9cb-469f-a165-70867728950e
```

`--upload` makes the same two files in memory and sends them to an upload service instead of writing them, so
nothing about the volume is left on its disk. It replaces `--arrow`.

- **Token.** Read from the `MFTECMD_UPLOAD_TOKEN` environment variable, never from the command line, which other
  users and job logs can see.
- **Address.** `https://` only. `http://` is accepted only to this machine, for testing. No query, fragment or user
  name.
- **Scan ID.** `--scan-id`, a GUID. A new one is made if it is left out. Use a new one for every run: a service
  may refuse a second inventory under one scan. Other files from the same run can be sent under the same scan.
- **Memory.** The Arrow file stays in memory until it is sent, so a retry sends the same bytes. It is about 35
  bytes a row compressed with Zstd: about 105 MB for 3 million rows, on top of the scan's own peak. An inventory
  over 2 GB, about 60 million rows, cannot be uploaded; the run fails with an error status.
- **A failed inventory is not sent.**

Each file is sent with `PUT {upload}/scans/{scan}/{name}`, where `{scan}` is the scan ID as 32 hex digits and
`{name}` the file's name. The request carries:

- `Authorization: Bearer <token>`;
- `Content-Length` and `X-Content-SHA256`, the body's SHA-256 in hex;
- `Expect: 100-continue`, so a refusal arrives before a large body is sent.

The Arrow file goes first, then the manifest, so a service can treat the manifest as the sign that the scan is
complete.

| Answer | What MFTECmd does |
|---|---|
| 200, 201 | Received. 200 means the service already had this file with the same checksum, so a retry is safe |
| 408, 429, 507, 5xx other than 501 and 505, no connection | Tries again, after `Retry-After` or 10 seconds doubling to 5 minutes, up to `--upload-attempts` times (6). Each attempt has two minutes plus the time to send at 32 KB/s |
| 3xx | Stops. Redirects are not followed, so the token goes only to the address given |
| A certificate the system does not trust, or no TLS version in common | Stops at once, since trying again cannot help |
| Anything else | Stops: the file was refused |

If the Arrow file is received but the manifest is not, the service holds that scan's inventory without its
manifest, and the error says so. Run again with a new `--scan-id`: a new run makes new file names, which a service
may refuse as a second inventory under the old scan.

The last line on standard output is one JSON object, for a job that keeps only a short status:

```
{"status":"uploaded","scan":"0f8fad5bd9cb469fa16570867728950e","computer":"PC01","rows":483,"bytesSent":23569,"scanSeconds":0.4,"totalSeconds":1.3,"peakWorkingSetBytes":63762432,"error":null}
```

`status` is `uploaded` or `failed`, and `error` says why. When the run stops before scanning (wrong options, `-f`
not found) the line has only `status`, `scan`, `computer` and `error`. Every run with `--upload` ends with this line,
even after an unexpected error, and the exit code is 1 on failure.

Not yet tested: sending through a proxy, and TLS on the .NET Framework 4.6.2 build when run as SYSTEM. MFTECmd uses
the system's proxy settings (on .NET 6 and 9, `HTTPS_PROXY` too), and turns on TLS 1.2 on .NET Framework.

#### Rows and columns (profile version 1)

Each row is one name of one in-use file or folder, or one named stream under that name. DOS 8.3 names are left
out. Deleted records are left out, so `InUse` is always true.

The first 11 columns are the same as the `--flo` Arrow listing, in the same order, with one change.
`FileSize` is nullable: it is null when the record does not establish a size, rather than the possibly stale
size from `$FILE_NAME`. Seven columns follow:

| Column | Type | Meaning |
|---|---|---|
| `SequenceNumber` | uint16 | With `EntryNumber`, identifies the file |
| `ParentSequenceNumber` | uint16 | With `ParentEntryNumber`, identifies the parent folder |
| `IsAds` | bool | True on a row for a named stream; `FileName` is then `name:stream` |
| `AllocatedSize` | uint64, nullable | Clusters allocated to this row's stream only |
| `FileAllocatedSize` | uint64, nullable | Every stream of the file together. On the unnamed-stream row only; null on stream rows |
| `FileAttributes` | uint32, nullable | Raw `$STANDARD_INFORMATION` flags |
| `ReparseTag` | uint32, nullable | Raw reparse tag. Null with the reparse flag (`0x400`) set means it could not be read |

- **Allocation.** Summing `AllocatedSize` over all rows and summing `FileAllocatedSize` over unnamed-stream
  rows give the same total. Content that the Windows Overlay Filter compresses is in the `WofCompressedData`
  stream row.
- **Hard links.** A hard-linked file has one row per name, each with the full sizes, as a path-based listing
  shows it. To count its disk use once, group by `EntryNumber` and `SequenceNumber`.
- **Unknown values are null, never zero.**

#### Checked against --flo

On the three `$MFT` fixtures in the MFT library's tests, `--inv` produces exactly the in-use rows of `--flo
--arrow`, with identical values in all 11 shared columns. The only exception is `FileSize` on metadata files
that have no unnamed stream, such as `$Secure`: `--flo` writes 0, `--inv` writes null.

- `tdungan`: 42,775 rows.
- `xw`: 483 rows, including a junction and 3 hard-linked files.
- `NIST/DFR-16`: 117 rows.

On every name, `FileAllocatedSize` equals the sum of its rows' `AllocatedSize`.

#### Limits

- **A live volume changes between the two passes.** A folder created after the first pass appears in its
  children's paths as `.\PathUnknown\...`, and is counted in the manifest.
- **Volume Shadow Copies are not read.**

## Performance Optimizations

This fork includes optimizations that reduce processing time by approximately 38% compared to the standard `--fl` option. The optimizations span both MFTECmd and the MFT library.

### How It Works

When processing an NTFS $MFT file, the standard approach parses all attributes for every file record, then extracts the full set of metadata fields. For use cases that only need basic file listing data, this is wasteful.

The `--flo` mode implements two key optimizations:

#### 1. MFTECmd: Streamlined Output Path

**File:** `MFTECmd/Program.cs`

- **New `--flo` command-line option**: When specified, skips generation of the full CSV export entirely
- **Optimized `GetFileListData()` function**: Extracts only the 6 required fields (FullPath, Extension, IsDirectory, FileSize, Created0x10, LastModified0x10) directly from file records
- **Direct `FileListEntry` constructor**: Bypasses intermediate `MFTRecordOut` object creation, reducing memory allocations

#### 2. MFT Library: Selective Attribute Parsing

**Files:** `mft/MFT/MftFile.cs`, `mft/MFT/Mft.cs`, `mft/MFT/FileRecord.cs`

- **Attribute filter parameter**: New constructor overloads accept a `HashSet<AttributeType>` specifying which attributes to parse
- **Early-exit optimization**: When parsing file records, attributes not in the filter set are skipped entirely (just advance the index pointer)
- **Filtered attributes for --flo mode**:
  - `StandardInformation` (0x10): Created/Modified timestamps
  - `FileName` (0x30): File name and parent directory reference
  - `Data` (0x80): File size

Attributes skipped in `--flo` mode include: AttributeList, ObjectId, SecurityDescriptor, VolumeName, VolumeInformation, IndexRoot, IndexAllocation, Bitmap, ReparsePoint, EaInformation, Ea, LoggedUtilityStream.

### Performance Impact

| Mode | Processing Time | Improvement |
|------|-----------------|-------------|
| Standard `--fl` | ~133 seconds | baseline |
| `--flo` (Debug build) | ~87 seconds | 35% faster |
| `--flo` (Release build) | ~80 seconds | 40% faster |

*Benchmark: 2.1GB $MFT with ~2.15 million file records*

### Architecture Overview

```
┌─────────────────────────────────────────────────────────────────┐
│                         MFTECmd                                 │
│  ┌─────────────────┐    ┌─────────────────────────────────────┐ │
│  │ --flo option    │───>│ GetFileListData()                   │ │
│  │                 │    │ - Extracts only 6 fields            │ │
│  └─────────────────┘    │ - Direct FileListEntry construction │ │
│           │             └─────────────────────────────────────┘ │
│           │                              │                      │
│           v                              v                      │
│  ┌─────────────────────────────────────────────────────────────┐│
│  │ Attribute Filter: {StandardInfo, FileName, Data}            ││
│  └─────────────────────────────────────────────────────────────┘│
└───────────────────────────────│─────────────────────────────────┘
                                │
                                v
┌─────────────────────────────────────────────────────────────────┐
│                      MFT Library (submodule)                    │
│  ┌─────────────────┐    ┌─────────────────────────────────────┐ │
│  │ MftFile.Load()  │───>│ FileRecord constructor              │ │
│  │ + filter param  │    │ - Skips non-filtered attributes     │ │
│  └─────────────────┘    │ - Reduces parsing overhead          │ │
│                         └─────────────────────────────────────┘ │
└─────────────────────────────────────────────────────────────────┘
```

## Documentation

MFT parser for NTFS file systems.

[Introducing MFTECmd!](https://binaryforay.blogspot.com/2018/06/introducing-mftecmd.html)

[MFTECmd v0.2.6.0 released](https://binaryforay.blogspot.com/2018/06/mftecmd-v0260-released.html)

[MFTECmd 0.3.6.0 released](https://binaryforay.blogspot.com/2018/12/mftecmd-0360-released.html)

[Locked file support added to AmcacheParser, AppCompatCacheParser, MFTECmd, ShellBags Explorer (and SBECmd), and Registry Explorer (and RECmd)](https://binaryforay.blogspot.com/2019/01/locked-file-support-added-to.html)

## Building from Source

### Prerequisites

- [.NET SDK 9.0](https://dotnet.microsoft.com/download) or later
- Git

### Clone the Repository

This repository uses a git submodule for the MFT library with optimized attribute filtering. Clone with submodules:

```bash
git clone --recurse-submodules https://github.com/ExactDoug/MFTECmd.git
cd MFTECmd
```

If you already cloned without submodules:

```bash
git submodule update --init --recursive
```

### Checkout the Optimized MFT Branch

The MFT submodule should be on the branch with attribute filtering optimizations:

```bash
cd mft
git checkout claude/explore-mft-parsing-01NHZnRVbm7yN5mF5jge5NjQ
cd ..
```

### Build

Build the solution in Release mode:

```bash
dotnet build MFTECmd.sln -c Release
```

The executable will be at:
- Windows: `MFTECmd/bin/Release/net9.0/MFTECmd.exe`
- Cross-platform: `MFTECmd/bin/Release/net9.0/MFTECmd.dll` (run with `dotnet MFTECmd.dll`)

### Reverting to NuGet MFT Package

To use the standard NuGet MFT package instead of the submodule (without `--flo` optimizations):

1. Edit `MFTECmd/MFTECmd.csproj`
2. Replace the `<ProjectReference>` with: `<PackageReference Include="MFT" Version="1.5.1" />`
3. Remove the MFT project from `MFTECmd.sln`

## Troubleshooting

### Build Issues

**"MFT project not found" or path errors**

Ensure the submodule is initialized:
```bash
git submodule update --init --recursive
```

**MFT builds to Debug when MFTECmd builds Release**

Build using the solution file (not the project file directly):
```bash
dotnet build MFTECmd.sln -c Release
```

The solution file contains configuration mappings that ensure both projects build with the same configuration.

**Missing MFT attribute filtering optimizations**

Verify the MFT submodule is on the correct branch:
```bash
cd mft
git branch
# Should show: claude/explore-mft-parsing-01NHZnRVbm7yN5mF5jge5NjQ
```

### Runtime Issues

**"The target framework 'net6.0' is out of support" warning**

This is a warning only and does not affect the build. The net6.0 target is kept for compatibility. Use the net9.0 build for best performance.

**Permission denied accessing $MFT**

Run as Administrator. The live $MFT file requires elevated privileges. Alternatively, use a copied/extracted $MFT file.

# Download Eric Zimmerman's Tools

All of Eric Zimmerman's tools can be downloaded [here](https://ericzimmerman.github.io/#!index.md). 

# Special Thanks

Open Source Development funding and support provided by the following contributors: 
- [SANS Institute](http://sans.org/) and [SANS DFIR](http://dfir.sans.org/).
- [Tines](https://www.tines.com/?utm_source=oss&utm_medium=sponsorship&utm_campaign=ericzimmerman)
