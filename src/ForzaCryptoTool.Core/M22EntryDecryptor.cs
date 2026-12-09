namespace ForzaCryptoTool;

internal sealed class M22EntryDecryptor : IM22EntryDecryptor
{
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public Task<byte[]> DecryptEntryAsync(
        string containerPath, M22EntryInfo entry, byte[] payload, CancellationToken ct)
    {
        string cacheKey = containerPath + AssetVfs.EntrySeparator + entry.Name;
        lock (_lock)
            if (_cache.TryGetValue(cacheKey, out var cached)) return Task.FromResult(cached);

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            byte[] plaintext;
            try
            {
                plaintext = Fh6M22Entry.Decrypt(payload);
            }
            catch (InvalidDataException ex)
            {
                throw new VfsEntryLockedException($"This entry did not decrypt: {ex.Message}");
            }

            if (plaintext.Length != entry.UncompressedSize || ZipCrc32.Compute(plaintext) != entry.Crc32)
                throw new VfsEntryLockedException(
                    "This entry decrypted, but its size or CRC does not match the archive directory.");

            lock (_lock) _cache[cacheKey] = plaintext;
            return plaintext;
        }, ct);
    }
}
