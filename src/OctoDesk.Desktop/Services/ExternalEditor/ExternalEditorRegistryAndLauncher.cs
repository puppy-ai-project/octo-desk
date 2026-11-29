using System.Diagnostics;

namespace OctoDesk.Desktop.Services.ExternalEditor;

/// <summary>
/// 双平台外部编辑器发现与安全启动器（macOS + Windows，运行期分发、严禁拼接 shell 命令）。
/// </summary>
public sealed class ExternalEditorRegistryAndLauncher
{
    public const string SystemDefaultId = "system";
    public const string CustomEditorId = "custom";

    public static IReadOnlyList<EditorDescriptor> DiscoverEditors()
        => DiscoverEditorsForPlatform(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(), path => File.Exists(path) || Directory.Exists(path));

    /// <summary>
    /// 提取外部编辑器的简短显示名称（仅保留末段名称，不含前导路径与 .app/.exe 等扩展名）。
    /// </summary>
    public static string ResolveShortDisplayName(
        ExternalEditorSettings settings,
        IReadOnlyList<EditorDescriptor>? discovered = null)
    {
        var customPath = settings.CustomEditorPath?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            return ExtractAppName(customPath);
        }

        if (string.IsNullOrWhiteSpace(settings.EditorId)
            || string.Equals(settings.EditorId, SystemDefaultId, StringComparison.OrdinalIgnoreCase))
        {
            return "系统默认";
        }

        var editors = discovered ?? DiscoverEditors();
        var match = editors.FirstOrDefault(e => string.Equals(e.Id, settings.EditorId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            if (!string.IsNullOrWhiteSpace(match.PathOrBundle))
            {
                return ExtractAppName(match.PathOrBundle);
            }
            return match.DisplayName;
        }

        return ExtractAppName(settings.EditorId);
    }

    private static string ExtractAppName(string pathOrName)
    {
        var trimmed = pathOrName.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed)) return "系统默认";

        var sepIndex = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        var leaf = sepIndex >= 0 ? trimmed[(sepIndex + 1)..] : trimmed;
        var withoutExt = Path.GetFileNameWithoutExtension(leaf);
        return string.IsNullOrWhiteSpace(withoutExt) ? leaf : withoutExt;
    }

    public static IReadOnlyList<EditorDescriptor> DiscoverEditorsForPlatform(
        bool isMacOs,
        bool isWindows,
        Func<string, bool> existsCheck)
    {
        var list = new List<EditorDescriptor>();

        if (isMacOs)
        {
            list.Add(new EditorDescriptor(SystemDefaultId, "系统默认文本编辑器", "", true));
            var candidates = new (string Id, string Name, string Path)[]
            {
                ("vscode", "Visual Studio Code", "/Applications/Visual Studio Code.app"),
                ("cursor", "Cursor", "/Applications/Cursor.app"),
                ("sublime", "Sublime Text", "/Applications/Sublime Text.app"),
                ("coteditor", "CotEditor", "/Applications/CotEditor.app"),
                ("zed", "Zed", "/Applications/Zed.app"),
                ("textedit", "文本编辑 (TextEdit)", "/System/Applications/TextEdit.app")
            };
            foreach (var (id, name, path) in candidates)
            {
                if (existsCheck(path))
                {
                    list.Add(new EditorDescriptor(id, name, path, true));
                }
            }
            list.Add(new EditorDescriptor(CustomEditorId, "自定义编辑器...", "", true));
            return list;
        }

        if (isWindows)
        {
            list.Add(new EditorDescriptor(SystemDefaultId, "系统默认文本编辑器", "", true));
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            var candidates = new (string Id, string Name, string[] Paths)[]
            {
                ("vscode", "Visual Studio Code", [
                    Path.Combine(localApp, "Programs", "Microsoft VS Code", "Code.exe"),
                    Path.Combine(progFiles, "Microsoft VS Code", "Code.exe")
                ]),
                ("cursor", "Cursor", [
                    Path.Combine(localApp, "Programs", "cursor", "Cursor.exe")
                ]),
                ("notepadpp", "Notepad++", [
                    Path.Combine(progFiles, "Notepad++", "notepad++.exe"),
                    Path.Combine(progFilesX86, "Notepad++", "notepad++.exe")
                ]),
                ("sublime", "Sublime Text", [
                    Path.Combine(progFiles, "Sublime Text", "sublime_text.exe"),
                    Path.Combine(progFiles, "Sublime Text 3", "sublime_text.exe")
                ]),
                ("notepad", "记事本 (Notepad)", [
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe")
                ])
            };

            foreach (var (id, name, paths) in candidates)
            {
                var hit = paths.FirstOrDefault(existsCheck);
                if (hit is not null)
                {
                    list.Add(new EditorDescriptor(id, name, hit, true));
                }
            }
            list.Add(new EditorDescriptor(CustomEditorId, "自定义编辑器...", "", true));
            return list;
        }

        list.Add(new EditorDescriptor(SystemDefaultId, "系统默认文本编辑器", "", true));
        list.Add(new EditorDescriptor(CustomEditorId, "自定义编辑器...", "", true));
        return list;
    }

    public static (ProcessStartInfo StartInfo, string DisplayName) BuildLaunchStartInfo(
        string localFilePath,
        ExternalEditorSettings settings,
        bool isMacOs,
        bool isWindows,
        IReadOnlyList<EditorDescriptor>? discovered = null)
    {
        var isAbsolute = isWindows
            ? (localFilePath.Length >= 3 && char.IsAsciiLetter(localFilePath[0]) && localFilePath[1] == ':' && (localFilePath[2] == '\\' || localFilePath[2] == '/'))
              || localFilePath.StartsWith(@"\\", StringComparison.Ordinal)
            : localFilePath.StartsWith('/');
        if (string.IsNullOrWhiteSpace(localFilePath) || !isAbsolute)
        {
            throw new ArgumentException("本地工作副本路径必须是绝对路径。", nameof(localFilePath));
        }

        if (localFilePath.Any(c => c is '\0' or '\r' or '\n'))
        {
            throw new ArgumentException("本地工作副本路径包含非法控制字符。", nameof(localFilePath));
        }

        var editors = discovered ?? DiscoverEditors();
        var customPath = settings.CustomEditorPath?.Trim() ?? string.Empty;
        var selected = string.IsNullOrWhiteSpace(customPath)
            ? editors.FirstOrDefault(e => string.Equals(e.Id, settings.EditorId, StringComparison.Ordinal))
            : null;

        var targetApp = !string.IsNullOrWhiteSpace(customPath)
            ? customPath
            : selected?.PathOrBundle ?? string.Empty;
        var displayName = !string.IsNullOrWhiteSpace(customPath)
            ? Path.GetFileNameWithoutExtension(customPath)
            : selected?.DisplayName ?? "系统默认文本编辑器";

        if (isMacOs)
        {
            if (string.IsNullOrWhiteSpace(targetApp))
            {
                // 系统默认文本编辑器：/usr/bin/open -t -- <file>（防止文件名以 - 开头变成选项）
                var psi = new ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(localFilePath);
                return (psi, "系统默认文本编辑器");
            }

            if (targetApp.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !targetApp.Contains('/'))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "/usr/bin/open",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(targetApp);
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(localFilePath);
                return (psi, displayName);
            }

            var directMac = new ProcessStartInfo
            {
                FileName = targetApp,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            directMac.ArgumentList.Add(localFilePath);
            return (directMac, displayName);
        }

        if (isWindows)
        {
            if (string.IsNullOrWhiteSpace(targetApp))
            {
                var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = File.Exists(notepad) ? notepad : "notepad.exe",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(localFilePath);
                return (psi, "记事本 (Notepad)");
            }

            var winPsi = new ProcessStartInfo
            {
                FileName = targetApp,
                UseShellExecute = false
            };
            winPsi.ArgumentList.Add(localFilePath);
            return (winPsi, displayName);
        }

        var fallback = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(targetApp) ? "xdg-open" : targetApp,
            UseShellExecute = false
        };
        fallback.ArgumentList.Add(localFilePath);
        return (fallback, displayName);
    }

    public static string Launch(string localFilePath, ExternalEditorSettings settings)
    {
        var (psi, displayName) = BuildLaunchStartInfo(
            localFilePath,
            settings,
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsWindows());

        using var process = Process.Start(psi)
            ?? throw new IOException($"无法启动外部编辑器「{displayName}」，请在偏好设置中检查编辑器路径。");
        return displayName;
    }

    /// <summary>
    /// 构造在系统文件管理器中定位并选中指定本地文件的进程启动参数（macOS Finder / Windows Explorer）。
    /// </summary>
    public static ProcessStartInfo BuildRevealInFileManagerStartInfo(
        string localFilePath,
        bool fileExists,
        bool isMacOs,
        bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || localFilePath.Any(c => c is '\0' or '\r' or '\n'))
        {
            throw new ArgumentException("本地路径无效。", nameof(localFilePath));
        }

        if (isMacOs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false
            };
            if (fileExists)
            {
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(localFilePath);
            }
            else
            {
                var parent = Path.GetDirectoryName(localFilePath);
                psi.ArgumentList.Add(string.IsNullOrWhiteSpace(parent) ? localFilePath : parent);
            }
            return psi;
        }

        if (isWindows)
        {
            if (fileExists)
            {
                // explorer.exe /select,"<path>" 需要把 /select, 与引号路径合并传递，避免参数拆断
                var sanitized = localFilePath.Replace("\"", string.Empty);
                return new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{sanitized}\"",
                    UseShellExecute = false
                };
            }

            var parent = Path.GetDirectoryName(localFilePath);
            var fallbackWin = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false
            };
            fallbackWin.ArgumentList.Add(string.IsNullOrWhiteSpace(parent) ? localFilePath : parent);
            return fallbackWin;
        }

        var linuxParent = Path.GetDirectoryName(localFilePath);
        var linuxPsi = new ProcessStartInfo
        {
            FileName = "xdg-open",
            UseShellExecute = false
        };
        linuxPsi.ArgumentList.Add(string.IsNullOrWhiteSpace(linuxParent) ? localFilePath : linuxParent);
        return linuxPsi;
    }

    public static void RevealInFileManager(string localFilePath)
    {
        var exists = File.Exists(localFilePath);
        var parent = Path.GetDirectoryName(localFilePath);
        if (!exists && (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)))
        {
            throw new DirectoryNotFoundException("本地工作副本及其所在目录均不存在，可点击「重新下载」恢复。");
        }

        var psi = BuildRevealInFileManagerStartInfo(
            localFilePath,
            exists,
            OperatingSystem.IsMacOS(),
            OperatingSystem.IsWindows());

        using var _ = Process.Start(psi)
            ?? throw new IOException("无法打开系统文件管理器定位该文件。");
    }
}
