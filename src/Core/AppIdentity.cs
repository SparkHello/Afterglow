using Microsoft.Win32;
using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace Afterglow.Core;

internal sealed record Product(string Id, string Name, string Root, string Source);
internal sealed record Registration(string Key, string Display, string Version, string Icon, string InstallDirectory);

/// <summary>Identification for observation only. Never treat a match as authority to control a process.</summary>
internal sealed class AppIdentity
{
    internal const string HeyboxId = "app.heybox.accelerator";
    internal const string ClashId = "app.clash.verge";
    private Dictionary<string, Product> _roots = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Product> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Product> _observed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collisions = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string,Registration> Registrations { get; private set; } = [];
    internal bool Complete { get; private set; } = true;

    internal void RefreshFrom(AppIdentity fresh)
    {
        if (ReferenceEquals(this, fresh) || !fresh.Complete) return;
        _roots = fresh._roots;
        _exact = fresh._exact;
        Registrations = fresh.Registrations;
        Complete = true;
    }
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string ProgramFiles32 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string UserDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string Data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    private static readonly string HeyboxRoot = Path.Combine(ProgramFiles32, @"Qingfeng\HeyboxAccelerator");
    private static readonly string ClashRoot = Path.Combine(ProgramFiles, "Clash Verge");
    private static readonly string ClashHelper = Path.Combine(Data, "clash-verge-service");
    private static readonly string[] CommonRoots = [Windows, ProgramFiles, ProgramFiles32, UserDir, Local, Roaming,
        Data, Path.Combine(Local, "Programs"), Path.Combine(UserDir, "Downloads"),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),Path.Combine(Local, "Temp"),
        Path.Combine(ProgramFiles, "Common Files"),Path.Combine(ProgramFiles32, "Common Files")];

    internal AppIdentity(bool installed = true)
    {
        if (installed) ReadInstallations();
    }

    private static bool Under(string file, string folder) =>
        folder.Length > 0 && file.Length > folder.Length && file[folder.Length] == '\\' &&
        file.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    internal static bool IsWindows(string path) => Under(path, Windows);
    internal static bool IsLocal(string? path) =>
        path is { Length: > 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    internal static string Key(string path) => "app." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))[..12]).ToLowerInvariant();

    internal static bool Missing(Exception e) => e is ArgumentException or IOException or SecurityException
        or UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception;

    private static Product? Special(string path)
    {
        if (Under(path, HeyboxRoot))
            return new(HeyboxId, "小黑盒加速器", HeyboxRoot, "安装目录内的组件");
        if (Under(path, ClashRoot) || Under(path, ClashHelper))
            return new(ClashId, "Clash Verge", ClashRoot, "主程序或专属辅助服务目录");
        return null;
    }

    internal Product? Known(string path)
    {
        if (!IsLocal(path)) return null;
        if (Special(path) is { } sp) return sp;
        if (_exact.TryGetValue(path, out var p)) return p;
        for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            if (_roots.TryGetValue(dir, out p)) return p;
        return _observed.GetValueOrDefault(path);
    }

    internal Product Resolve(string path)
    {
        if (Known(path) is { } known) return known;
        string name = Path.GetFileNameWithoutExtension(path);
        // Prefer a human-readable version resource, but never group unrelated files only by product name.
        if (IsLocal(path) && !IsWindows(path))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                var display = info.ProductName?.Trim();
                if (!string.IsNullOrEmpty(display) && display.Length <= 60 &&
                    !display.Contains('\n') && !display.Contains('\r') && !display.Contains("Electron", StringComparison.OrdinalIgnoreCase) &&
                    !display.Contains("Microsoft® Windows", StringComparison.OrdinalIgnoreCase))
                    name = display;
            }
            catch (Exception e) when (Missing(e)) { }
        }
        if (_observed.Count >= 1024) _observed.Clear();
        return _observed[path] = new(Key(path), name, Path.GetDirectoryName(path) ?? "", "已核对可执行文件路径");
    }

    internal static string ExtractExe(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string path = Environment.ExpandEnvironmentVariables(raw.Trim().TrimStart('"'));
        int ext = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (ext < 1 || (ext + 4 < path.Length && path[ext + 4] is not (' ' or '\t' or '"' or ','))) return "";
        path = path[..(ext + 4)];
        return IsLocal(path) && !path.Contains(@"\..\") ? path : "";
    }

    private void ReadInstallations()
    {
        foreach (var hive in new[] {RegistryHive.CurrentUser, RegistryHive.LocalMachine})
        foreach (var view in new[] {RegistryView.Registry64, RegistryView.Registry32})
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var list = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (list is null) continue;
                foreach (string subkey in list.GetSubKeyNames())
                {
                    try
                    {
                        using var r = list.OpenSubKey(subkey);
                        string? display = (r?.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrWhiteSpace(display) || display.Length > 120) continue;
                        string icon = ExtractExe(r?.GetValue("DisplayIcon") as string);
                        string dir = (r?.GetValue("InstallLocation") as string ?? "").Trim().Trim('"').TrimEnd('\\');
                        string version = (r?.GetValue("DisplayVersion") as string ?? "").Trim();
                        // Duplicate 32/64-bit views are common for a per-user hive. Preserve
                        // separate keys for genuinely distinct machine-wide registrations.
                        string regKey = Key($"{hive}/{(hive==RegistryHive.CurrentUser?0:(int)view)}/{subkey}");
                        if (!display.Any(char.IsControl) && r?.GetValue("SystemComponent") is not 1)
                            Registrations[regKey] = new(regKey,display,version,icon,dir);
                        // Do not trust a single uninstall command to claim all programs in a folder.
                        if (IsLocal(dir) && !IsWindows(dir) && !dir.Contains(@"\..\") &&
                            !CommonRoots.Contains(dir, StringComparer.OrdinalIgnoreCase) && dir.Count(c=>c=='\\') >= 2)
                        {
                            var p = new Product(Key(dir), display, dir, "与登记的安装目录匹配");
                            if (_roots.TryGetValue(dir, out var existing) && existing.Name != display)
                            {
                                _collisions.Add(dir);
                                _roots.Remove(dir);
                            }
                            else if (!_collisions.Contains(dir)) _roots[dir] = p;
                        }
                        if (icon.Length > 0 && !IsWindows(icon))
                        {
                            if (_roots.TryGetValue(dir, out var installed) && Under(icon,dir)) _exact.TryAdd(icon, installed);
                            else _exact.TryAdd(icon, new(Key(icon), display, Path.GetDirectoryName(icon)!, "与登记的应用程序路径匹配"));
                        }
                    }
                    catch (Exception e) when (Missing(e)) { Complete = false; }
                }
            }
            catch (Exception e) when (Missing(e)) { Complete = false; }
        }
    }
}
