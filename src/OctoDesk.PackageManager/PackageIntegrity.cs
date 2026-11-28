using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace OctoDesk.PackageManager;

public static class PackageIntegrity
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const long MaxExpanded = 1L << 30;

    /// <summary>Extract into a newly owned staging directory only after authenticating the inventory.</summary>
    public static async Task ExtractAsync(Stream package, string stagingParent, string keyId,
        ECDsa trustedKey, Func<string, CancellationToken, Task> commit, CancellationToken token)
    {
        if (!package.CanSeek || package.Length > 256L << 20)
            throw new InvalidDataException("应用包超过限制或无法定位。");
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, true);
        if (archive.Entries.Count is < 4 or > 10000)
            throw new InvalidDataException("应用包文件数无效。");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            ValidatePath(entry.FullName);
            var type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (type is not (0 or 0x8000) || (entry.ExternalAttributes & 0x410) != 0 ||
                !entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("应用包包含特殊文件或重复路径。");
        }
        var inventory = await ReadMetadataAsync(entries["integrity.json"], 4 << 20, token);
        var signature = JsonSerializer.Deserialize<PackageSignature>(
            await ReadMetadataAsync(entries["signature.json"], 4096, token), Json);
        if (signature?.Algorithm != "ECDSA-P256-SHA256" || signature.KeyId != keyId ||
            trustedKey.KeySize != 256 || !trustedKey.VerifyData(inventory, Convert.FromBase64String(signature.Signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("应用包签名验证失败。");
        var files = JsonSerializer.Deserialize<PackageFile[]>(inventory, Json)
            ?? throw new InvalidDataException("缺少完整性清单。");
        if (files.Length != entries.Count - 2)
            throw new InvalidDataException("应用包文件清单不匹配。");
        Directory.CreateDirectory(stagingParent);
        var directory = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            long total = 0;
            string? previous = null;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (!entries.TryGetValue(file.Path, out var entry) || entry.FullName != file.Path ||
                    file.Path is "integrity.json" or "signature.json" ||
                    StringComparer.Ordinal.Compare(previous, file.Path) >= 0 ||
                    file.Length < 0 || file.Length > MaxExpanded - total || entry.Length != file.Length)
                    throw new InvalidDataException("应用包文件清单无效。");
                previous = file.Path;
                total += file.Length;
                var destination = Path.Combine(directory, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var input = entry.Open();
                await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[65536];
                long written = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    written += count;
                    if (written > file.Length) throw new InvalidDataException("文件展开大小超过声明。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                if (written != file.Length || !Convert.ToHexString(hash.GetHashAndReset())
                    .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("应用包文件校验失败。");
            }
            await commit(directory, token);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static async Task<byte[]> ReadMetadataAsync(ZipArchiveEntry entry, int limit, CancellationToken token)
    {
        if (entry.Length > limit) throw new InvalidDataException("应用包元数据过大。");
        var bytes = new byte[(int)entry.Length];
        await using var input = entry.Open();
        await input.ReadExactlyAsync(bytes, token);
        if (input.ReadByte() >= 0) throw new InvalidDataException("元数据大小无效。");
        return bytes;
    }

    private static void ValidatePath(string path)
    {
        var segments = path.Split('/');
        if (segments.Length > 16 || segments.Any(segment => segment.Length is 0 or > 255 ||
            segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) ||
            System.Text.RegularExpressions.Regex.IsMatch(segment.Split('.')[0],
                "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            throw new InvalidDataException("不支持的应用包路径。");
    }
}
