namespace ForzaCryptoTool;

internal sealed class CryptoService
{
    public event Action<string>? Progress;

    private void Report(string message)
    {
        Logger.Info(message);
        Progress?.Invoke(message);
    }

    public sealed record CryptoResult(bool Success, string? OutputPath, string Message)
    {
        public static CryptoResult Ok(string path, string message) => new(true, path, message);
        public static CryptoResult Fail(string message) => new(false, null, message);
    }

    public static bool CanDecrypt(DetectedKind kind) => kind switch
    {
        DetectedKind.GameDbEncrypted or DetectedKind.ProfileData
            or DetectedKind.Method22Zip or DetectedKind.ConfigFileEncrypted
            or DetectedKind.LegacyEncrypted or DetectedKind.LegacyZip => true,
        _ => false,
    };

    public static bool CanEncrypt(DetectedKind kind) => kind switch
    {
        DetectedKind.GameDbDecrypted or DetectedKind.ProfileDecrypted
            or DetectedKind.ConfigFileDecrypted or DetectedKind.Method22ZipDecrypted => true,
        _ => false,
    };

    public static string DefaultOutputName(DetectedKind kind, string inputName) => kind switch
    {
        DetectedKind.GameDbEncrypted => Path.GetFileNameWithoutExtension(inputName) + "_decrypted.sqlite",
        DetectedKind.GameDbDecrypted => "gamedbRC.slt",
        DetectedKind.ProfileData => inputName + "_decrypted.bin",
        DetectedKind.ProfileDecrypted => "C_ProfileData",
        DetectedKind.Method22Zip => Path.GetFileNameWithoutExtension(inputName) + "_decrypted.zip",
        DetectedKind.Method22ZipDecrypted => Path.GetFileNameWithoutExtension(inputName) + "_reencrypted.zip",
        DetectedKind.ConfigFileEncrypted => Path.GetFileNameWithoutExtension(inputName) + "_decrypted" + Path.GetExtension(inputName),
        DetectedKind.ConfigFileDecrypted => Path.GetFileNameWithoutExtension(inputName).Replace("_decrypted", "").Replace("_edited", "") + Path.GetExtension(inputName),
        DetectedKind.LegacyEncrypted or DetectedKind.LegacyZip => Path.GetFileNameWithoutExtension(inputName) + "_decrypted" + Path.GetExtension(inputName),
        _ => inputName + ".out",
    };

    public static string LegacyEncryptOutputName(string inputName, string? originalPath)
    {
        string name = originalPath is not null
            ? Path.GetFileName(originalPath)
            : Path.GetFileNameWithoutExtension(inputName).Replace("_decrypted", "").Replace("-decrypted", "").Replace("_edited", "")
              + Path.GetExtension(inputName);

        if (name.Length == 0 || string.Equals(name, inputName, StringComparison.OrdinalIgnoreCase))
            name = Path.GetFileNameWithoutExtension(inputName) + "_encrypted" + Path.GetExtension(inputName);
        return name;
    }

    public async Task<CryptoResult> DecryptAsync(string inputPath, string outputPath, CancellationToken ct = default)
    {
        if (!File.Exists(inputPath))
            return CryptoResult.Fail($"File not found: {inputPath}");

        var detection = FileDetection.Detect(inputPath);
        if (!CanDecrypt(detection.Kind))
            return CryptoResult.Fail($"{detection.KindLabel} cannot be decrypted (nothing to do, or unsupported).");

        Report($"Detected {detection.KindLabel} ({detection.SizeLabel}).");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        if (detection.Legacy is not null)
            return await Task.Run(() => DecryptLegacy(detection, inputPath, outputPath), ct);

        return await Task.Run(() => detection.Kind switch
        {
            DetectedKind.GameDbEncrypted => DecryptGameDb(inputPath, outputPath),
            DetectedKind.ProfileData => DecryptProfile(inputPath, outputPath),
            DetectedKind.Method22Zip => DecryptMethod22(inputPath, outputPath),
            DetectedKind.ConfigFileEncrypted => DecryptConfig(inputPath, outputPath),
            _ => CryptoResult.Fail("Unsupported file type."),
        }, ct);
    }

    private CryptoResult DecryptGameDb(string inputPath, string outputPath)
    {
        Report("Decrypting GameDB...");
        var result = Fh6GameDb.Decrypt(File.ReadAllBytes(inputPath));
        FileSafety.ReplaceWithBackup(outputPath, result.Plaintext);
        return CryptoResult.Ok(outputPath,
            $"GameDB decrypted to {Path.GetFileName(outputPath)} ({result.Plaintext.Length:N0} bytes{MacNote(result.Info)}).");
    }

    private CryptoResult DecryptProfile(string inputPath, string outputPath)
    {
        Report("Decrypting profile...");
        var plaintext = Fh6Profile.Decrypt(File.ReadAllBytes(inputPath), out var info);
        if (!Fh6ProfilePlaintext.IsFh6Plaintext(plaintext))
            return CryptoResult.Fail("The profile decrypted, but the result is not an FH6 profile plaintext.");

        _ = Fh6ProfileEditorDocument.Parse(plaintext);

        FileSafety.ReplaceWithBackup(outputPath, plaintext);
        return CryptoResult.Ok(outputPath,
            $"Profile decrypted and validated ({plaintext.Length:N0} bytes{MacNote(info)}).");
    }

    private CryptoResult DecryptMethod22(string inputPath, string outputPath)
    {
        Report("Decrypting Method 22 archive...");
        Fh6M22Archive.Outcome outcome;
        using (var source = File.OpenRead(inputPath))
            outcome = Fh6M22Archive.Decrypt(source);

        FileSafety.ReplaceWithBackup(outputPath, outcome.Archive);
        string failed = outcome.Failed == 0
            ? ""
            : $" {outcome.Failed:N0} entr{(outcome.Failed == 1 ? "y" : "ies")} did not decrypt and stayed encrypted "
              + $"(first: {outcome.FailedNames[0]}).";
        return CryptoResult.Ok(outputPath,
            $"Method 22 archive decrypted to {Path.GetFileName(outputPath)}: {outcome.Converted:N0} entries.{failed}");
    }

    private CryptoResult DecryptConfig(string inputPath, string outputPath)
    {
        Report("Decrypting config file...");
        var result = Fh6Container.Decrypt(File.ReadAllBytes(inputPath), Fh6KeyGroup.General);
        FileSafety.ReplaceWithBackup(outputPath, result.Plaintext);
        return CryptoResult.Ok(outputPath,
            $"Config decrypted to {Path.GetFileName(outputPath)} ({result.Plaintext.Length:N0} bytes{MacNote(result.Info)}).");
    }

    private static string MacNote(Fh6ContainerInfo info) => info.AllPageMacsOk
        ? ", all MACs verified"
        : $"; {info.Pages - info.PageMacsOk:N0} of {info.Pages:N0} page MACs did not verify — the file may be damaged";

    internal sealed record LegacyTarget(LegacyGame Game, LegacyKeyType? KeyType = null);

    internal sealed record LegacyPlan(LegacyContext Context, string? OriginalPath, DetectionResult? Original);

    public static LegacyPlan? PlanLegacyEncrypt(string inputPath, string? originalPath, LegacyTarget? target, out string? error)
    {
        error = null;
        DetectionResult? original = null;
        if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
        {
            var detected = FileDetection.Detect(originalPath);
            if (detected.Legacy is not null) original = detected;
        }
        if (original is null) originalPath = null;

        if (target is null && original is null) return null;

        var originalContext = original?.Legacy!.Context;
        var game = target?.Game ?? originalContext!.Game;

        var keyType = target?.KeyType
            ?? (originalContext is not null && originalContext.Game == game
                ? originalContext.KeyType
                : InferLegacyKeyType(inputPath, game));

        var context = LegacyKeyStore.Find(game, keyType);
        if (context is null)
        {
            error = $"{LegacyKeyStore.FullName(game)} has no {keyType} key. Available: "
                  + string.Join(", ", LegacyKeyStore.KeyTypes(game)) + ".";
            return null;
        }
        return new LegacyPlan(context, originalPath, original);
    }

    public static LegacyKeyType InferLegacyKeyType(string inputPath, LegacyGame game)
    {
        Span<byte> head = stackalloc byte[16];
        int read;
        using (var stream = File.OpenRead(inputPath))
            read = stream.Read(head);

        var guess = read >= 16 && head.SequenceEqual("SQLite format 3\0"u8) ? LegacyKeyType.GameDB
            : read >= 4 && head[0] == 0xB6 && head[1] == 0xF2 && head[2] == 0x8B && head[3] == 0x4A ? LegacyKeyType.Profile
            : LegacyKeyStore.DefaultKeyType(game);
        return LegacyKeyStore.Find(game, guess) is not null ? guess : LegacyKeyStore.DefaultKeyType(game);
    }

    private CryptoResult DecryptLegacy(DetectionResult detection, string inputPath, string outputPath)
    {
        var info = detection.Legacy!;
        Report($"{LegacyKeyStore.FullName(info.Context.Game)}, {info.Context.KeyType} key — decrypting on this machine.");
        var input = File.ReadAllBytes(inputPath);

        if (detection.Kind == DetectedKind.LegacyZip)
        {
            var archive = LegacyZip.Decrypt(input);
            FileSafety.ReplaceWithBackup(outputPath, archive.Archive);
            var notes = new List<string>();
            if (archive.Unrecognised > 0) notes.Add($"{archive.Unrecognised:N0} left encrypted (no key fits)");
            if (archive.BadBlockMacs > 0) notes.Add($"{archive.BadBlockMacs:N0} block MAC(s) did not verify — the archive may be damaged");
            return CryptoResult.Ok(outputPath,
                $"Archive decrypted to {Path.GetFileName(outputPath)}: {archive.Converted:N0} entries"
                + (notes.Count > 0 ? $" ({string.Join("; ", notes)})." : ", all MACs verified."));
        }

        Report($"IV {info.IvHex}, {info.DataBytes / info.Context.BlockSize:N0} block(s) of 0x{info.Context.BlockSize:X}.");
        var result = LegacyCrypto.Decrypt(input, info);
        FileSafety.ReplaceWithBackup(outputPath, result.Plaintext);
        return CryptoResult.Ok(outputPath,
            $"{info.Context.Label} decrypted to {Path.GetFileName(outputPath)} ({result.Plaintext.Length:N0} bytes"
            + (result.BadBlockMacs > 0
                ? $"; {result.BadBlockMacs:N0} block MAC(s) did not verify — the file may be damaged)."
                : ", all MACs verified)."));
    }

    private CryptoResult EncryptLegacy(LegacyPlan plan, string inputPath, string outputPath)
    {
        var context = plan.Context;
        Report($"{LegacyKeyStore.FullName(context.Game)}, {context.KeyType} key — encrypting on this machine.");
        var input = File.ReadAllBytes(inputPath);

        bool isZip = input.Length >= 4 && input[0] == 'P' && input[1] == 'K' && input[2] == 3 && input[3] == 4;
        if (isZip)
        {
            Dictionary<string, byte[]>? ivs = null;
            if (plan.Original?.Kind == DetectedKind.LegacyZip)
                ivs = LegacyZip.ReadEntryIvs(File.ReadAllBytes(plan.OriginalPath!));

            var archive = LegacyZip.Encrypt(input, context, name => ivs is not null && ivs.TryGetValue(name, out var iv) ? iv : null);
            if (archive.Converted == 0)
                return CryptoResult.Fail("This archive has no deflate-compressed entries to encrypt.");

            var check = LegacyZip.Decrypt(archive.Archive);
            if (check.Converted != archive.Converted || check.BadBlockMacs != 0 || check.Unrecognised != 0)
                return CryptoResult.Fail("Self-check failed: the encrypted archive did not decrypt back cleanly. Nothing was written.");

            FileSafety.ReplaceWithBackup(outputPath, archive.Archive);
            return CryptoResult.Ok(outputPath,
                $"Archive encrypted to {Path.GetFileName(outputPath)}: {archive.Converted:N0} entries, verified by decrypting them back.");
        }

        var iv = plan.Original?.Kind == DetectedKind.LegacyEncrypted ? plan.Original.Legacy!.Iv : LegacyCrypto.RandomIv();
        var encrypted = LegacyCrypto.Encrypt(input, context, iv);

        var roundTrip = LegacyCrypto.TryDecrypt(encrypted);
        if (roundTrip is null || roundTrip.Info.Context != context || roundTrip.BadBlockMacs != 0
            || roundTrip.Plaintext.Length < input.Length
            || !roundTrip.Plaintext.AsSpan(0, input.Length).SequenceEqual(input))
            return CryptoResult.Fail("Self-check failed: the encrypted file did not decrypt back to the input. Nothing was written.");

        FileSafety.ReplaceWithBackup(outputPath, encrypted);
        return CryptoResult.Ok(outputPath,
            $"{context.Label} encrypted to {Path.GetFileName(outputPath)} ({encrypted.Length:N0} bytes, verified by decrypting it back).");
    }

    public async Task<CryptoResult> EncryptAsync(
        string inputPath, string outputPath, string? originalPath = null, CancellationToken ct = default,
        LegacyTarget? legacy = null)
    {
        if (!File.Exists(inputPath))
            return CryptoResult.Fail($"File not found: {inputPath}");

        var plan = PlanLegacyEncrypt(inputPath, originalPath, legacy, out var planError);
        if (planError is not null) return CryptoResult.Fail(planError);
        if (plan is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            return await Task.Run(() => EncryptLegacy(plan, inputPath, outputPath), ct);
        }

        var detection = FileDetection.Detect(inputPath);
        if (!CanEncrypt(detection.Kind))
            return CryptoResult.Fail($"{detection.KindLabel} cannot be re-encrypted.");

        if (originalPath is not null && !File.Exists(originalPath))
            return CryptoResult.Fail($"Original file not found: {originalPath}");

        Report($"Detected {detection.KindLabel} ({detection.SizeLabel}).");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        return await Task.Run(() => detection.Kind switch
        {
            DetectedKind.GameDbDecrypted => EncryptGameDb(inputPath, outputPath, originalPath),
            DetectedKind.ProfileDecrypted => EncryptProfile(inputPath, outputPath, originalPath),
            DetectedKind.ConfigFileDecrypted => EncryptConfig(inputPath, outputPath, originalPath),
            DetectedKind.Method22ZipDecrypted => EncryptMethod22(inputPath, outputPath, originalPath),
            _ => CryptoResult.Fail("Unsupported file type."),
        }, ct);
    }

    private byte[] ChooseIv(string? originalPath, Fh6KeyGroup group)
    {
        if (originalPath is not null)
        {
            var iv = Fh6Container.ReadIv(originalPath, group);
            if (iv is not null)
            {
                Report("Reusing the original file's IV.");
                return iv;
            }
            Report($"The original is not an FH6 {Fh6Container.Describe(group)} file; using a fresh IV.");
        }
        return Fh6Container.RandomIv();
    }

    private CryptoResult EncryptGameDb(string inputPath, string outputPath, string? originalPath)
    {
        Report("Encrypting GameDB...");
        var sqlite = File.ReadAllBytes(inputPath);
        var encrypted = Fh6GameDb.Encrypt(sqlite, ChooseIv(originalPath, Fh6KeyGroup.GameDb));

        if (!Fh6GameDb.Decrypt(encrypted).Plaintext.AsSpan().SequenceEqual(sqlite))
            return SelfCheckFailed();

        FileSafety.ReplaceWithBackup(outputPath, encrypted);
        return CryptoResult.Ok(outputPath,
            $"GameDB encrypted to {Path.GetFileName(outputPath)} ({encrypted.Length:N0} bytes, verified by decrypting it back).");
    }

    private CryptoResult EncryptProfile(string inputPath, string outputPath, string? originalPath)
    {
        Report("Encrypting profile...");
        var plaintext = File.ReadAllBytes(inputPath);
        if (!Fh6ProfilePlaintext.IsFh6Plaintext(plaintext))
            return CryptoResult.Fail("The input is not an FH6 profile plaintext.");

        var encrypted = Fh6Profile.Encrypt(plaintext, ChooseIv(originalPath, Fh6KeyGroup.Profile));
        if (!Fh6Profile.Decrypt(encrypted).AsSpan().SequenceEqual(plaintext))
            return SelfCheckFailed();

        FileSafety.ReplaceWithBackup(outputPath, encrypted);
        return CryptoResult.Ok(outputPath,
            $"Profile encrypted to {Path.GetFileName(outputPath)} ({encrypted.Length:N0} bytes, verified by decrypting it back).");
    }

    private CryptoResult EncryptConfig(string inputPath, string outputPath, string? originalPath)
    {
        Report("Encrypting config file...");
        var plaintext = File.ReadAllBytes(inputPath);
        var encrypted = Fh6Container.Encrypt(plaintext, Fh6KeyGroup.General, ChooseIv(originalPath, Fh6KeyGroup.General));

        if (!Fh6Container.Decrypt(encrypted, Fh6KeyGroup.General).Plaintext.AsSpan().SequenceEqual(plaintext))
            return SelfCheckFailed();

        FileSafety.ReplaceWithBackup(outputPath, encrypted);
        return CryptoResult.Ok(outputPath,
            $"Config encrypted to {Path.GetFileName(outputPath)} ({encrypted.Length:N0} bytes, verified by decrypting it back).");
    }

    private CryptoResult EncryptMethod22(string inputPath, string outputPath, string? originalPath)
    {
        Report(originalPath is null
            ? "Encrypting every deflate entry (no original archive given, so fresh IVs)..."
            : "Encrypting entries to match the original archive...");

        Fh6M22Archive.Outcome outcome;
        using (var edited = File.OpenRead(inputPath))
        using (var original = originalPath is null ? null : File.OpenRead(originalPath))
            outcome = Fh6M22Archive.Encrypt(edited, original);

        if (outcome.Converted == 0)
            return CryptoResult.Fail("This archive has no deflate entries to encrypt.");

        Fh6M22Archive.Outcome check;
        using (var written = new MemoryStream(outcome.Archive, writable: false))
            check = Fh6M22Archive.Decrypt(written);
        if (check.Failed != 0 || check.Converted != outcome.Converted)
            return SelfCheckFailed();

        FileSafety.ReplaceWithBackup(outputPath, outcome.Archive);
        return CryptoResult.Ok(outputPath,
            $"Method 22 archive encrypted to {Path.GetFileName(outputPath)}: {outcome.Converted:N0} entries, verified by decrypting them back.");
    }

    private static CryptoResult SelfCheckFailed() =>
        CryptoResult.Fail("Self-check failed: the encrypted output did not decrypt back to the input. Nothing was written.");
}
