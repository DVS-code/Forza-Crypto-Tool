using System.Buffers.Binary;
using System.IO.Compression;

namespace ForzaCryptoTool;

internal static class Fh6GameDb
{
    private const uint Seed = 0xE910D5B8;
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    public static Fh6Decrypted Decrypt(ReadOnlySpan<byte> file)
    {
        var result = Fh6Container.Decrypt(file, Fh6KeyGroup.GameDb);
        Scramble(result.Plaintext);
        if (!result.Plaintext.AsSpan().StartsWith(SqliteMagic))
            throw new InvalidDataException("The GameDB decrypted, but the result is not a SQLite database.");
        return result;
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> sqlite, ReadOnlySpan<byte> iv)
    {
        if (!sqlite.StartsWith(SqliteMagic))
            throw new InvalidDataException("The input is not a SQLite database.");
        var scrambled = sqlite.ToArray();
        Scramble(scrambled);
        return Fh6Container.Encrypt(scrambled, Fh6KeyGroup.GameDb, iv);
    }

    internal static void Scramble(Span<byte> data)
    {
        var table = CrcTable.Value;
        Span<byte> word = stackalloc byte[4];
        for (int start = 0; start < data.Length; start += 4)
        {
            uint k = (uint)(start / 4);
            BinaryPrimitives.WriteUInt32LittleEndian(word, unchecked(k + Seed * (k + 1)));
            uint crc = 0xFFFFFFFF;
            foreach (byte b in word)
                crc = (crc >> 8) ^ table[(LowerCase(b) ^ crc) & 0xFF];
            crc = ~crc;

            int count = Math.Min(4, data.Length - start);
            for (int i = 0; i < count; i++)
            {
                data[start + i] ^= (byte)crc;
                crc >>= 8;
            }
        }
    }

    private static byte LowerCase(byte b) => b is >= 0x41 and <= 0x5A ? (byte)(b + 0x20) : b;

    private static readonly Lazy<uint[]> CrcTable = new(() =>
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    });
}

internal static class Fh6Profile
{
    public static byte[] Decrypt(ReadOnlySpan<byte> file) => Decrypt(file, out _);

    public static byte[] Decrypt(ReadOnlySpan<byte> file, out Fh6ContainerInfo info)
    {
        var result = Fh6Container.Decrypt(file, Fh6KeyGroup.Profile);
        info = result.Info;
        var framed = result.Plaintext;
        if (framed.Length < 8)
            throw new InvalidDataException("The profile is too short to hold its compression header.");

        uint compressed = BinaryPrimitives.ReadUInt32LittleEndian(framed);
        uint uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(framed.AsSpan(4));
        if (compressed > framed.Length - 8)
            throw new InvalidDataException("The profile's compressed size runs past the end of the data.");

        using var input = new MemoryStream(framed, 8, (int)compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream((int)Math.Min(uncompressed, 256u * 1024 * 1024));
        zlib.CopyTo(output);
        if (output.Length != uncompressed)
            throw new InvalidDataException(
                $"The profile inflated to {output.Length:N0} bytes, but its header says {uncompressed:N0}.");
        return output.ToArray();
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> iv)
    {
        using var compressed = new MemoryStream();
        compressed.Write(new byte[8]);
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(plaintext);

        var framed = compressed.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)(framed.Length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(4), (uint)plaintext.Length);
        return Fh6Container.Encrypt(framed, Fh6KeyGroup.Profile, iv);
    }
}

internal static class Fh6M22Entry
{
    public static byte[] DecryptToDeflate(ReadOnlySpan<byte> payload) =>
        Fh6Container.Decrypt(payload, Fh6KeyGroup.General).Plaintext;

    public static byte[] Decrypt(ReadOnlySpan<byte> payload) => Inflate(DecryptToDeflate(payload));

    public static byte[] EncryptDeflate(ReadOnlySpan<byte> deflate, ReadOnlySpan<byte> iv) =>
        Fh6Container.Encrypt(deflate, Fh6KeyGroup.General, iv);

    public static byte[] Inflate(byte[] deflate)
    {
        using var input = new MemoryStream(deflate);
        using var stream = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    public static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data);
        return output.ToArray();
    }
}

internal static class Fh6M22Archive
{
    internal sealed record Outcome(byte[] Archive, int Converted, int Failed, IReadOnlyList<string> FailedNames);

    public static Outcome Decrypt(Stream source)
    {
        var entries = M22Archive.ReadCentralDirectory(source);
        var replacements = new Dictionary<string, M22ArchiveRebuild.EntryReplacement>(StringComparer.Ordinal);
        var failed = new List<string>();

        foreach (var entry in entries.Where(e => e.IsEncrypted))
        {
            try
            {
                var deflate = Fh6M22Entry.DecryptToDeflate(M22Archive.ReadEntryBytes(source, entry));
                var content = Fh6M22Entry.Inflate(deflate);
                if (content.Length != entry.UncompressedSize || ZipCrc32.Compute(content) != entry.Crc32)
                    throw new InvalidDataException("size or CRC does not match the directory");
                replacements[entry.Name] = new M22ArchiveRebuild.EntryReplacement(
                    deflate, M22Archive.MethodDeflate, entry.UncompressedSize, entry.Crc32);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                Logger.Warn($"Method 22 entry '{entry.Name}' did not decrypt: {ex.Message}");
                failed.Add(entry.Name);
            }
        }

        return new Outcome(M22ArchiveRebuild.Rebuild(source, replacements), replacements.Count, failed.Count, failed);
    }

    public static Outcome Encrypt(Stream edited, Stream? original)
    {
        Dictionary<string, M22EntryInfo>? originals = null;
        bool originalHasM22 = true;
        if (original is not null)
        {
            originals = M22Archive.ReadCentralDirectory(original).ToDictionary(e => e.Name, StringComparer.Ordinal);
            originalHasM22 = originals.Values.Any(e => e.IsEncrypted);
        }

        var replacements = new Dictionary<string, M22ArchiveRebuild.EntryReplacement>(StringComparer.Ordinal);
        foreach (var entry in M22Archive.ReadCentralDirectory(edited).Where(e => e.Method == M22Archive.MethodDeflate))
        {
            byte[]? iv = null;
            if (originals is not null)
            {
                if (originals.TryGetValue(entry.Name, out var before))
                {
                    if (!before.IsEncrypted) continue;
                    iv = ReadOriginalIv(original!, before);
                }
                else if (!originalHasM22) continue;
            }

            var deflate = M22Archive.ReadEntryBytes(edited, entry);
            var payload = Fh6M22Entry.EncryptDeflate(deflate, iv ?? Fh6Container.RandomIv());
            replacements[entry.Name] = new M22ArchiveRebuild.EntryReplacement(
                payload, M22Archive.MethodM22, entry.UncompressedSize, entry.Crc32);
        }

        return new Outcome(M22ArchiveRebuild.Rebuild(edited, replacements), replacements.Count, 0, []);
    }

    private static byte[]? ReadOriginalIv(Stream original, M22EntryInfo entry)
    {
        var payload = M22Archive.ReadEntryBytes(original, entry);
        return payload.Length >= Fh6Container.HeaderBytes
               && Fh6Container.HeaderMatches(payload, payload.Length, Fh6KeyGroup.General)
            ? payload[..16]
            : null;
    }
}

internal static class ZipCrc32
{
    private static readonly uint[] Table = Build();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }
}
