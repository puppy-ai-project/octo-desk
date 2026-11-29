using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using OctoDesk.Applications.Abstractions;
using OctoDesk.PackageManager;

namespace OctoDesk.Applications.Runtime;

/// <summary>Installs the host's signed offline distribution and resolves its verified managed entry point.</summary>
public sealed class BundledApplication(Assembly distribution, string appsDirectory, string resourcePrefix = "default") : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private AssemblyLoadContext? _context;
    private IOctoApplication? _application;
    private Registration? _registered;
    private int _instances;


    public BundledApplication CreateSibling(string prefix) => new(distribution, appsDirectory, prefix);
    public bool AllowsWriting => _registered?.Permissions.Contains("filesystem.write") == true;
    public bool Installed => _registered != null;
    public string? Name => _registered?.Name;

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_registered == null)
                _registered = await Task.Run(() => InstallDefaultAsync(false)).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<Registration?> InstallDefaultAsync(bool restore, string? updateFile = null)
    {
        using var writer = AcquireWriter();
        using var registry = new ApplicationRegistry(appsDirectory);
        using var key = ECDsa.Create();
        var publicKey = ReadResource(resourcePrefix + ".publisher");
        key.ImportSubjectPublicKeyInfo(publicKey, out _);
        var catalogBytes = ReadResource(resourcePrefix + ".catalog");
        if (!key.VerifyData(catalogBytes, ReadResource(resourcePrefix + ".catalog.signature"), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("默认应用清单签名无效。");
        using var catalog = JsonDocument.Parse(catalogBytes);

        var expected = catalog.RootElement;
        var packageId = expected.GetProperty("id").GetString()!;
        var state = registry.Read(packageId);
        if (state is { Removed: true } removed && !restore)
        {
            WriteSnapshots();
            return null;
        }
        var keyId = Convert.ToHexString(SHA256.HashData(publicKey));
        if (state is { Removed: false } active)
        {
            using var stored = JsonDocument.Parse(active.Lock);
            var previous = stored.RootElement;
            if (previous.TryGetProperty("localUpdate", out var flag) && flag.GetBoolean() &&
                Version.Parse(previous.GetProperty("version").GetString()!) >= Version.Parse(expected.GetProperty("version").GetString()!))
                expected = previous.Clone();
        }
        var minimumVersion = Version.Parse(expected.GetProperty("version").GetString()!);
        var installedUpdate = expected.TryGetProperty("localUpdate", out _);
        string? savedArchive = null;
        if (installedUpdate)
        {
            var hash = expected.GetProperty("sha256").GetString()!;
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) throw new InvalidDataException("包哈希无效。");
            savedArchive = Path.Combine(appsDirectory, hash + ".octoapp");
        }
        using var package = updateFile != null ? File.OpenRead(updateFile) : savedArchive != null
            ? File.OpenRead(savedArchive) : distribution.GetManifestResourceStream(resourcePrefix + ".octoapp")!;
        if (package.Length > 256L << 20) throw new InvalidDataException("应用包超过大小限制。");
        var packageHash = Convert.ToHexString(await SHA256.HashDataAsync(package));
        if (updateFile == null && (expected.GetProperty("publisherKeyId").GetString() != keyId ||
            expected.GetProperty("sha256").GetString() != packageHash))
            throw new InvalidDataException("默认应用包与签名清单不匹配。");
        package.Position = 0;
        Registration? result = null;
        await PackageIntegrity.ExtractAsync(package, appsDirectory, keyId, key, async (directory, token) =>
        {
            using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "manifest.json"), token));
            var root = manifest.RootElement;
            var id = root.GetProperty("id").GetString()!;
            var version = root.GetProperty("version").GetString()!;
            if (packageId != id || updateFile == null && expected.GetProperty("version").GetString() != version ||
                root.GetProperty("permissions").Deserialize<string[]>()!.Any(p => p is not ("filesystem.read" or "filesystem.download" or "filesystem.write")) ||
                !System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z0-9]+(\.[a-z0-9]+)+$") ||
                !Version.TryParse(version, out _) || root.GetProperty("schemaVersion").GetInt32() != 1 ||
                root.GetProperty("sdkRange").GetString() != ">=1.0.0 <2.0.0" ||
                root.GetProperty("hostRange").GetString() != ">=1.0.0 <2.0.0" ||
                !root.GetProperty("platforms").Deserialize<string[]>()!.Contains(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier))
                throw new InvalidDataException("默认应用与当前宿主或平台不兼容。");
            if (updateFile != null)
            {
                if (Version.Parse(version) <= minimumVersion) throw new InvalidDataException("更新版本必须高于当前版本。");
                expected = JsonSerializer.SerializeToElement(new { id, version, sha256 = packageHash,
                    publisherKeyId = keyId, localUpdate = true, size = package.Length });
                var saved = Path.Combine(appsDirectory, packageHash + ".octoapp");
                if (!File.Exists(saved))
                {
                    var temporary = saved + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        package.Position = 0;
                        await using (var copy = File.Create(temporary)) await package.CopyToAsync(copy, token);
                        File.Move(temporary, saved);
                    }
                    finally { File.Delete(temporary); }
                }
            }
            var entry = root.GetProperty("entry");
            var dll = entry.GetProperty("assembly").GetString()!;
            if (entry.GetProperty("type").GetString() != "dotnet-assembly" ||
                !dll.StartsWith("lib/", StringComparison.Ordinal) || Path.GetFileName(dll) != dll[4..])
                throw new InvalidDataException("应用入口无效。");
            result = new(id, version, root.GetProperty("name").GetString()!, entry.GetProperty("class").GetString()!,
                root.GetProperty("fileAssociations").Deserialize<string[]>()!,
                await File.ReadAllBytesAsync(Path.Combine(directory, dll), token),
                root.GetProperty("permissions").Deserialize<string[]>()!,
                Directory.GetFiles(Path.Combine(directory, "lib"), "*.dll")
                    .Where(path => Path.GetFileName(path) != Path.GetFileName(dll))
                    .ToDictionary(path => Path.GetFileNameWithoutExtension(path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase));
            var parent = Directory.CreateDirectory(Path.Combine(appsDirectory, id));
            var destination = Path.Combine(parent.FullName, version);
            if (!Directory.Exists(destination)) Directory.Move(directory, destination);
            var locked = expected.GetRawText();
            if (state is not { Removed: false } previous || previous.Lock != locked)
                registry.Commit(id, version, locked, false);
            WriteSnapshots();
        }, CancellationToken.None);
        return result;
    }

    private void WriteSnapshots()
    {
        using var registry = new ApplicationRegistry(appsDirectory);
        var (revision, entries) = registry.Snapshot();
        var apps = entries.Select(metadata => new { id = metadata.GetProperty("id").GetString(),
            version = metadata.GetProperty("version").GetString() });
        WriteAtomic("apps.json", JsonSerializer.SerializeToUtf8Bytes(new { generation = revision, apps }));
        WriteAtomic("apps.lock.json", JsonSerializer.SerializeToUtf8Bytes(new { generation = revision, apps = entries }));
    }

    private byte[] ReadResource(string name)
    {
        using var stream = distribution.GetManifestResourceStream(name) ?? throw new InvalidDataException("缺少默认应用资源。");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private FileStream AcquireWriter()
    {
        Directory.CreateDirectory(appsDirectory);
        return new FileStream(Path.Combine(appsDirectory, "registry.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private void WriteAtomic(string name, byte[] bytes)
    {
        var target = Path.Combine(appsDirectory, name);
        var staging = target + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(staging, bytes); File.Move(staging, target, true); }
        finally { File.Delete(staging); }
    }

    public async Task RemoveAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_registered is not { } app) return;
            EnsureStopped();
            using var writer = AcquireWriter();
            using var registry = new ApplicationRegistry(appsDirectory);
            registry.Commit(app.Id, app.Version, "{}", true);
            await UnloadAsync();
            _registered = null;
            WriteSnapshots();
            Directory.Delete(Path.Combine(appsDirectory, app.Id, app.Version), true);
        }
        finally { _gate.Release(); }
    }

    private void EnsureStopped()
    {
        if (_instances != 0) throw new InvalidOperationException("请先关闭应用的所有窗口。");
    }

    public async Task UpdateAsync(string packagePath)
    {
        await _gate.WaitAsync();
        try
        {
            EnsureStopped();
            if (_registered == null) throw new InvalidOperationException("请先恢复默认应用。");
            var update = await Task.Run(() => InstallDefaultAsync(false, packagePath));
            await UnloadAsync();
            _registered = update;
        }
        finally { _gate.Release(); }
    }

    public async Task RestoreAsync()
    {
        await _gate.WaitAsync();
        try { _registered = await Task.Run(() => InstallDefaultAsync(true)); }
        finally { _gate.Release(); }
    }

    public bool Handles(string path) => _registered?.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) == true;

    public async Task<IAppInstance> CreateAsync(AppLaunchRequest request, IAppInstanceContext context, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var app = _registered ?? throw new InvalidOperationException("应用尚未安装。");
            if (_application is null)
            {
                _context = new AssemblyLoadContext(app.Id, isCollectible: true);
                _context.Resolving += (context, name) => name.Name != null && app.Dependencies.TryGetValue(name.Name, out var dll)
                    ? context.LoadFromStream(new MemoryStream(dll, writable: false)) : null;
                using var bytes = new MemoryStream(app.Assembly);
                var type = _context.LoadFromStream(bytes).GetType(app.Class, throwOnError: true)!;
                if (!typeof(IOctoApplication).IsAssignableFrom(type)) throw new InvalidDataException("应用 SDK 不兼容。");
                _application = (IOctoApplication)Activator.CreateInstance(type)!;
            }
            var instance = await _application.CreateAsync(request, context, ct);
            Interlocked.Increment(ref _instances);
            return new TrackedInstance(instance, () => Interlocked.Decrement(ref _instances));
        }
        finally { _gate.Release(); }
    }

    private async ValueTask UnloadAsync()
    {
        if (_application != null) await _application.DisposeAsync();
        _application = null;
        _context?.Unload();
        _context = null;
    }

    public ValueTask DisposeAsync() => UnloadAsync();
    private sealed class TrackedInstance(IAppInstance instance, Action closed) : IAppInstance
    {
        private int _disposed;
        public Guid InstanceId => instance.InstanceId;
        public Avalonia.Controls.Control CreateView() => instance.CreateView();
        public Avalonia.Controls.Control? CreateTitleBarContent() => instance.CreateTitleBarContent();
        public ValueTask<bool> CanCloseAsync(CancellationToken ct) => instance.CanCloseAsync(ct);
        public ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken ct)
            => instance.SetVisualSuspendedAsync(suspended, ct);
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await instance.DisposeAsync();
            closed();
        }
    }

    private sealed record Registration(string Id, string Version, string Name, string Class, string[] Extensions, byte[] Assembly, string[] Permissions, Dictionary<string, byte[]> Dependencies);
}
