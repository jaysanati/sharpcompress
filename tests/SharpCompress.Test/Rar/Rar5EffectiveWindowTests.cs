using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives.Rar;
using SharpCompress.Common;
using SharpCompress.Common.Rar.Headers;
using SharpCompress.Compressors.Xz;
using SharpCompress.Readers;
using SharpCompress.Readers.Rar;
using SharpCompress.Test.Streams;
using Xunit;

namespace SharpCompress.Test.Rar;

[Collection(DictionarySizeLimitCollection.Name)]
public class Rar5EffectiveWindowTests
{
    private const string MixedSizes = "Rar5.window-sizes.rar";
    private const int OneGiBExponent = 13;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NonSolid_Entries_Read_With_Capped_Windows(bool archiveApi, bool useAsync)
    {
        using var limits = new DictionarySizeLimitScope();
        DictionarySizeLimits.Rar5 = 256L << 20;
        using var input = OpenWithDictionary(MixedSizes, OneGiBExponent);
        var entries = await ReadEntries([input], archiveApi, useAsync);

        // The three consecutive entries require a 512 KiB, 256 KiB, and 1 MiB
        // window. The first ends exactly at the logical window boundary.
        Assert.Collection(
            entries,
            entry => AssertRepeatedContent(entry, "01-medium.bin", "medium", 512 << 10),
            entry => AssertRepeatedContent(entry, "02-small.bin", "small", 1024),
            entry => AssertRepeatedContent(entry, "03-large.bin", "large", (512 << 10) + 1)
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NonSolid_Limit_Reports_Rounded_Window(bool archiveApi, bool useAsync)
    {
        using var limits = new DictionarySizeLimitScope();
        DictionarySizeLimits.Rar5 = 512L << 10;
        using var input = OpenWithDictionary(MixedSizes, OneGiBExponent);
        var exception = await Assert.ThrowsAsync<DictionarySizeLimitExceededException>(() =>
            ReadEntries([input], archiveApi, useAsync)
        );
        DictionarySizeLimitTests.AssertLimit(exception, "RAR5", 1L << 20, 512L << 10);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Solid_Archive_Keeps_Declared_Window_From_First_Entry(
        bool archiveApi,
        bool useAsync
    )
    {
        using var limits = new DictionarySizeLimitScope();
        DictionarySizeLimits.Rar5 = 256L << 10;
        using (
            var input = File.OpenRead(Path.Combine(TestBase.TEST_ARCHIVES_PATH, "Rar5.solid.rar"))
        )
        {
            var exception = await Assert.ThrowsAsync<DictionarySizeLimitExceededException>(() =>
                ReadEntries([input], archiveApi, useAsync, maxEntries: 1)
            );
            DictionarySizeLimitTests.AssertLimit(exception, "RAR5", 1L << 20, 256L << 10);
        }

        DictionarySizeLimits.Rar5 = 1L << 20;
        using var allowed = File.OpenRead(
            Path.Combine(TestBase.TEST_ARCHIVES_PATH, "Rar5.solid.rar")
        );
        AssertOriginalContent(await ReadEntries([allowed], archiveApi, useAsync));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Unknown_Unpacked_Size_Keeps_Declared_Window(bool archiveApi, bool useAsync)
    {
        using var limits = new DictionarySizeLimitScope();
        DictionarySizeLimits.Rar5 = 256L << 20;
        using var input = OpenWithDictionary(MixedSizes, OneGiBExponent, unknownSize: true);
        var exception = await Assert.ThrowsAsync<DictionarySizeLimitExceededException>(() =>
            ReadEntries([input], archiveApi, useAsync, maxEntries: 1)
        );
        DictionarySizeLimitTests.AssertLimit(exception, "RAR5", 1L << 30, 256L << 20);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NonSolid_Split_Entries_Read_With_Capped_Windows(
        bool archiveApi,
        bool useAsync
    )
    {
        using var limits = new DictionarySizeLimitScope();
        DictionarySizeLimits.Rar5 = 256L << 10;
        var streams = Enumerable
            .Range(1, 6)
            .Select(part => OpenWithDictionary($"Rar5.multi.part{part:00}.rar", OneGiBExponent))
            .ToArray();
        try
        {
            AssertOriginalContent(await ReadEntries(streams, archiveApi, useAsync));
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }
        }
    }

    private static void AssertRepeatedContent(
        (string Key, byte[] Bytes) entry,
        string key,
        string pattern,
        int length
    )
    {
        Assert.Equal(key, entry.Key);
        var expected = new byte[length];
        for (var i = 0; i < length; i++)
        {
            expected[i] = (byte)pattern[i % pattern.Length];
        }
        Assert.Equal(expected, entry.Bytes);
    }

    private static void AssertOriginalContent(List<(string Key, byte[] Bytes)> entries)
    {
        // RarCrcStream also checks each decoded file against the CRC in the archive.
        var actual = entries.ToDictionary(
            entry => entry.Key.Replace('\\', '/'),
            entry => ~Crc32.Update(Crc32.DefaultSeed, entry.Bytes.AsSpan())
        );
        Assert.Equal(3, actual.Count);
        Assert.Equal(0xCFB109C8u, actual["exe/test.exe"]);
        Assert.Equal(0x088814E3u, actual["jpg/test.jpg"]);
        Assert.Equal(0x9BD160FAu, actual["тест.txt"]);
    }

    private static async Task<List<(string Key, byte[] Bytes)>> ReadEntries(
        Stream[] streams,
        bool archiveApi,
        bool useAsync,
        int maxEntries = int.MaxValue
    )
    {
        var entries = new List<(string Key, byte[] Bytes)>();
        var options = ReaderOptions.ForExternalStream;
        if (archiveApi && useAsync)
        {
            await using var archive = await RarArchive.OpenAsyncArchive(
                streams,
                options,
                CancellationToken.None
            );
            await foreach (var entry in archive.EntriesAsync.Where(entry => !entry.IsDirectory))
            {
                using var input = await entry.OpenEntryStreamAsync(CancellationToken.None);
                using var output = new MemoryStream();
                await input.CopyToAsync(output, 81920, CancellationToken.None);
                entries.Add((entry.Key!, output.ToArray()));
                if (entries.Count == maxEntries)
                {
                    break;
                }
            }
        }
        else if (archiveApi)
        {
            using var archive = RarArchive.OpenArchive(streams, options);
            foreach (var entry in archive.Entries.Where(entry => !entry.IsDirectory))
            {
                using var input = entry.OpenEntryStream();

                using var output = new MemoryStream();
                input.CopyTo(output);
                entries.Add((entry.Key!, output.ToArray()));
                if (entries.Count == maxEntries)
                {
                    break;
                }
            }
        }
        else
        {
            var forwardOnly = streams.Select(stream => new NonSeekableStream(stream)).ToArray();
            try
            {
                var reader =
                    forwardOnly.Length == 1
                        ? RarReader.OpenReader(forwardOnly[0], options)
                        : RarReader.OpenReader(forwardOnly, options);
                if (useAsync)
                {
                    await using var asyncReader = (IAsyncReader)reader;
                    while (
                        entries.Count < maxEntries
                        && await asyncReader.MoveToNextEntryAsync(CancellationToken.None)
                    )
                    {
                        if (!asyncReader.Entry.IsDirectory)
                        {
                            using var output = new MemoryStream();
                            var key = asyncReader.Entry.Key!;
                            await asyncReader.WriteEntryToAsync(output, CancellationToken.None);
                            entries.Add((key, output.ToArray()));
                        }
                    }
                }
                else
                {
                    using (reader)
                    {
                        while (entries.Count < maxEntries && reader.MoveToNextEntry())
                        {
                            if (!reader.Entry.IsDirectory)
                            {
                                using var output = new MemoryStream();
                                var key = reader.Entry.Key!;
                                reader.WriteEntryTo(output);
                                entries.Add((key, output.ToArray()));
                            }
                        }
                    }
                }
            }
            finally
            {
                foreach (var stream in forwardOnly)
                {
                    stream.Dispose();
                }
            }
        }
        return entries;
    }

    private static MemoryStream OpenWithDictionary(
        string fixture,
        int dictionaryExponent,
        bool unknownSize = false
    )
    {
        var bytes = File.ReadAllBytes(Path.Combine(TestBase.TEST_ARCHIVES_PATH, fixture));
        // The fixtures have plain headers. Keep their payload and file CRCs intact.
        for (var offset = 8; offset < bytes.Length; )
        {
            var cursor = offset + 4; // Header CRC32
            var headerSize = ReadVInt(bytes, ref cursor);
            var headerEnd = cursor + headerSize;
            var type = ReadVInt(bytes, ref cursor);
            if (type == 5) // End of archive, which may be followed by volume padding.
            {
                break;
            }
            var headerFlags = ReadVInt(bytes, ref cursor);
            if ((headerFlags & HeaderFlagsV5.HAS_EXTRA) != 0)
            {
                _ = ReadVInt(bytes, ref cursor); // Extra area size
            }
            var packedSize =
                (headerFlags & HeaderFlagsV5.HAS_DATA) != 0 ? ReadVInt(bytes, ref cursor) : 0;
            if (type == 2 && packedSize != 0)
            {
                var fileFlagsPosition = cursor;
                var fileFlags = ReadVInt(bytes, ref cursor);
                _ = ReadVInt(bytes, ref cursor); // Unpacked size
                _ = ReadVInt(bytes, ref cursor); // Attributes
                if ((fileFlags & FileFlagsV5.HAS_MOD_TIME) != 0)
                {
                    cursor += 4;
                }
                if ((fileFlags & FileFlagsV5.HAS_CRC32) != 0)
                {
                    cursor += 4;
                }

                var compressionPosition = cursor;
                var compressionInfo = ReadVInt(bytes, ref cursor);
                Assert.Equal(2, cursor - compressionPosition);
                compressionInfo = (compressionInfo & ~0x3C00) | (dictionaryExponent << 10);
                bytes[compressionPosition] = (byte)((compressionInfo & 0x7F) | 0x80);
                bytes[compressionPosition + 1] = (byte)(compressionInfo >> 7);
                if (unknownSize)
                {
                    bytes[fileFlagsPosition] |= (byte)FileFlagsV5.UNPACKED_SIZE_UNKNOWN;
                }
                var crc = ~Crc32.Update(
                    Crc32.DefaultSeed,
                    bytes.AsSpan(offset + 4, headerEnd - offset - 4)
                );
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), crc);
            }
            offset = headerEnd + packedSize;
        }
        return new MemoryStream(bytes);
    }

    private static int ReadVInt(byte[] bytes, ref int offset)
    {
        var result = 0;
        for (var shift = 0; shift < 32; shift += 7)
        {
            var next = bytes[offset++];
            result |= (next & 0x7F) << shift;
            if (next < 0x80)
            {
                return result;
            }
        }
        throw new InvalidDataException("Invalid vint in RAR5 test fixture.");
    }
}
