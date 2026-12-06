# API Quick Reference

Quick reference for commonly used SharpCompress APIs.

## Factory Methods

### Opening Archives

```csharp
// Auto-detect format
using (var reader = ReaderFactory.OpenReader(stream))
{
    // Works with Zip, Tar, GZip, Rar, etc. Reading 7Zip needs the Archive API
}

// Specific format - Archive API
using (var archive = ZipArchive.OpenArchive("file.zip"))
using (var archive = TarArchive.OpenArchive("file.tar"))
using (var archive = RarArchive.OpenArchive("file.rar"))
using (var archive = SevenZipArchive.OpenArchive("file.7z"))
using (var archive = GZipArchive.OpenArchive("file.gz"))

// With fluent options (preferred)
var options = ReaderOptions.ForEncryptedArchive("password")
    .WithArchiveEncoding(new ArchiveEncoding { Default = Encoding.GetEncoding(932) });
using (var archive = ZipArchive.OpenArchive("encrypted.zip", options))

// Alternative: object initializer
var options2 = new ReaderOptions
{
    Password = "password",
    LeaveStreamOpen = true,
    ArchiveEncoding = new ArchiveEncoding { Default = Encoding.GetEncoding(932) }
};
```

```csharp
// Auto-detect and open with the Archive API
using (var archive = ArchiveFactory.OpenArchive("archive.zip"))
{
    foreach (var entry in archive.Entries)
    {
        Console.WriteLine(entry.Key);
    }
}

// Detect before opening (using SharpCompress.Detection)
if (ArchiveDetector.IsArchive("archive.zip", out var archiveType))
{
    Console.WriteLine($"Detected {archiveType}");
}

// Detect the format and choose an API without enumerating entries.
var detection = ArchiveDetector.DetectArchive("archive.tar.xz");
if (detection is not null)
{
    Console.WriteLine($"Container: {detection.ContainerType}");
    Console.WriteLine($"Outer compression: {detection.OuterCompressionType}");
    Console.WriteLine($"Supported APIs: {detection.SupportedApis}");
}

// InspectArchive parses complete archive metadata. It can be expensive for
// sequential formats such as TAR and compressed TAR.
var information = ArchiveInspector.InspectArchive("archive.zip");
if (information is not null)
{
    Console.WriteLine($"Entries: {information.EntryCount}");
    Console.WriteLine($"Solid streams: {information.SolidStreamCount}");
    Console.WriteLine($"Some ZIP entry sizes arrive after their data: {information.Zip?.HasEntriesWithDeferredSizes}");
}

var asyncInformation = await ArchiveInspector.InspectArchiveAsync("archive.zip", cancellationToken);

// Multi-volume archives
var parts = ArchiveFactory.GetFileParts("archive.part1.rar")
    .Select(path => new FileInfo(path))
    .ToArray();
using (var archive = ArchiveFactory.OpenArchive(parts))
{
    archive.WriteToDirectory(@"C:\output");
}
```

`DetectArchive` identifies the logical container, its outer compression wrapper, and whether the Archive and Reader APIs are available without enumerating entries. Compressed TAR wrappers such as `.tar.gz` and `.tar.xz` are identified as `ArchiveType.Tar` with an outer compression type and `ArchiveAccessMode.Reader`.

`InspectArchive` enumerates metadata and returns `ArchiveInformation`. It reports `Partial` status for missing volumes or encrypted headers without a password; malformed archives and incorrect passwords throw. ZIP-specific metadata is exposed through `ArchiveInformation.Zip`.

Detection and inspection entry points and result types are in the `SharpCompress.Detection` namespace.

`ArchiveDetector` also exposes `FindFactory<T>`, `IsArchive`, and `IsArchiveAsync`. `SharpCompress.Archives.ArchiveExtractor.WriteToDirectory(sourceArchive, destinationDirectory, options)` extracts an archive from a file path. The existing `ArchiveFactory` versions of these methods remain available for compatibility but are marked obsolete with warnings directing callers to the replacements. Opening, creating archives, and discovering file parts remain on `ArchiveFactory`.

The stream overloads of `DetectArchive` and `InspectArchive` preserve the supplied stream's position and leave it open, including when `ReaderOptions.LeaveStreamOpen` is `false`.

#### Migrating from `GetArchiveInformation`

| Removed API | Replacement |
| --- | --- |
| `GetArchiveInformation(...)` used only to identify a format | `ArchiveDetector.DetectArchive(...)` |
| `GetArchiveInformation(...)` used to enumerate archive details | `ArchiveInspector.InspectArchive(...)` |
| `GetArchiveInformationAsync(...)` | `ArchiveDetector.DetectArchiveAsync(...)` or `ArchiveInspector.InspectArchiveAsync(...)` |
| `Type` | `Detection.ContainerType` |
| `SupportsRandomAccess` | `Detection.SupportedApis.HasFlag(ArchiveAccessMode.Archive)` |
| `ZipDataDescriptorEntryCount` | `Zip.HasEntriesWithDeferredSizes` |
| `SolidStreamCount` | `SolidStreamCount` |

### RAR Entry Integrity

RAR Archive and Reader entry streams validate CRC32 (or RAR5 BLAKE2sp when
present) on synchronous and asynchronous extraction paths. Validation occurs
when a read reaches the declared unpacked size, including callers that read
exactly `Length` bytes, or at end of stream when the unpacked size is unknown.
Zero-length reads do not finalize validation. Entries without a checksum are
extracted without checksum validation.

RAR4 encrypted entries use their plain CRC32. RAR5 encrypted entries use the
format's keyed CRC32 or BLAKE2sp conversion when the encryption record requests
it. A checksum mismatch in an encrypted entry throws
`SharpCompress.Common.CryptographicException` with a "Wrong password or damaged
RAR data" message; an unencrypted mismatch throws `InvalidFormatException`.
A missing or invalid RAR5 password-check value does not remove encryption: the
password is checked through the data checksum when one is present. RAR4 encrypted
header parsing failures also throw `SharpCompress.Common.CryptographicException`.
Out-of-range packed/unpacked sizes and seek targets throw `InvalidFormatException`;
truncated headers are errors, while EOF exactly between headers remains supported
for older archives without an end marker.

Disposing a partially read Archive entry stream does not validate unread payload.
Reader entry streams normally drain unread data on disposal unless the reader is
cancelled, so disposal can validate the checksum and throw on a mismatch.

### RAR Unknown Sizes and Redirect Entries

`SharpCompress.Common.Rar.RarEntry` adds these read-only properties:

```csharp
public bool IsUnpackedSizeUnknown { get; }
public byte RedirType { get; }
```

When `IsUnpackedSizeUnknown` is true, the existing `Size` and entry-stream `Length`
remain `long.MaxValue` for compatibility; this is a sentinel, not an allocation
size. Read until EOF. The decoder stops at the compressed stream's end and does
not enforce an unavailable unpacked size.

`IsRedir` and `RedirTargetName` remain available. `RedirType` is 0 for ordinary
entries, 1 for Unix symlinks, 2 for Windows symlinks, 3 for junctions, 4 for
hardlinks, and 5 for file copies. The existing `public override string? LinkTarget
{ get; }` now returns `RedirTargetName` for types 1?3 and null for other types.
Both Archive and Reader `OpenEntryStream()` / `OpenEntryStreamAsync(...)` throw
`ArchiveOperationException` for redirect entries. Advancing past a redirect in a
Reader (including `ExtractAllEntries`) skips it without decoding, preserving
solid-file traversal. Redirect targets are metadata; stream opening does not
resolve hardlinks or copies.

### RAR5 Archive Comments

`SharpCompress.Common.Rar.RarVolume.Comment` exposes UTF-8 archive comments, including encrypted comments when `ReaderOptions.Password` is supplied. Comments are loaded while entries are enumerated; the property can be `null` before enumeration or when no comment is present.

Stored (compression method 0) comments are supported up to 16 MiB of unpacked data; larger or unknown-size comments throw `InvalidFormatException`. Comments using other compression methods are skipped without affecting entry extraction.

Truncated encrypted comment data throws `InvalidFormatException` on both synchronous and asynchronous reads. RAR5 KDF counts above 24 are rejected with `CryptographicException` before deriving encryption keys.

```csharp
using var archive = RarArchive.OpenArchive(
    "encrypted.rar",
    ReaderOptions.ForFilePath.WithPassword("password")
);
foreach (var entry in archive.Entries)
{
    Console.WriteLine(entry.Key);
}
foreach (var volume in archive.Volumes.OfType<SharpCompress.Common.Rar.RarVolume>())
{
    Console.WriteLine(volume.Comment);
}
```

### Creating Archives

```csharp
// Writer Factory
using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Zip, CompressionType.Deflate))
{
    // Write entries
}

// Specific writer
using (var archive = ZipArchive.CreateArchive())
using (var archive = TarArchive.CreateArchive())
using (var archive = GZipArchive.CreateArchive())

// With fluent options (preferred)
var options = WriterOptions.ForZip()
    .WithCompressionLevel(9)
    .WithLeaveStreamOpen(false)
    .WithBufferSize(131072);
using (var archive = ZipArchive.CreateArchive())
{
    archive.SaveTo("output.zip", options);
}

// Alternative: constructor with object initializer
var options2 = new WriterOptions(CompressionType.Deflate)
{
    CompressionLevel = 9,
    LeaveStreamOpen = false,
    BufferSize = 131072
};
```

`WriterOptions.BufferSize` controls stream copy buffers used while writing archive entries. If it is not set, SharpCompress falls back to `Constants.BufferSize`.

`TarArchive.SaveTo` and `SaveToAsync` preserve existing file/directory permission bits
(including zero permissions and special bits) and numeric owner/group IDs. Newly added
entries and public `TarWriter` writes default to mode `0777` and owner/group `0/0`.
USTAR output rejects owner/group IDs outside `0`–`2097151`; use GNU output for larger IDs.
See [Tar metadata handling](TAR_SPEC.md#metadata-surface) for compatibility details.

`TarEntry.Mode`, `UserId`, and `GroupId` are `long?`: `null` means unspecified,
while zero is an explicit mode or owner/group ID. Newly added entries expose `null`
until saved and reopened; serialization supplies the defaults without changing the
in-memory properties.

**Breaking change:** `UserID` has been renamed to `UserId`, and these three properties
now return `long?` instead of `long`. Update property references and handle missing
values explicitly, for example `long userId = entry.UserId ?? 0;`.

---

## Archive API Methods

### Reading/Extracting

```csharp
using (var archive = ZipArchive.OpenArchive("file.zip"))
{
    // Get all entries
    IEnumerable<IArchiveEntry> entries = archive.Entries;

    // Find specific entry
    var entry = archive.Entries.FirstOrDefault(e => e.Key == "file.txt");

    // Extract all
    archive.WriteToDirectory(@"C:\output");

    // Extract single entry
    var firstEntry = archive.Entries.First();
    firstEntry.WriteToFile(@"C:\output\file.txt");

    // Extract single entry to a stream with extraction options
    using (var outputStream = File.Create(@"C:\output\file.txt"))
    {
        firstEntry.WriteTo(
            outputStream,
            new ExtractionOptions { CheckCrc = false }
        );
    }

    // Get entry stream
    using (var stream = entry.OpenEntryStream())
    {
        stream.CopyTo(outputStream);
    }
}

// Async extraction (requires IAsyncArchive)
await using (var asyncArchive = await ZipArchive.OpenAsyncArchive("file.zip"))
{
    // Extract all entries asynchronously
    await asyncArchive.WriteToDirectoryAsync(
        @"C:\output",
        cancellationToken: cancellationToken
    );
}

// Open a specific entry stream asynchronously
await using (var asyncArchive = await ZipArchive.OpenAsyncArchive("file.zip"))
{
    await foreach (var entry in asyncArchive.EntriesAsync)
    {
        await using (var outputStream = File.Create(@"C:\output\" + entry.Key))
        {
            await entry.WriteToAsync(
                outputStream,
                new ExtractionOptions { CheckCrc = false },
                cancellationToken: cancellationToken
            );
        }

        using (var stream = await entry.OpenEntryStreamAsync(cancellationToken))
        {
            // ...
        }
    }
}
```

### Entry Properties

```csharp
foreach (var entry in archive.Entries)
{
    string name = entry.Key;              // Entry name/path
    long size = entry.Size;               // Uncompressed size
    long compressedSize = entry.CompressedSize;
    bool isDir = entry.IsDirectory;
    DateTime? modTime = entry.LastModifiedTime;
    CompressionType compression = entry.CompressionType;
}
```

### Creating Archives

```csharp
using (var archive = ZipArchive.CreateArchive())
{
    // Add file
    archive.AddEntry("file.txt", @"C:\source\file.txt");

    // Add multiple files
    archive.AddAllFromDirectory(@"C:\source");
    archive.AddAllFromDirectory(@"C:\source", "*.txt");  // Pattern

    // Save to file
    archive.SaveTo("output.zip", CompressionType.Deflate);

    // Save to stream
    archive.SaveTo(outputStream, new WriterOptions(CompressionType.Deflate)
    {
        CompressionLevel = 9,
        LeaveStreamOpen = true
    });
}
```

---

## Reader API Methods

### Forward-Only Reading

```csharp
using (var stream = File.OpenRead("file.zip"))
using (var reader = ReaderFactory.OpenReader(stream))
{
    while (reader.MoveToNextEntry())
    {
        IEntry entry = reader.Entry;

        if (!entry.IsDirectory)
        {
            // Extract entry
            reader.WriteEntryToDirectory(@"C:\output");
            reader.WriteEntryToFile(@"C:\output\file.txt");

            // Or get stream
            using (var entryStream = reader.OpenEntryStream())
            {
                entryStream.CopyTo(outputStream);
            }
        }
    }
}

// Async variants (use OpenAsyncReader to get IAsyncReader)
using (var stream = File.OpenRead("file.zip"))
await using (var reader = await ReaderFactory.OpenAsyncReader(stream))
{
    while (await reader.MoveToNextEntryAsync())
    {
        await reader.WriteEntryToFileAsync(
            @"C:\output\" + reader.Entry.Key,
            cancellationToken: cancellationToken
        );
    }

    // Async extraction of all entries
    await reader.WriteAllToDirectoryAsync(
        @"C:\output",
        cancellationToken: cancellationToken
    );
}
```

---

## Writer API Methods

### Creating Archives (Streaming)

```csharp
using (var stream = File.Create("output.zip"))
using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Zip, CompressionType.Deflate))
{
    // Write single file
    using (var fileStream = File.OpenRead("source.txt"))
    {
        writer.Write("entry.txt", fileStream, DateTime.Now);
    }
    
    // Write directory
    writer.WriteAll("C:\\source", "*", SearchOption.AllDirectories);
    writer.WriteAll("C:\\source", "*.txt", SearchOption.TopDirectoryOnly);
}

// Async variants: use OpenAsyncWriter to get IAsyncWriter
await using var stream = File.Create("output.zip");
await using var writer = await WriterFactory.OpenAsyncWriter(stream, ArchiveType.Zip, new WriterOptions(CompressionType.Deflate), cancellationToken);

using (var fileStream = File.OpenRead("source.txt"))
{
    await writer.WriteAsync("entry.txt", fileStream, DateTime.Now, cancellationToken);
}

await writer.WriteAllAsync("C:\\source", "*", SearchOption.AllDirectories, cancellationToken);
```

---

## Common Options

### Decompression dictionary limits

`SharpCompress.Common.DictionarySizeLimits` contains process-wide static size limits
in bytes. Set them once at application startup, not around individual requests:

```csharp
// Opt in only when trusted archives require larger dictionaries.
DictionarySizeLimits.Rar5 = 256L << 20;
```

| Static property | Default maximum |
| --- | --- |
| `Rar4` | 4 MiB (the RAR4 format maximum) |
| `Rar5` | 64 MiB |
| `Lzma` (raw LZMA, LZip, ZIP, 7z) | 64 MiB |
| `Lzma2` (retained history in XZ, 7z) | 64 MiB |
| `Ppmd` (ZIP, 7z, RAR models) | 64 MiB |
| `ZStandard` (streaming windows) | 128 MiB |

Limits are read directly by the shared codecs, so Archive, Reader, direct decoder,
sync, and async paths use the same settings. LZMA2 checks the retained history
before growing the dictionary, rather than rejecting a large declared window.
No reader options or decoder overloads are needed. Settings require positive values;
invalid assignments throw `ArgumentOutOfRangeException` without changing the setting.
Configured-limit rejections throw `DictionarySizeLimitExceededException`, a sealed
subclass of `InvalidFormatException`, with read-only `Format` (`string`),
`RequestedSize` (`long`), and `MaximumSize` (`long`) properties; sizes are in bytes.
Nonpositive sizes still throw plain `InvalidFormatException`. Zstandard streaming
preserves `ZstdException` with `ZSTD_error_frameParameter_windowTooLarge` and exposes
the limit exception through `InnerException`.

For LZMA and LZMA2 with a known unpacked size, the decoder limit and
`RequestedSize` apply to `max(4096, min(declaredDictionary, unpackedSize))`.
This permits even UInt32-sized dictionary declarations for small outputs without
allocating those declared sizes. Unknown-size streams retain the Int32 window
restriction. 7z uses each coder's own unpacked size (including solid-folder
restarts); parallel LZMA2 workers use their individual block sizes. XZ uses its
optional block-header uncompressed size; ZIP and seekable LZip use sizes already
available to their decoding paths. No extra reads are performed to discover sizes.

Zstandard's minimum
configurable window limit is 1 KiB, and its maximum is 1 GiB in a 32-bit process
or 2 GiB in a 64-bit process. Values outside that inclusive range are rejected
at assignment. Format and engine restrictions still apply.

These are dictionary/window or model limits, not total-memory, output-size, or
concurrency limits. Pool rounding and allocator overhead can increase actual memory.
Shared PPMd allocators also apply the model limit during compression. Fixed/bounded
codecs retain their format-defined bounds. Custom providers must enforce their own
limits. Zstandard's one-shot `Unwrap` APIs retain their existing output-size bounds.

The fork's former per-reader decoder memory option has been removed in favor of
these shared codec limits. Configure the relevant static properties at startup;
7z dictionary limits now apply when the codec opens, including encoded headers,
rather than preflighting every dictionary while listing metadata.

LZMA/LZMA2 compression does not apply decoder limits. The 7z writer accepts custom
`LzmaProperties` dictionaries larger than 64 MiB in serial, solid, and parallel
mode; reading that output requires an appropriate process-wide limit. The default
writer dictionary is 1 MiB and `CompressionLevel` does not select a larger one.

RAR5 dictionaries of 2 GiB or larger remain unsupported by this decoder, regardless
of the configured limit. RAR3 custom VM programs and invalid standard-filter
parameters throw `InvalidFormatException`. Malformed 7z PPMd properties also throw
`InvalidFormatException`; sizes beyond the managed allocator's capacity remain
unsupported even if the configured model limit is raised.

### ReaderOptions

Use preset properties and fluent helpers for common configurations:

```csharp
// External stream with password and custom encoding
var options = ReaderOptions.ForExternalStream
    .WithPassword("password")
    .WithArchiveEncoding(new ArchiveEncoding { Default = Encoding.GetEncoding(932) });

using (var archive = ZipArchive.OpenArchive("file.zip", options))
{
    // ...
}

// Open-time presets
var external = ReaderOptions.ForExternalStream;
var owned = ReaderOptions.ForFilePath;
var encrypted = ReaderOptions.ForEncryptedArchive("password");
var encoded = ReaderOptions.ForEncoding(new ArchiveEncoding { Default = Encoding.UTF8 });
var sfx = ReaderOptions.ForSelfExtractingArchive("password");

// Faster detection when the container is known
var hinted = ReaderOptions.ForExternalStream.WithExtensionHint("tar.gz");

// Override the rewind buffer for a non-seekable stream with a large detection probe
var buffered = ReaderOptions.ForExternalStream.WithRewindableBufferSize(1_048_576);

// Opt in to formats' optional parallel decode (e.g. 7-Zip's automatic parallel LZMA2
// solid-folder decode); default is sequential decoding
var parallel = ReaderOptions.ForExternalStream.WithEnableParallelism(true);

// Extraction presets
var safeOptions = ExtractionOptions.SafeExtract;  // No overwrite
var flatOptions = ExtractionOptions.FlatExtract;  // No directory structure
var metadataOptions = ExtractionOptions.PreserveMetadata; // Keep timestamps and attributes

// Tune extraction copy buffering
var extractionOptions = new ExtractionOptions
{
    BufferSize = 131072,
    CheckCrc = true, // Default: validate entry checksums when archive metadata provides one
};

// Factory defaults:
// - file path / FileInfo overloads use LeaveStreamOpen = false
// - stream overloads use LeaveStreamOpen = true
```

`LookForHeader` searches for embedded RAR signatures up to 4 MiB from the starting
position and 7z signatures up to 8 MiB on seekable streams. For non-seekable reader
auto-detection with `LookForHeader` enabled, leave `RewindableBufferSize` unset to
use the larger default. If you set it explicitly, it must cover the RAR prefix
and signature.

Alternative: traditional object initializer:

```csharp
var options = new ReaderOptions
{
    Password = "password",
    LeaveStreamOpen = true,
    ArchiveEncoding = new ArchiveEncoding { Default = Encoding.GetEncoding(932) },
    ExtensionHint = "zip",
    LookForHeader = true,
    DisableCheckIncomplete = false,
    BufferSize = 81920,
    RewindableBufferSize = 1_048_576,
    EnableParallelism = false,
};

var extractionOptions = new ExtractionOptions
{
    ExtractFullPath = true,
    Overwrite = true,
    BufferSize = 131072,
};
```

### WriterOptions

Factory methods provide a clean, discoverable way to create writer options:

```csharp
// Factory methods for common archive types
var zipOptions = WriterOptions.ForZip()                           // ZIP with Deflate
    .WithCompressionLevel(9)                                      // 0-9 for Deflate
    .WithLeaveStreamOpen(false);                                  // Close stream when done

var tarOptions = WriterOptions.ForTar(CompressionType.GZip)       // TAR with GZip
    .WithLeaveStreamOpen(false);

var gzipOptions = WriterOptions.ForGZip()                         // GZip file
    .WithCompressionLevel(6);

archive.SaveTo("output.zip", zipOptions);
```

Use typed writer options when a format exposes extra settings:

`WriterFactory.OpenWriter` and `WriterFactory.OpenAsyncWriter` accept `ZipWriterOptions`
through `IWriterOptions`. `UseZip64` supports both seekable and non-seekable output;
non-seekable entries use 64-bit data descriptors, even when their final sizes are small.
Enable it before writing an entry whose compressed or uncompressed size may reach 4 GiB.

```csharp
// ZIP archive-level options
var zipWriterOptions = new ZipWriterOptions(CompressionType.Deflate)
{
    ArchiveComment = "Created by SharpCompress",
    UseZip64 = true,
    CompressionLevel = 9,
};

// ZIP per-entry options
using (var writer = new ZipWriter(outputStream, zipWriterOptions))
using (var source = File.OpenRead("source.txt"))
{
    writer.Write("entry.txt", source, new ZipWriterEntryOptions
    {
        CompressionType = CompressionType.ZStandard,
        CompressionLevel = 3,
        EntryComment = "per-entry comment",
        ModificationDateTime = DateTime.UtcNow,
        EnableZip64 = true,
    });
}

// TAR-specific options
var tarOptions = new TarWriterOptions(CompressionType.GZip, finalizeArchiveOnClose: true)
{
    HeaderFormat = TarHeaderWriteFormat.GNU_TAR_LONG_LINK,
};

// GZip-specific options
var gzipOptions = new GZipWriterOptions(compressionLevel: 9);

// 7z writing requires a seekable output stream; solid blocks are opt-in
var sevenZipOptions = new SevenZipWriterOptions(CompressionType.LZMA2)
{
    CompressHeader = true,
    LzmaProperties = new LzmaEncoderProperties(),
};
```

Alternative: traditional constructor with object initializer:

```csharp
var options = new WriterOptions(CompressionType.Deflate)
{
    CompressionLevel = 9,
    LeaveStreamOpen = true,
};
archive.SaveTo("output.zip", options);
```

`WriterOptions.EnableParallelism` (also available on `ZipWriterOptions`, `TarWriterOptions`, `GZipWriterOptions`, and `SevenZipWriterOptions`) opts in to a format's optional parallel encode. `SevenZipWriterOptions.EnableParallelism` enables parallel folder and LZMA2 block encoding; see Parallel 7z encoding below. Other writer implementations currently reserve this option for future use. It mirrors `ReaderOptions.EnableParallelism`.

### LZMA encoder selection

`SharpCompress.Compressors.LZMA.LzmaEncoderProperties` has an overload
`(bool eos, int dictionary, int numFastBytes, LzmaMatchFinder matchFinder, LzmaEncoderMode mode)`.
`MatchFinder` and `Mode` are read-only properties. Match finders are `BT2`, `BT4`,
and `HC4`; parsing modes are `Fast` and `Normal`. All six combinations work with
LZMA and LZMA2, synchronously and asynchronously. Existing constructors retain
BT4 + normal parsing and byte-identical LZMA output. Invalid enum values throw
`InvalidParamException`.

```csharp
var fastProperties = new LzmaEncoderProperties(
    eos: false, dictionary: 1 << 20, numFastBytes: 32,
    matchFinder: LzmaMatchFinder.HC4, mode: LzmaEncoderMode.Fast);
```

Assign these properties to `SevenZipWriterOptions.LzmaProperties` for either codec.
`LzmaStream.Create(fastProperties, isLzma2: true, outputStream)` writes a raw
LZMA2 stream; use `false` for raw LZMA. Keep the returned `Properties` bytes for
decoding. Compression leaves the output stream open. `WriteAsync` and
`DisposeAsync` use asynchronous output I/O. LZMA2 framing supplies its own end
marker, regardless of `eos`; preset dictionaries are not supported for LZMA2
compression and are rejected with `InvalidParamException`.

### 7z solid blocks and branch filters

`SevenZipWriter.BeginSolidBlock(SevenZipSolidBlockOptions? options = null)` starts a
folder and closes any previous block. Non-empty files written before
`EndSolidBlock()` share one encoder in write order. `EndSolidBlockAsync(CancellationToken
cancellationToken = default)` flushes with asynchronous output I/O. `WriteAsync`
works inside the same blocks; disposal also ends an open block. Begin is synchronous
and may flush the previous block: async callers should await `EndSolidBlockAsync`
before beginning another. Empty files and directories never enter a folder.

`SevenZipSolidBlockOptions` has mutable optional properties:

- `CompressionType` (`CompressionType?`): `None`, `LZMA`, or `LZMA2`; null inherits the writer's codec.
- `LzmaProperties` (`LzmaEncoderProperties?`): null inherits the writer's properties.
- `Filter` (`SevenZipFilter`): `None` (default), `X86` (BCJ), or `Arm64`. BCJ2 encoding is not supported.
- `ExpectedSize` (`long?`): non-negative expected input bytes, used only to reduce the dictionary
  with the per-file normalization rule (4 KiB minimum). Null retains the configured dictionary.

Settings are captured at Begin. Filters operate continuously across file boundaries.
With `Password`, each folder uses one AES stream and its own random IV; `EncryptHeader`
continues to encrypt metadata. Blocks stream directly to the destination without buffering
all input, and progress is reported per file. Outside blocks, files retain the existing
independent compression and output representation.

For automatic grouping, set `SevenZipWriterOptions.Solid = true` (default false).
`SolidBlockSize` defaults to 64 MiB and `SolidBlockFileCount` to 1,000; both must be
positive. Limits apply between non-empty files. A known-size file starts a new block
if adding it would exceed the size limit; an oversized file occupies its own block.
For non-seekable input the size is known only after writing, so a block can exceed
the byte limit by the last file. Files are never split. Calling `BeginSolidBlock`
permanently disables automatic grouping for that writer; subsequent files outside
explicit blocks are independent.
### 7z entry metadata and Store

`SevenZipWriterOptions.CompressionType` accepts `None` (Store using the Copy coder),
`LZMA`, or `LZMA2` (default). All three support `Password` encryption. `EncryptHeader`
requires a password and always uses LZMA for the header.

`SevenZipWriterEntryOptions` is a mutable value type with nullable `DateTime`
properties `CreationTime`, `LastAccessTime`, and `ModificationTime` (UTC), and nullable
`uint Attributes`. Use it with `SevenZipWriter.Write(string, Stream, SevenZipWriterEntryOptions)`
or `WriteDirectory(string, SevenZipWriterEntryOptions)`. Their `WriteAsync` and
`WriteDirectoryAsync` twins additionally accept an optional `CancellationToken`.

Null times are omitted. Attributes pass through unchanged, except that directories
always have `0x10` ORed in and files without attributes get `0x20` (archive), so the
attribute vector stays fully defined. Windows attributes occupy the low 16 bits. With
bit `0x8000` set, the high 16 bits hold the Unix mode, for example `0x81A48000` for a
regular file with mode 0644. `SevenZipArchive` exposes the times as `CreatedTime`,
`LastAccessedTime`, and `LastModifiedTime`. `Attrib` is unchanged (the Windows
attributes); `SevenZipEntry.ExtendedAttrib` exposes the raw 32-bit value as a signed
`int?` (use `unchecked((uint)entry.ExtendedAttrib.Value)` for the unsigned value).

Read times retain the reader's local-time convention; use ToUniversalTime() to compare them with UTC input.

The existing nullable modification-time overloads retain their default file attribute
`0x20` and directory attribute `0x10`, and their existing output. The value type keeps
calls with a literal `null` bound to those overloads.

### Extraction behavior

`ZipArchiveEntry.OpenEntryStreamAsync` and `TarArchiveEntry.OpenEntryStreamAsync` are virtual and support newly added writable entries as well as entries read from an archive. Opening a new writable entry checks cancellation, rewinds its supplied stream, and returns a non-owning wrapper. Disposing that wrapper leaves the supplied stream open; archive disposal follows the entry's `closeStream` setting.

```csharp
var options = new ExtractionOptions
{
    ExtractFullPath = true,                         // Recreate directory structure
    Overwrite = true,                               // Overwrite existing files
    PreserveFileTime = true,                        // Keep original timestamps
    CheckCrc = true                                 // Validate payload checksums when available
};

using (var archive = ZipArchive.OpenArchive("file.zip"))
{
    archive.WriteToDirectory(@"C:\output", options);
}
```

`CheckCrc` validates archive-level payload checksums when the format stores reliable metadata, such as ZIP CRC32 values. Formats without payload checksums skip this validation. Decompressor integrity checks that are required to decode a stream may still fail even when `CheckCrc` is disabled.

Set `MaxEntryBytes` to cap each entry's output and `MaxTotalBytes` to cap the combined output of a single extraction call. These options apply to sync and async archive and reader extraction methods that accept `ExtractionOptions`, including archive-entry `WriteTo` overloads that write to a stream. Both accept non-negative byte counts and default to `null` (unlimited). A limit of zero permits empty entries.

The limits count payload bytes actually copied, not archive-reported sizes. Exceeding a limit throws `ExtractionException` before writing beyond it. Extraction is not rolled back: completed files and a partial file may remain. A forward-only reader is cancelled on a limit failure and cannot continue. Limits do not cap the number of files, decoder memory, or disk space used by filesystem metadata.

WinZip AES authentication is always checked, including when `CheckCrc` is disabled. Complete or dispose entry streams to verify authentication; plaintext returned before completion must not be treated as authenticated. Invalid authentication tags throw `InvalidFormatException`, and missing ciphertext or tag bytes throw `IncompleteArchiveException`.

7z archive and reader entry streams always validate a defined CRC32 when the declared entry size is reached, including when extraction options set `CheckCrc = false`. A mismatch throws `SharpCompress.Common.ChecksumMismatchException`, derived from `InvalidFormatException`, with a public `ChecksumMismatchException(string message)` constructor. For AES-encrypted folders the message notes that the password may be wrong; CRC failure cannot distinguish a wrong password from damaged data. A folder ending before the declared entry size throws `EndOfStreamException`, even when no CRC is defined. Stopping early and disposing does not validate the unread payload. These rules apply to synchronous and asynchronous reads and extraction helpers.

Opening another archive entry after a partial read restarts the solid-folder decoder. Fully read and disposed entries retain the sequential decoder-reuse optimization. Finish using each entry stream before opening the next; opening another entry can invalidate the previous decoder.

7z AES key derivation accepts iteration exponents 0 through 24 and the special `0x3F` direct-key mode. Larger iteration exponents throw `NotSupportedException` before key derivation, including when salt and IV are absent.

When using `SymbolicLinkHandler`, directory extraction rejects link targets outside the extraction root and never follows symbolic links or reparse points while extracting later entries. The handler itself remains trusted application code.

### Options matrix

```text
ReaderOptions: open-time behavior (password, encoding, stream ownership)
ExtractionOptions: extract-time behavior (overwrite, paths, timestamps, attributes, symlinks, output limits)
WriterOptions: write-time behavior (compression type/level, encoding, stream ownership)
ZipWriterEntryOptions: per-entry ZIP overrides (compression, level, timestamps, comments, zip64)
```

### Compression Providers

`ReaderOptions` and `WriterOptions` expose a `Providers` registry that controls which `ICompressionProvider` implementations are used for each `CompressionType`. The registry defaults to `CompressionProviderRegistry.Default`, so you only need to set it if you want to swap in a custom provider (for example the `SystemGZipCompressionProvider` or `SystemDeflateCompressionProvider`). The selected registry is honored by Reader/Writer APIs, Archive APIs, and async entry-stream extraction paths.

```csharp
var registry = CompressionProviderRegistry.Default
    .With(new SystemGZipCompressionProvider())
    .With(new SystemDeflateCompressionProvider());
var readerOptions = ReaderOptions.ForFilePath.WithProviders(registry);
var writerOptions = new WriterOptions(CompressionType.GZip)
{
    CompressionLevel = 6,
}.WithProviders(registry);

using var reader = ReaderFactory.OpenReader(input, readerOptions);
using var writer = WriterFactory.OpenWriter(output, ArchiveType.GZip, writerOptions);
```

Registry API summary:

```text
CompressionProviderRegistry.Default: built-in provider registry
CompressionProviderRegistry.Empty: empty registry, primarily useful for tests
With(provider): returns a new registry with that provider added or replaced
GetProvider(type): returns the registered ICompressionProvider, or null
CreateCompressStream(...): creates a compression stream or throws if unsupported
CreateDecompressStream(...): creates a decompression stream or throws if unsupported
CreateCompressStreamAsync(...): async stream creation counterpart
CreateDecompressStreamAsync(...): async stream creation counterpart
GetCompressingProvider(type): returns ICompressionProviderHooks when available
```

`ICompressionProvider` implementations declare their `CompressionType`, whether they support compression/decompression, and create sync/async streams. For simple providers, derive from `CompressionProviderBase`; it supplies default async implementations that delegate to the synchronous methods. For read-only codecs, derive from `DecompressionOnlyProviderBase`.

```csharp
public sealed class CustomGZipProvider : CompressionProviderBase
{
    public override CompressionType CompressionType => CompressionType.GZip;
    public override bool SupportsCompression => true;
    public override bool SupportsDecompression => true;

    public override Stream CreateCompressStream(Stream destination, int compressionLevel) =>
        new GZipStream(destination, CompressionMode.Compress, leaveOpen: false);

    public override Stream CreateDecompressStream(Stream source) =>
        new GZipStream(source, CompressionMode.Decompress, leaveOpen: false);
}
```

`CompressionContext` carries metadata that providers may need when creating streams, including `InputSize`, `OutputSize`, `Properties`, `CanSeek`, `FormatOptions`, and `ReaderOptions`. Use `CompressionContext.FromStream(stream)` to populate stream-derived values, `WithReaderOptions(...)` to attach reader metadata, and `ResolveArchiveEncoding()` to get the archive header encoding from the context.

When a format needs additional initialization/finalization data (LZMA, PPMd, etc.) the registry exposes `GetCompressingProvider` which returns the `ICompressionProviderHooks` contract; the rest of the API continues to flow through `Providers`, including pre/properties/post compression hook data.

---

## Compression Types

### Available Compressions

```csharp
// For creating archives
CompressionType.None       // No compression (store)
CompressionType.GZip       // GZip wrapper/combined tar compression
CompressionType.Deflate    // DEFLATE (default for ZIP/GZip)
CompressionType.Deflate64  // Deflate64
CompressionType.BZip2      // BZip2
CompressionType.LZMA       // LZMA (for 7Zip, LZip, XZ)
CompressionType.LZMA2      // LZMA2 (for 7Zip/XZ)
CompressionType.BCJ        // 7Zip branch converter filter
CompressionType.BCJ2       // 7Zip branch converter filter
CompressionType.LZip       // LZip wrapper/combined tar compression
CompressionType.Xz         // XZ wrapper/combined tar compression
CompressionType.PPMd       // PPMd (for ZIP)
CompressionType.Rar        // RAR compression (read-only)
CompressionType.Lzw        // LZW, including .Z/tar.Z reading
CompressionType.Shrink     // ZIP shrink (read-only)
CompressionType.Reduce1    // ZIP reduce methods (read-only)
CompressionType.Reduce2
CompressionType.Reduce3
CompressionType.Reduce4
CompressionType.Explode    // ZIP implode/explode (read-only)
CompressionType.Squeezed   // ARC/ARJ legacy compression (read-only)
CompressionType.Packed     // ARC legacy compression (read-only)
CompressionType.Crunched   // ARC legacy compression (read-only)
CompressionType.Squashed   // Legacy compression (read-only)
CompressionType.Crushed    // Legacy compression (read-only)
CompressionType.Distilled  // Legacy compression (read-only)
CompressionType.ZStandard  // ZStandard
CompressionType.ArjLZ77    // ARJ compression (read-only)
CompressionType.AceLZ77    // ACE compression (read-only)
CompressionType.Unknown

// For Tar archives with compression
// Use WriterFactory to create compressed tar archives
using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, CompressionType.GZip))  // Tar.GZip
using (var writer = WriterFactory.OpenWriter(stream, ArchiveType.Tar, CompressionType.BZip2)) // Tar.BZip2
```

### Archive Types

```csharp
ArchiveType.Zip
ArchiveType.Tar
ArchiveType.GZip
ArchiveType.Rar
ArchiveType.SevenZip
ArchiveType.Arc
ArchiveType.Arj
ArchiveType.Ace
ArchiveType.Lzw
```

---

## Patterns & Examples

### Extract with Error Handling

```csharp
try
{
    using (var archive = ZipArchive.OpenArchive("archive.zip", 
        ReaderOptions.ForEncryptedArchive("password")))
    {
        archive.WriteToDirectory(@"C:\output");
    }
}
catch (CryptographicException)
{
    Console.WriteLine("Password required");
}
catch (ArchiveException)
{
    Console.WriteLine("Archive is invalid");
}
catch (SharpCompressException ex)
{
    Console.WriteLine($"Error: {ex.Message}");
}
```

### Extract with Progress

```csharp
var progress = new Progress<ProgressReport>(report =>
{
    Console.WriteLine($"Extracting {report.EntryPath}: {report.PercentComplete}%");
});

var options = ReaderOptions.ForFilePath.WithProgress(progress);
using (var archive = ZipArchive.OpenArchive("archive.zip", options))
{
    archive.WriteToDirectory(@"C:\output");
}
```

### Async Extract with Cancellation

Async archive and reader/writer operations dispose SharpCompress resources asynchronously on every target, including .NET Framework 4.8 and .NET Standard 2.0. `SharpCompressStream.DisposeAsync()` and `ZlibStream.DisposeAsync()` are available on every target; stream wrappers forward disposal to runtime `IAsyncDisposable` implementations where available, falling back to synchronous disposal only for streams that do not support it.

```csharp
var cts = new CancellationTokenSource();
cts.CancelAfter(TimeSpan.FromMinutes(5));

try
{
    await using (var archive = await ZipArchive.OpenAsyncArchive("archive.zip"))
    {
        await archive.WriteToDirectoryAsync(
            @"C:\output",
            cancellationToken: cts.Token
        );
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("Extraction cancelled");
}
```

### Create with Custom Compression

```csharp
using (var archive = ZipArchive.CreateArchive())
{
    archive.AddAllFromDirectory(@"D:\source");
    
    // Fastest
    archive.SaveTo("fast.zip", new WriterOptions(CompressionType.Deflate)
    {
        CompressionLevel = 1
    });
    
    // Balanced (default)
    archive.SaveTo("normal.zip", CompressionType.Deflate);
    
    // Best compression
    archive.SaveTo("best.zip", new WriterOptions(CompressionType.Deflate)
    {
        CompressionLevel = 9
    });
}
```

### Stream Processing (No File I/O)

```csharp
using (var outputStream = new MemoryStream())
using (var archive = ZipArchive.CreateArchive())
{
    // Add content from memory
    using (var contentStream = new MemoryStream(Encoding.UTF8.GetBytes("Hello")))
    {
        archive.AddEntry("file.txt", contentStream);
    }
    
    // Save to memory
    archive.SaveTo(outputStream, CompressionType.Deflate);
    
    // Get bytes
    byte[] archiveBytes = outputStream.ToArray();
}
```

### Buffered Forward-Only Streams

`SharpCompressStream` can wrap streams with buffering for forward-only scenarios:

```csharp
// Wrap a non-seekable stream with buffering
using (var bufferedStream = new SharpCompressStream(rawStream))
{
    // Provides ring buffer functionality for reading ahead
    // and seeking within buffered data
    using (var reader = ReaderFactory.OpenReader(bufferedStream))
    {
        while (reader.MoveToNextEntry())
        {
            reader.WriteEntryToDirectory(@"C:\output");
        }
    }
}
```

Useful for:
- Non-seekable streams (network streams, pipes)
- Forward-only reading with limited look-ahead
- Buffering unbuffered streams for better performance

### Extract Specific Files

```csharp
using (var archive = ZipArchive.OpenArchive("archive.zip"))
{
    var filesToExtract = new[] { "file1.txt", "file2.txt" };
    
    foreach (var entry in archive.Entries.Where(e => filesToExtract.Contains(e.Key)))
    {
        entry.WriteToFile(@"C:\output\" + entry.Key);
    }
}
```

### List Archive Contents

```csharp
using (var archive = ZipArchive.OpenArchive("archive.zip"))
{
    foreach (var entry in archive.Entries)
    {
        if (entry.IsDirectory)
            Console.WriteLine($"[DIR]  {entry.Key}");
        else
            Console.WriteLine($"[FILE] {entry.Key} ({entry.Size} bytes)");
    }
}
```

---

## Common Mistakes

### ✗ Wrong - Stream not disposed

```csharp
var stream = File.OpenRead("archive.zip");
var archive = ZipArchive.OpenArchive(stream);
archive.WriteToDirectory(@"C:\output");
// stream not disposed - leaked resource
```

### ✓ Correct - Using blocks

```csharp
using (var stream = File.OpenRead("archive.zip"))
using (var archive = ZipArchive.OpenArchive(stream))
{
    archive.WriteToDirectory(@"C:\output");
}
// Both properly disposed
```

### ✗ Wrong - Mixing API styles

```csharp
// Loading entire archive then iterating
using (var archive = ZipArchive.OpenArchive("large.zip"))
{
    var entries = archive.Entries.ToList();  // Loads all in memory
    foreach (var e in entries)
    {
        e.WriteToFile(...);  // Then extracts each
    }
}
```

### ✓ Correct - Use Reader for large files

```csharp
// Streaming iteration
using (var stream = File.OpenRead("large.zip"))
using (var reader = ReaderFactory.OpenReader(stream))
{
    while (reader.MoveToNextEntry())
    {
        reader.WriteEntryToDirectory(@"C:\output");
    }
}
```

---

## Low-Level XZ Memory Reads

On .NET 6 and later, `SharpCompress.Compressors.Xz.XZStream` and `XZBlock`
override `ReadAsync(Memory<byte>, CancellationToken)` with a native ValueTask
read path. Array-backed and custom/native memory are supported; CRC32, CRC64,
and SHA-256 checks remain enabled. SHA-256 uses a bounded pooled scratch buffer
when the destination memory cannot expose an array. Read through EOF to validate
the complete stream, including its final block check.

```csharp
using var input = File.OpenRead("input.tar.xz");
using var xz = new SharpCompress.Compressors.Xz.XZStream(input);
using var output = File.Create("output.tar");
var buffer = new byte[65536];
int read;
while ((read = await xz.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
{
    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
}
```

Disposing these low-level XZ streams releases their owned filter buffers without
closing the caller-provided input; dispose the input separately. The existing
array-based async signatures are unchanged.

## CRC-Checking Stream Lifetime

`SharpCompressStream` rejects reading and starting recording after disposal. Its pooled ring buffer is released even when disposal of the underlying stream fails.

`LzmaStream` also rejects reads and writes after disposal. Failed initialization releases internal buffers without closing the supplied stream; successful construction retains the specified `leaveOpen` semantics. Disposal releases internal buffers even if finalization or underlying stream disposal throws.

On modern .NET targets, async LZMA2 reads may prefetch the current compressed
chunk (at most 64 KiB) using async I/O before producing output. They never prefetch
the following chunk header. Decoding the buffered payload uses CPU-only batches
of at most 16 KiB of output between cancellation checks. Cancellation or failure
during a partial fill does not permit unsafe decoding of uninitialized bytes;
disposing the stream returns the input lease. Raw LZMA and legacy-target async
decoding retain their existing streaming paths.

`SharpCompress.Compressors.LZMA.Utilities.CrcCheckStream` validates its expected CRC on disposal. A mismatch throws `ArchiveOperationException`, but pooled buffers are still released. Repeated disposal is safe, including after failed CRC validation. Once disposed, `CanWrite` is `false`, and `Write` / `WriteAsync` throw `ObjectDisposedException`.

## Related Documentation

- [USAGE.md](USAGE.md) - Complete code examples
- [FORMATS.md](FORMATS.md) - Supported formats
- [PERFORMANCE.md](PERFORMANCE.md) - API selection guide

## 7z Decoder Lifetime

Both `Dispose()` and `DisposeAsync()` release a 7z archive's cached folder
decoder, including after partially reading an entry. Temporary encoded-header
decoders are released after parsing or validation failure. Decoder cleanup
returns pooled input and dictionary buffers without closing a borrowed archive
source; the archive's `LeaveStreamOpen` setting still controls source ownership.

For solid archives, prefer `ExtractAllEntries()` / `ExtractAllEntriesAsync()` to
reuse the folder decoder across entries. A reader borrowed from an archive can
be disposed without closing that archive's source.

## 7z Encrypted Decoding Errors

AES-encrypted 7z codec data errors and encrypted-header CRC failures throw `SharpCompress.Common.CryptographicException`,
with the original decoder error in `InnerException`. The exception can indicate either an
incorrect password or corrupt encrypted data; 7z AES has no independent password verifier.
`CryptographicException(string message, Exception inner)` preserves an underlying failure.
Unencrypted codec errors retain their existing behavior. This does not guarantee detection
of every incorrect password, particularly for data without compression or integrity checking.

## 7z Encryption Detection

For 7z archives, `IsEncrypted` is true when any entry has an AES-encrypted data stream.
Streamless empty files and directories are not encrypted. Archives without files return false.

### Update an existing 7z archive

`SharpCompress.Writers.SevenZip.SevenZipUpdate` is a sealed, disposable, single-use
update session. `Open(Stream, ReaderOptions? = null)` and
`OpenAsync(Stream, ReaderOptions? = null, CancellationToken = default)` read a
seekable source, which always remains open, including after disposal. Split
sources are unsupported. `IsSourceEncrypted` includes encrypted headers.

`Entries` is an `IReadOnlyList<SevenZipUpdateEntry>` in source order. Each entry
exposes `Index`, current `Name`, `IsDirectory`, `IsAnti`, `Size`, nullable `Crc`,
`CreationTime`, `LastAccessTime`, `ModificationTime`, nullable raw `uint` attributes
(`Attributes`, including Unix modes), `FolderIndex` (-1 for streamless entries),
`FolderPackedSize` (total packed bytes of the source folder, or 0 for streamless entries),
and `IsDeleted`. Edit entries through `Delete(int)`, `Rename(int, string)` and
`SetMetadata(int, SevenZipWriterEntryOptions)`. Metadata replacement includes all
three times and attributes; null omits the field. If any entry has attributes,
undefined attributes receive the directory/file defaults 0x10/0x20.

```csharp
void WriteTo(Stream destination, SevenZipWriterOptions options,
    Action<SevenZipWriter>? add = null);
ValueTask WriteToAsync(Stream destination, SevenZipWriterOptions options,
    Func<SevenZipWriter, CancellationToken, ValueTask>? add = null,
    CancellationToken cancellationToken = default);
```

The destination must be a separate, writable, seekable stream; its ownership
follows `LeaveStreamOpen`. The optional callback adds files, directories and solid
blocks after kept entries and before finalization. Do not dispose its writer.
After writing starts, further mutations or writes throw `InvalidOperationException`.
Invalid entry indexes throw `ArgumentOutOfRangeException`. Renames use writer path
normalization. Source entries retain their relative order, followed by additions.

Unchanged folders copy all packed streams and coder metadata without invoking a
codec. Partial deletion decodes the folder once and streams surviving entries into
one solid block using the destination codec and LZMA properties. X86/ARM64 filters
are retained only with LZMA2. Fully deleted folders disappear. A change in data
encryption or password also requires recompression. Encrypted folders can copy
only with the same ordinal password; copied folders keep their salt and IV.
Destination header encryption follows `EncryptHeader`. Anti-items, streamless
states, defined timestamps and raw attributes survive; start positions, dummy
properties and comments are dropped.

Progress reports packed bytes for copied folders and uncompressed bytes for
recompressed or added files, using the existing writer progress mechanism.
Synchronous updates use synchronous I/O; asynchronous updates use asynchronous
I/O with cancellation, without mixing decoder modes.

### Parallel 7z encoding

`SevenZipWriterOptions.EnableParallelism` opts into ordered parallel encoding (default `false`,
which retains the existing byte-for-byte encoding path). `MaxThreads` defaults to
`Environment.ProcessorCount` and must be at least 1. `MemoryBudget` is a nullable byte limit
(default `null`); non-null values must be positive. These limits apply only to parallel encoding,
including recompression and additions through `SevenZipUpdate`.

LZMA2 jobs normally split each folder at `clamp(4 * reduced dictionary size, 1 MiB, 256 MiB)`.
When the total input is known (a seekable non-solid source or a solid block's `ExpectedSize`)
and this gives fewer blocks than `MaxThreads`, the block size shrinks to
`ceil(size / MaxThreads)` rounded up to 1 MiB, at least the reduced dictionary and 1 MiB,
and at most the normal block size. Unknown sizes retain the normal block size.
LZMA uses one job per folder. Copy uses no compression worker. File CRCs and branch filtering
remain sequential, as do ordered output, packed CRCs and each folder's AES-CBC encryption.
Unencrypted output is deterministic for fixed options, including `MaxThreads`. Adaptive splitting
can change output across thread counts; unknown sizes and sizes with enough normal blocks retain
the same splitting. Encryption continues to use fresh random IVs. Splitting can change compression
ratio compared with serial encoding.

Thread slots count unfinished compression jobs; any completed worker releases its slot even
when an earlier job is still running. Finished heads are committed eagerly in order.
Admission charges input and output buffers plus encoder memory: `11.5 * dictionary + 4 MiB`
for BT2/BT4, or `7.5 * dictionary + 4 MiB` for HC4. Input/output storage spills to a temporary
file above 256 MiB per buffer (only unsplittable LZMA folders reach it); output allowance includes
framing overhead. Finished jobs are charged only their actual output length until committed.
With no budget, admission stops while finished uncommitted output exceeds
`max(256 MiB, MaxThreads * 32 MiB)`; jobs already running can still finish above that threshold.
If nothing is running, one job may always be admitted, even above the budget or output threshold.
At most one additional input block is pending. The budget is an estimate for jobs, not a
process-wide managed-memory limit.
Async cancellation stops waiting and encoding; failure cleanup joins workers and releases
pooled buffers and temporary files. Input streams are fully consumed before `Write*` returns.

### Aborting 7z writes and updates

`public void SevenZipWriter.Abort()` and `public void SevenZipUpdate.Abort()`
are idempotent. Call them when abandoning an operation. They cancel queued parallel
work without draining or waiting for compression and suppress all further archive
output, including the final header on `Dispose()` / `DisposeAsync()`. Worker buffers
are released as cancellation completes. Dispose the writer normally afterward to
release its destination according to `LeaveStreamOpen`. `EndSolidBlock()` and
`EndSolidBlockAsync(CancellationToken)` are no-ops after abort. These objects remain
single-use and are not thread safe; call abort from the owning flow (including an
additions callback), not concurrently with a write. Update failures automatically
abort their writer. Discard the partial destination after failure or cancellation.

During update recompression, every decoded source file read (including deleted
files skipped within a retained folder) is checked against its stored CRC when
defined. Mismatches throw `ChecksumMismatchException` (an `InvalidFormatException`).
Truncated substreams and overflowing source sizes throw `InvalidFormatException`
with the original `EndOfStreamException` or `OverflowException` as inner exception.
Malformed LZMA data is also wrapped as `InvalidFormatException`, retaining the decoder exception.
Unsupported coders throw `NotSupportedException` identifying the coder. Cancellation
throws `OperationCanceledException`; additions callback exceptions propagate.
Raw-copied folders retain their original checksums and are not decoded or validated.

Updates preserve modeled names, timestamps, attributes and anti flags, but do not
preserve archive properties, StartPos, unknown property IDs or out-of-range FILETIMEs.
SFX prefixes are not preserved: opening an update with `LookForHeader` or a source
position other than zero throws `NotSupportedException`.

Parallel writing with a password keeps input and compressed staging buffers in
memory; it never spills plaintext to a temporary file. Admission charges their full
estimated size. As with other jobs, a single job can exceed `MemoryBudget`, and an
unsplittable LZMA folder may require substantial memory.
