using System.Buffers.Binary;
using System.IO.Compression;
using Xunit;

namespace ForzaCryptoTool.Tests;

public sealed class Fh6CryptoTests
{
    private const string InstallRoot = @"C:\Program Files (x86)\Steam\steamapps\common\ForzaHorizon6";
    private static string MediaRoot => Path.Combine(InstallRoot, "media");
    private static bool InstallPresent => Directory.Exists(MediaRoot);

    private static byte[] Hex(string spaced) => Convert.FromHexString(spaced.Replace(" ", ""));

    private static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Theory]
    [InlineData(0, "bb1d6929 e9593728 7fa37d12 9b756746")]
    [InlineData(16, "070a16b4 6b4d4144 f79bdd9d d04a287c")]
    [InlineData(40, "dfa66747 de9ae630 30ca3261 1497c827")]
    [InlineData(64, "51f0bebf 7e3b9d92 fc497417 79363cfe")]
    public void Cmac_matches_rfc4493(int length, string expected)
    {
        var key = Hex("2b7e1516 28aed2a6 abf71588 09cf4f3c");
        var message = Hex("6bc1bee2 2e409f96 e93d7e11 7393172a ae2d8a57 1e03ac9c 9eb76fac 45af8e51"
                        + "30c81c46 a35ce411 e5fbc119 1a0a52ef f69f2445 df4f9b17 ad2b417b e66c3710");
        using var cmac = new AesCmac(key);
        Assert.Equal(Hex(expected), cmac.Compute(message.AsSpan(0, length)));
    }

    [Theory]
    [InlineData(1, 300_000)]
    [InlineData(2, 5_000)]
    [InlineData(3, 0x200 * 3)]
    [InlineData(3, 1)]
    [InlineData(4, 777)]
    [InlineData(5, 2048)]
    [InlineData(6, 9000)]
    [InlineData(7, 0x20000)]
    public void Container_round_trips_and_identifies_its_own_key(byte groupId, int length)
    {
        var group = (Fh6KeyGroup)groupId;
        var plain = Random(length, length);
        var file = Fh6Container.Encrypt(plain, group, Fh6Container.RandomIv());

        Assert.Equal(group, Fh6Container.Identify(file, file.Length));
        var back = Fh6Container.Decrypt(file, group);
        Assert.Equal(plain, back.Plaintext);
        Assert.True(back.Info.AllPageMacsOk);
    }

    [Fact]
    public void Re_encrypting_under_the_same_iv_reproduces_the_file()
    {
        var iv = Fh6Container.RandomIv();
        var file = Fh6Container.Encrypt(Random(5000, 1), Fh6KeyGroup.General, iv);
        var plain = Fh6Container.Decrypt(file, Fh6KeyGroup.General).Plaintext;
        Assert.Equal(file, Fh6Container.Encrypt(plain, Fh6KeyGroup.General, iv));
    }

    [Fact]
    public void A_wrong_key_or_a_changed_header_is_refused()
    {
        var file = Fh6Container.Encrypt(Random(2000, 2), Fh6KeyGroup.Profile, Fh6Container.RandomIv());
        Assert.Throws<InvalidDataException>(() => Fh6Container.Decrypt(file, Fh6KeyGroup.General));

        file[3] ^= 1;
        Assert.Null(Fh6Container.Identify(file, file.Length));
        Assert.Throws<InvalidDataException>(() => Fh6Container.Decrypt(file, Fh6KeyGroup.Profile));
    }

    [Fact]
    public void A_damaged_page_is_counted_not_hidden()
    {
        var file = Fh6Container.Encrypt(Random(0x200 * 4, 3), Fh6KeyGroup.General, Fh6Container.RandomIv());
        file[Fh6Container.HeaderBytes + 0x210 + 5] ^= 0x40;
        var result = Fh6Container.Decrypt(file, Fh6KeyGroup.General);
        Assert.Equal(3, result.Info.PageMacsOk);
    }

    [Fact]
    public void GameDb_scramble_is_its_own_inverse_and_round_trips()
    {
        var sqlite = new byte[100_003];
        "SQLite format 3\0"u8.CopyTo(sqlite);
        Random(sqlite.Length - 16, 4).CopyTo(sqlite, 16);

        var copy = (byte[])sqlite.Clone();
        Fh6GameDb.Scramble(copy);
        Assert.NotEqual(sqlite, copy);
        Fh6GameDb.Scramble(copy);
        Assert.Equal(sqlite, copy);

        var file = Fh6GameDb.Encrypt(sqlite, Fh6Container.RandomIv());
        Assert.Equal(sqlite, Fh6GameDb.Decrypt(file).Plaintext);
    }

    [Fact]
    public void Profile_round_trips_through_zlib_framing()
    {
        var plain = new byte[50_000];
        new byte[] { 0xB6, 0xF2, 0x8B, 0x4A }.CopyTo(plain, 0);
        for (int i = 4; i < plain.Length; i++) plain[i] = (byte)(i % 37);

        var file = Fh6Profile.Encrypt(plain, Fh6Container.RandomIv());
        Assert.Equal(Fh6KeyGroup.Profile, Fh6Container.Identify(file, file.Length));
        Assert.Equal(plain, Fh6Profile.Decrypt(file));

        var framed = Fh6Container.Decrypt(file, Fh6KeyGroup.Profile).Plaintext;
        Assert.Equal(8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(framed), framed.Length);
    }

    [Fact]
    public void M22_entry_holds_a_raw_deflate_stream()
    {
        var content = "<Cams>"u8.ToArray().Concat(Random(3000, 5)).ToArray();
        var payload = Fh6M22Entry.EncryptDeflate(Fh6M22Entry.Deflate(content), Fh6Container.RandomIv());
        Assert.Equal(content, Fh6M22Entry.Decrypt(payload));
    }

    [SkippableFact]
    public void Retail_config_and_gamedb_decrypt_and_re_encrypt_byte_identical()
    {
        Skip.IfNot(InstallPresent, "Game install not present.");

        var ini = File.ReadAllBytes(Path.Combine(MediaRoot, "Physics", "PhysicsSettings.ini"));
        var config = Fh6Container.Decrypt(ini, Fh6KeyGroup.General);
        Assert.True(config.Info.AllPageMacsOk);
        Assert.StartsWith("UseLinearGearingforPI", System.Text.Encoding.ASCII.GetString(config.Plaintext, 0, 32));
        Assert.Equal(ini, Fh6Container.Encrypt(config.Plaintext, Fh6KeyGroup.General, config.Info.Iv));

        var slt = File.ReadAllBytes(Path.Combine(MediaRoot, "Stripped", "gamedbRC.slt"));
        var db = Fh6GameDb.Decrypt(slt);
        Assert.True(db.Info.AllPageMacsOk);
        Assert.Equal(slt, Fh6GameDb.Encrypt(db.Plaintext, db.Info.Iv));
    }

    [SkippableFact]
    public void Retail_method_22_archive_round_trips_byte_identical()
    {
        Skip.IfNot(InstallPresent, "Game install not present.");
        string path = Path.Combine(MediaRoot, "Camera.zip");
        Skip.IfNot(File.Exists(path), "Camera.zip not present.");

        var original = File.ReadAllBytes(path);
        Fh6M22Archive.Outcome decrypted;
        using (var source = new MemoryStream(original, writable: false))
            decrypted = Fh6M22Archive.Decrypt(source);
        Assert.Equal(0, decrypted.Failed);
        Assert.True(decrypted.Converted > 0);

        using (var zip = new ZipArchive(new MemoryStream(decrypted.Archive), ZipArchiveMode.Read))
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                stream.CopyTo(Stream.Null);
            }

        Fh6M22Archive.Outcome encrypted;
        using (var edited = new MemoryStream(decrypted.Archive, writable: false))
        using (var source = new MemoryStream(original, writable: false))
            encrypted = Fh6M22Archive.Encrypt(edited, source);
        Assert.Equal(original, encrypted.Archive);
    }

    [SkippableFact]
    public async Task Editing_a_retail_method_22_entry_keeps_it_encrypted_and_moves_later_offsets()
    {
        Skip.IfNot(InstallPresent, "Game install not present.");
        string source = Path.Combine(MediaRoot, "Camera.zip");
        Skip.IfNot(File.Exists(source), "Camera.zip not present.");

        string work = Path.Combine(Path.GetTempPath(), "fct-m22-edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            IReadOnlyList<M22EntryInfo> before;
            using (var probe = File.OpenRead(source))
                before = M22Archive.ReadCentralDirectory(probe);
            var target = before.OrderBy(e => e.LocalHeaderOffset).First(e => e.IsEncrypted);

            byte[] content = System.Text.Encoding.UTF8.GetBytes("<edited>" + new string('x', 5000) + "</edited>");
            string output = Path.Combine(work, "Camera.zip");
            var outcome = await new AssetEditService().SaveArchiveEntryAsync(source, target.Name, content, output);
            Assert.True(outcome.Success, outcome.Message);

            using var stream = File.OpenRead(output);
            var after = M22Archive.ReadCentralDirectory(stream);
            Assert.Equal(before.Count, after.Count);

            var edited = after.Single(e => e.Name == target.Name);
            Assert.True(edited.IsEncrypted);
            Assert.Equal(content, Fh6M22Entry.Decrypt(M22Archive.ReadEntryBytes(stream, edited)));

            Assert.All(after.Where(e => e.AlignHint is not null),
                e => Assert.Equal(M22Archive.ResolveDataOffset(stream, e), (long)e.AlignHint!.Value));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    [SkippableFact]
    public void Whole_install_method_22_archives_round_trip_byte_identical()
    {
        Skip.IfNot(InstallPresent, "Game install not present.");
        Skip.IfNot(Environment.GetEnvironmentVariable("FCT_FULL_INSTALL") == "1", "Set FCT_FULL_INSTALL=1 to run.");

        int archives = 0, entries = 0;
        var problems = new List<string>();
        foreach (var path in Directory.EnumerateFiles(MediaRoot, "*.zip", SearchOption.AllDirectories))
        {
            if (new FileInfo(path).Length > int.MaxValue / 2) continue;
            IReadOnlyList<M22EntryInfo> listing;
            try
            {
                using var probe = File.OpenRead(path);
                listing = M22Archive.ReadCentralDirectory(probe);
            }
            catch (InvalidDataException) { continue; }
            if (!listing.Any(e => e.IsEncrypted)) continue;

            var original = File.ReadAllBytes(path);
            Fh6M22Archive.Outcome decrypted;
            using (var source = new MemoryStream(original, writable: false))
                decrypted = Fh6M22Archive.Decrypt(source);
            if (decrypted.Failed > 0) problems.Add($"{path}: {decrypted.Failed} failed ({decrypted.FailedNames[0]})");

            using var edited = new MemoryStream(decrypted.Archive, writable: false);
            using var before = new MemoryStream(original, writable: false);
            if (!Fh6M22Archive.Encrypt(edited, before).Archive.AsSpan().SequenceEqual(original))
                problems.Add($"{path}: re-encrypt differs from the original");

            archives++;
            entries += decrypted.Converted;
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Take(20)));
        Assert.True(archives > 0);
        Console.WriteLine($"{archives:N0} archives, {entries:N0} method-22 entries round-tripped.");
    }
}
