using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using OctoDesk.PackageManager;

if (args.Length != 3) throw new ArgumentException("参数：应用目录、构建配置、输出目录");
var (source, configuration, output) = (args[0], args[1], args[2]);
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var keyFile = Environment.GetEnvironmentVariable("OCTODESK_APP_SIGNING_KEY");
if (keyFile != null) key.ImportFromPem(File.ReadAllText(keyFile));
else if (configuration != "Debug") throw new InvalidOperationException("正式包需要发布者签名密钥。");
var publicKey = key.ExportSubjectPublicKeyInfo();
var keyId = Convert.ToHexString(SHA256.HashData(publicKey));
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
foreach (var name in new[] { "manifest.json", "icon.png" })
    files.Add(name, File.ReadAllBytes(Path.Combine(source, name)));
using var manifest = JsonDocument.Parse(files["manifest.json"]);
var entry = Path.GetFileNameWithoutExtension(manifest.RootElement.GetProperty("entry").GetProperty("assembly").GetString());
var assemblies = new List<string> { entry + ".dll", entry + ".deps.json" };
foreach (var name in assemblies)
    files.Add("lib/" + name, File.ReadAllBytes(Path.Combine(source, "bin", configuration, "net10.0", name)));
var inventory = JsonSerializer.SerializeToUtf8Bytes(files.Select(pair =>
    new PackageFile(pair.Key, pair.Value.Length, Convert.ToHexString(SHA256.HashData(pair.Value)))), json);
var signature = key.SignData(inventory, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
files.Add("integrity.json", inventory);
files.Add("signature.json", JsonSerializer.SerializeToUtf8Bytes(new PackageSignature("ECDSA-P256-SHA256",
    keyId, Convert.ToBase64String(signature)), json));
Directory.CreateDirectory(output);
File.WriteAllBytes(Path.Combine(output, "publisher.spki"), publicKey);
var version = Version.Parse(manifest.RootElement.GetProperty("version").GetString()!);
var archivePath = Path.Combine(output, $"{entry}-{version}.octoapp");
using (var zip = new ZipArchive(File.Create(archivePath), ZipArchiveMode.Create))
{
foreach (var pair in files)
{
    using var outputStream = zip.CreateEntry(pair.Key).Open();
    outputStream.Write(pair.Value);
}

}
using var archiveStream = File.OpenRead(archivePath);
var catalog = JsonSerializer.SerializeToUtf8Bytes(new
{
    id = manifest.RootElement.GetProperty("id").GetString(),
    version = version.ToString(),
    package = Path.GetFileName(archivePath),
    publisherKeyId = keyId,
    sha256 = Convert.ToHexString(SHA256.HashData(archiveStream))
}, json);
File.WriteAllBytes(Path.Combine(output, "default-apps.json"), catalog);
File.WriteAllBytes(Path.Combine(output, "default-apps.sig"), key.SignData(catalog, HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
