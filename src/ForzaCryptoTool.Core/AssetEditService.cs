using System.IO.Compression;
using System.Text;

namespace ForzaCryptoTool;

internal sealed class AssetEditService
{
    public event Action<string>? Progress;

    private void Report(string message)
    {
        Logger.Info(message);
        Progress?.Invoke(message);
    }

    internal sealed record SaveOutcome(bool Success, string? OutputPath, string Message)
    {
        public static SaveOutcome Ok(string path, string message) => new(true, path, message);
        public static SaveOutcome Fail(string message) => new(false, null, message);
    }

    public static bool CanSave(VfsNode node) => node.Kind switch
    {
        VfsNodeKind.File => true,
        VfsNodeKind.ArchiveEntry => node.CanOpen,
        _ => false,
    };

    public static string SuggestOutputName(VfsNode node)
    {
        var (container, entry) = AssetVfs.SplitPath(node.VfsPath);
        return entry is null
            ? Path.GetFileName(container)
            : Path.GetFileName(container);
    }

    public SaveOutcome SaveLooseFile(string path, byte[] content)
    {
        try
        {
            FileSafety.ReplaceWithBackup(path, content);
            byte[] written = File.ReadAllBytes(path);
            if (!written.AsSpan().SequenceEqual(content))
                return SaveOutcome.Fail("The file on disk does not match what was written.");

            return SaveOutcome.Ok(path, $"Saved {content.Length:N0} bytes to {Path.GetFileName(path)}.");
        }
        catch (Exception ex)
        {
            Logger.Exception($"Saving '{path}' failed", ex);
            return SaveOutcome.Fail(ex.Message);
        }
    }

    public Task<SaveOutcome> SaveArchiveEntryAsync(
        string containerPath,
        string entryName,
        byte[] newContent,
        string destinationPath,
        CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            IReadOnlyList<M22EntryInfo> entries;
            byte[] originalPayload;
            using (var probe = File.OpenRead(containerPath))
            {
                entries = M22Archive.ReadCentralDirectory(probe);
                var found = entries.FirstOrDefault(e => e.Name == entryName)
                    ?? throw new FileNotFoundException($"'{entryName}' is not in this archive.");
                originalPayload = found.IsEncrypted ? M22Archive.ReadEntryBytes(probe, found) : [];
            }
            var entry = entries.First(e => e.Name == entryName);
            ct.ThrowIfCancellationRequested();

            Report(entry.IsEncrypted ? "Encrypting the edited entry and rebuilding the archive…" : "Rebuilding archive…");

            byte[] deflated = Fh6M22Entry.Deflate(newContent);
            var replacement = entry.IsEncrypted
                ? new M22ArchiveRebuild.EntryReplacement(
                    Fh6M22Entry.EncryptDeflate(deflated, originalPayload[..16]),
                    M22Archive.MethodM22, (uint)newContent.Length, ZipCrc32.Compute(newContent))
                : new M22ArchiveRebuild.EntryReplacement(
                    deflated, M22Archive.MethodDeflate, (uint)newContent.Length, ZipCrc32.Compute(newContent));

            byte[] rebuilt;
            using (var source = File.OpenRead(containerPath))
                rebuilt = M22ArchiveRebuild.Rebuild(source,
                    new Dictionary<string, M22ArchiveRebuild.EntryReplacement> { [entry.Name] = replacement });

            if (!VerifyEntry(rebuilt, entryName, newContent, entries.Count, out string problem))
                return SaveOutcome.Fail($"The rebuilt archive did not verify: {problem}");

            FileSafety.ReplaceWithBackup(destinationPath, rebuilt);
            return SaveOutcome.Ok(destinationPath,
                $"Saved {Path.GetFileName(destinationPath)} ({rebuilt.Length:N0} bytes, verified by reading the entry back).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Exception($"Saving '{entryName}' into '{containerPath}' failed", ex);
            return SaveOutcome.Fail(ex.Message);
        }
    }, ct);

    private static bool VerifyEntry(byte[] archiveBytes, string entryName, byte[] expected, int expectedEntries, out string problem)
    {
        try
        {
            using var stream = new MemoryStream(archiveBytes, writable: false);
            var entries = M22Archive.ReadCentralDirectory(stream);
            if (entries.Count != expectedEntries)
            {
                problem = $"expected {expectedEntries} entries, found {entries.Count}.";
                return false;
            }
            var entry = entries.FirstOrDefault(e => e.Name == entryName);
            if (entry is null) { problem = $"'{entryName}' is missing from the rebuilt archive."; return false; }

            var raw = M22Archive.ReadEntryBytes(stream, entry);
            byte[] content = entry.IsEncrypted ? Fh6M22Entry.Decrypt(raw) : Fh6M22Entry.Inflate(raw);
            if (!content.AsSpan().SequenceEqual(expected) || ZipCrc32.Compute(content) != entry.Crc32)
            {
                problem = "the entry's contents do not match what was saved.";
                return false;
            }
            problem = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            problem = ex.Message;
            return false;
        }
    }

    public static byte[] EncodeTextLike(byte[] original, string editedText)
    {
        bool hadBom = original.Length >= 3
                      && original[0] == 0xEF && original[1] == 0xBB && original[2] == 0xBF;

        bool crlf = FirstLineEndingIsCrLf(original);
        string normalized = editedText.Replace("\r\n", "\n");
        if (crlf) normalized = normalized.Replace("\n", "\r\n");

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        byte[] body = encoding.GetBytes(normalized);
        if (!hadBom) return body;

        var withBom = new byte[body.Length + 3];
        withBom[0] = 0xEF; withBom[1] = 0xBB; withBom[2] = 0xBF;
        body.CopyTo(withBom, 3);
        return withBom;
    }

    private static bool FirstLineEndingIsCrLf(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == (byte)'\n') return i > 0 && data[i - 1] == (byte)'\r';
        }
        return true;
    }
}
