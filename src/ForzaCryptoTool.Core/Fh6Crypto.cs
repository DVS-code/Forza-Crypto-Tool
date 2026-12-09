using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ForzaCryptoTool;

internal enum Fh6KeyGroup : byte
{
    GameDb = 1,

    Profile = 2,

    General = 3,
    CmsCache = 4,
    AssetModel = 5,

    PgsSaveData = 6,
    Sfs = 7,
}

internal sealed record Fh6Key(Fh6KeyGroup Group, byte[] DataKey, byte[] MacKey);

internal static class Fh6Keys
{
    private const string ResourceName = "ForzaCryptoTool.Fh6Keys.bin";

    private sealed record KeySet(byte[] Salt, byte[] Info, Dictionary<Fh6KeyGroup, Fh6Key> Groups);

    private static readonly Lazy<KeySet> Data = new(Load);

    public static byte[] HkdfSalt => Data.Value.Salt;

    public static byte[] HkdfInfo => Data.Value.Info;

    public static Fh6Key Get(Fh6KeyGroup group) =>
        Data.Value.Groups.TryGetValue(group, out var key)
            ? key
            : throw new InvalidOperationException($"No FH6 key for group {group}.");

    private static KeySet Load()
    {
        using var stream = typeof(Fh6Keys).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("FH6 key resource is missing from this build.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);

        var span = data.AsSpan();
        if (!span[..4].SequenceEqual("FCT6"u8) || BinaryPrimitives.ReadUInt32LittleEndian(span[4..]) != 1)
            throw new InvalidDataException("FH6 key resource has an unknown format.");
        int offset = 8;

        byte[] ReadBlock(ReadOnlySpan<byte> s, ref int o)
        {
            int length = s[o++];
            var block = s.Slice(o, length).ToArray();
            o += length;
            return block;
        }

        var salt = ReadBlock(span, ref offset);
        var info = ReadBlock(span, ref offset);

        var groups = new Dictionary<Fh6KeyGroup, Fh6Key>();
        int count = span[offset++];
        for (int i = 0; i < count; i++)
        {
            var group = (Fh6KeyGroup)span[offset++];
            var dataKey = span.Slice(offset, 32).ToArray();
            offset += 32;
            var macKey = ReadBlock(span, ref offset);
            groups[group] = new Fh6Key(group, dataKey, macKey);
        }
        return new KeySet(salt, info, groups);
    }
}

internal sealed record Fh6ContainerInfo(
    Fh6KeyGroup Group,
    int PageSize,
    int Pages,
    uint Padding,
    byte[] Iv,
    int PageMacsOk)
{
    public bool AllPageMacsOk => PageMacsOk == Pages;
}

internal sealed record Fh6Decrypted(byte[] Plaintext, Fh6ContainerInfo Info);

internal static class Fh6Container
{
    public const int HeaderBytes = 0x24;
    public const int MacBytes = 0x10;
    public const int SmallPage = 0x200;
    public const int LargePage = 0x20000;

    public static int PageSizeFor(Fh6KeyGroup group) =>
        group is Fh6KeyGroup.GameDb or Fh6KeyGroup.Sfs ? LargePage : SmallPage;

    public static bool HasFraming(long length, Fh6KeyGroup group)
    {
        long stride = PageSizeFor(group) + MacBytes;
        return length > HeaderBytes && (length - HeaderBytes) % stride == 0;
    }

    public static bool HeaderMatches(ReadOnlySpan<byte> header, long fileLength, Fh6KeyGroup group)
    {
        if (header.Length < HeaderBytes || !HasFraming(fileLength, group)) return false;
        int pageSize = PageSizeFor(group);
        long pages = (fileLength - HeaderBytes) / (pageSize + MacBytes);
        if (pages * pageSize > uint.MaxValue) return false;

        using var cmac = new AesCmac(Fh6Keys.Get(group).MacKey);
        var expected = HeaderMac(cmac, (uint)(pages * pageSize), header[..16], header.Slice(0x10, 4));
        return CryptographicOperations.FixedTimeEquals(expected, header.Slice(0x14, 16));
    }

    public static Fh6KeyGroup? Identify(ReadOnlySpan<byte> header, long fileLength)
    {
        foreach (var group in Enum.GetValues<Fh6KeyGroup>())
            if (HeaderMatches(header, fileLength, group)) return group;
        return null;
    }

    public static Fh6Decrypted Decrypt(ReadOnlySpan<byte> file, Fh6KeyGroup group)
    {
        if (!HasFraming(file.Length, group))
            throw new InvalidDataException(
                $"Not an FH6 {Describe(group)} container: {file.Length:N0} bytes is not a whole number of pages.");
        if (!HeaderMatches(file, file.Length, group))
            throw new InvalidDataException(
                $"Not an FH6 {Describe(group)} container: the header MAC does not verify under that key.");

        int pageSize = PageSizeFor(group);
        int stride = pageSize + MacBytes;
        int pages = (file.Length - HeaderBytes) / stride;
        uint padding = BinaryPrimitives.ReadUInt32LittleEndian(file[0x10..]);
        long total = (long)pages * pageSize;
        if (padding > total)
            throw new InvalidDataException($"Padding {padding:N0} is larger than the data ({total:N0} bytes).");

        var key = Fh6Keys.Get(group);
        using var aes = Aes.Create();
        aes.Key = key.DataKey;
        using var cmac = new AesCmac(key.MacKey);

        var plain = new byte[total];
        Span<byte> iv = stackalloc byte[16];
        file[..16].CopyTo(iv);
        Span<byte> macIv = stackalloc byte[16];
        Span<byte> mac = stackalloc byte[16];
        int macsOk = 0;

        for (int i = 0; i < pages; i++)
        {
            var page = file.Slice(HeaderBytes + i * stride, pageSize);
            var output = plain.AsSpan(i * pageSize, pageSize);
            aes.DecryptCbc(page, iv, output, PaddingMode.None);

            HkdfNext(iv, macIv);
            PageMac(aes, cmac, output, macIv, mac);
            if (mac.SequenceEqual(file.Slice(HeaderBytes + i * stride + pageSize, MacBytes))) macsOk++;
            HkdfNext(macIv, iv);
        }

        var info = new Fh6ContainerInfo(group, pageSize, pages, padding, file[..16].ToArray(), macsOk);
        return new Fh6Decrypted(plain[..(int)(total - padding)], info);
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, Fh6KeyGroup group, ReadOnlySpan<byte> iv)
    {
        if (iv.Length != 16) throw new ArgumentException("The IV must be 16 bytes.", nameof(iv));

        int pageSize = PageSizeFor(group);
        int pages = Math.Max(1, (int)(((long)plaintext.Length + pageSize - 1) / pageSize));
        long total = (long)pages * pageSize;
        uint padding = (uint)(total - plaintext.Length);
        int stride = pageSize + MacBytes;

        var key = Fh6Keys.Get(group);
        using var aes = Aes.Create();
        aes.Key = key.DataKey;
        using var cmac = new AesCmac(key.MacKey);

        var output = new byte[HeaderBytes + (long)pages * stride];
        iv.CopyTo(output);
        Span<byte> paddingBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(paddingBytes, padding);
        paddingBytes.CopyTo(output.AsSpan(0x10));
        HeaderMac(cmac, (uint)total, iv, paddingBytes).CopyTo(output.AsSpan(0x14));

        var page = new byte[pageSize];
        Span<byte> dataIv = stackalloc byte[16];
        iv.CopyTo(dataIv);
        Span<byte> macIv = stackalloc byte[16];

        for (int i = 0; i < pages; i++)
        {
            int start = i * pageSize;
            int count = Math.Min(pageSize, plaintext.Length - start);
            Array.Clear(page);
            if (count > 0) plaintext.Slice(start, count).CopyTo(page);

            int at = HeaderBytes + i * stride;
            aes.EncryptCbc(page, dataIv, output.AsSpan(at, pageSize), PaddingMode.None);

            HkdfNext(dataIv, macIv);
            PageMac(aes, cmac, page, macIv, output.AsSpan(at + pageSize, MacBytes));
            HkdfNext(macIv, dataIv);
        }
        return output;
    }

    public static byte[] RandomIv() => RandomNumberGenerator.GetBytes(16);

    public static byte[]? ReadIv(string path, Fh6KeyGroup group)
    {
        try
        {
            var header = new byte[HeaderBytes];
            long length;
            using (var stream = File.OpenRead(path))
            {
                length = stream.Length;
                if (stream.Read(header) != HeaderBytes) return null;
            }
            return HeaderMatches(header, length, group) ? header[..16] : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string Describe(Fh6KeyGroup group) => group switch
    {
        Fh6KeyGroup.GameDb => "GameDB",
        Fh6KeyGroup.Profile => "profile",
        Fh6KeyGroup.General => "general (asset / config)",
        Fh6KeyGroup.CmsCache => "CMS cache",
        Fh6KeyGroup.AssetModel => "asset model",
        Fh6KeyGroup.PgsSaveData => "PGS save-data",
        Fh6KeyGroup.Sfs => "SFS",
        _ => group.ToString(),
    };

    private static byte[] HeaderMac(AesCmac cmac, uint dataBytes, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> padding)
    {
        Span<byte> message = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(message, dataBytes);
        iv[..16].CopyTo(message[4..]);
        padding[..4].CopyTo(message[20..]);
        return cmac.Compute(message);
    }

    private static void PageMac(Aes aes, AesCmac cmac, ReadOnlySpan<byte> page, ReadOnlySpan<byte> macIv, Span<byte> destination)
    {
        var tag = cmac.Compute(page);
        Span<byte> block = stackalloc byte[16];
        for (int i = 0; i < 16; i++) block[i] = (byte)(tag[i] ^ macIv[i]);
        aes.EncryptEcb(block, destination, PaddingMode.None);
    }

    private static void HkdfNext(ReadOnlySpan<byte> current, Span<byte> next) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, current, next[..16], Fh6Keys.HkdfSalt, Fh6Keys.HkdfInfo);
}

internal sealed class AesCmac : IDisposable
{
    private static readonly byte[] ZeroIv = new byte[16];
    private readonly Aes _aes;
    private readonly byte[] _k1;
    private readonly byte[] _k2;

    public AesCmac(byte[] key)
    {
        _aes = Aes.Create();
        _aes.Key = key;
        var l = _aes.EncryptEcb(new byte[16], PaddingMode.None);
        _k1 = Double(l);
        _k2 = Double(_k1);
    }

    public byte[] Compute(ReadOnlySpan<byte> message)
    {
        int blocks = Math.Max(1, (message.Length + 15) / 16);
        bool complete = message.Length > 0 && message.Length % 16 == 0;

        Span<byte> x = stackalloc byte[16];
        int prefix = (blocks - 1) * 16;
        if (prefix > 0)
        {
            var cbc = _aes.EncryptCbc(message[..prefix], ZeroIv, PaddingMode.None);
            cbc.AsSpan(prefix - 16, 16).CopyTo(x);
        }

        Span<byte> last = stackalloc byte[16];
        var tail = message[prefix..];
        if (complete)
        {
            for (int i = 0; i < 16; i++) last[i] = (byte)(tail[i] ^ _k1[i]);
        }
        else
        {
            last.Clear();
            tail.CopyTo(last);
            last[tail.Length] = 0x80;
            for (int i = 0; i < 16; i++) last[i] ^= _k2[i];
        }
        for (int i = 0; i < 16; i++) x[i] ^= last[i];

        var tag = new byte[16];
        _aes.EncryptEcb(x, tag, PaddingMode.None);
        return tag;
    }

    private static byte[] Double(byte[] block)
    {
        var result = new byte[16];
        int carry = 0;
        for (int i = 15; i >= 0; i--)
        {
            result[i] = (byte)((block[i] << 1) | carry);
            carry = block[i] >> 7;
        }
        if ((block[0] & 0x80) != 0) result[15] ^= 0x87;
        return result;
    }

    public void Dispose() => _aes.Dispose();
}
