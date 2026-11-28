using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using OctoDesk.PackageManager;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class PackageIntegrityTests
{
    [Theory]
    [InlineData("manifest.json", false, true)]
    [InlineData("manifest.json", true, false)]
    [InlineData("../outside", false, false)]
    [InlineData("resources/CON.txt", false, false)]
    public async Task CommitsOnlyVerifiedPayload(string name, bool tamper, bool valid)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var source = new MemoryStream();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var data = "content"u8.ToArray();
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { [name] = data, ["icon.png"] = data };
        var inventory = JsonSerializer.SerializeToUtf8Bytes(files.Select(f =>
            new PackageFile(f.Key, f.Value.Length, Convert.ToHexString(SHA256.HashData(f.Value)))), json);
        var signature = key.SignData(inventory, HashAlgorithmName.SHA256);
        files["integrity.json"] = inventory;
        files["signature.json"] = JsonSerializer.SerializeToUtf8Bytes(
            new PackageSignature("ECDSA-P256-SHA256", "test", Convert.ToBase64String(signature)), json);
        if (tamper) files[name] = "altered"u8.ToArray();
        using (var archive = new ZipArchive(source, ZipArchiveMode.Create, true))
            foreach (var pair in files)
            {
                using var entry = archive.CreateEntry(pair.Key).Open();
                entry.Write(pair.Value);
            }
        source.Position = 0;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var committed = false;
            var task = PackageIntegrity.ExtractAsync(source, root.FullName, "test", key, (dir, _) =>
            {
                committed = File.ReadAllBytes(Path.Combine(dir, name)).SequenceEqual(data);
                return Task.CompletedTask;
            }, CancellationToken.None);
            if (valid) await task;
            else await Assert.ThrowsAsync<InvalidDataException>(() => task);
            Assert.Equal(valid, committed);
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally { root.Delete(true); }
    }
}
