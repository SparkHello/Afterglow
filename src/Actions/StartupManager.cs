using Microsoft.Win32;

namespace Afterglow.Actions;

internal static class StartupManager
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Backup = @"Software\Afterglow\DisabledStartup";
    private static readonly object Gate = new();
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal sealed record Value(string Command, RegistryValueKind Kind);
    internal interface IValues
    {
        Value? Get(bool backup, string name);
        void Write(bool backup, string name, Value value);
        void Delete(bool backup, string name);
    }

    private sealed class LiveValues : IValues
    {
        public Value? Get(bool backup, string name)
        {
            using var key = Registry.CurrentUser.OpenSubKey(backup ? Backup : Run);
            var raw = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (key is null || raw is null) return null;
            return new(raw as string ?? "", key.GetValueKind(name));
        }

        public void Write(bool backup, string name, Value value)
        {
            using var key = Registry.CurrentUser.CreateSubKey(backup ? Backup : Run, true);
            key.SetValue(name, value.Command, value.Kind);
            key.Flush();
        }

        public void Delete(bool backup, string name)
        {
            using var key = Registry.CurrentUser.OpenSubKey(backup ? Backup : Run, true);
            if (key is null) throw new InvalidOperationException("启动项已变化，请刷新后再试。");
            key.DeleteValue(name, true);
            key.Flush();
        }
    }

    // Unquoted paths with spaces, relative commands and indirect script hosts are deliberately unsupported.
    internal static string? Executable(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)) return null;
        string cmd = Environment.ExpandEnvironmentVariables(text.Trim());
        string path;
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            if (end < 2 || (end + 1 < cmd.Length && !char.IsWhiteSpace(cmd[end + 1]))) return null;
            path = cmd[1..end];
        }
        else
        {
            int separator = cmd.IndexOf(' ');
            path = separator < 0 ? cmd : cmd[..separator];
        }
        return TargetPolicy.AllowedPath(path) ? path : null;
    }

    internal static StartupEntry? Describe(IValues values, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return null;
        var current = values.Get(false, name);
        var original = values.Get(true, name);
        var display = original ?? current;
        if (display is null || display.Kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString)) return null;
        string? path = Executable(display.Command);
        if (path is null) return null;
        return new StartupEntry(name, display.Command, path, current is null,
            current is not null && original is not null && current != original)
        {
            Kind = display.Kind,
            Reactivated = original is not null && current is not null
        };
    }

    internal static IReadOnlyList<StartupEntry> Read()
    {
        lock (Gate)
        {
            using var run = Registry.CurrentUser.OpenSubKey(Run);
            using var backup = Registry.CurrentUser.OpenSubKey(Backup);
            var values = new LiveValues();
            var entries = new List<StartupEntry>();
            foreach (var name in (run?.GetValueNames() ?? []).Union(backup?.GetValueNames() ?? [], Names))
            {
                try
                {
                    if (Describe(values, name) is { } entry) entries.Add(entry);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
                {
                    // A single unreadable, malformed or disappearing item must not invalidate the remaining records.
                }
            }
            return entries.OrderBy(x => x.Name, Names).ToArray();
        }
    }

    internal static ActionResult Change(StartupEntry selected, bool enabled)
    {
        lock (Gate)
        {
            TargetPolicy.DemandPath(selected.ExePath);
            return Transfer(new LiveValues(), selected, enabled);
        }
    }

    // Copy and verify before deleting. If interrupted, either the source survives or both copies exist.
    internal static ActionResult Transfer(IValues data, StartupEntry selected, bool enabled)
    {
        var name = selected.Name;
        if (selected.Conflict || Describe(data, name) != selected)
            return new(false, "同名启动项已变化。保留原备份，请刷新并核对。");
        if (selected.Disabled != enabled) return new(false, "该启动项已处于目标状态。");

        var value = new Value(selected.Command, selected.Kind);
        bool sourceIsBackup = enabled;
        bool targetIsBackup = !enabled;
        var existing = data.Get(targetIsBackup, name);
        if (existing is not null && existing != value)
            return new(false, "已存在内容不同的同名项，不会覆盖。");
        if (existing is null) data.Write(targetIsBackup, name, value);
        if (data.Get(targetIsBackup, name) != value || data.Get(sourceIsBackup, name) != value)
            return new(false, "复制期间发生变化，保留原始记录。请刷新后核对。");

        data.Delete(sourceIsBackup, name);
        if (data.Get(sourceIsBackup, name) is not null || data.Get(targetIsBackup, name) != value)
            return new(false, "状态复查不一致，请刷新并核对启动项。");
        return new(true, enabled
            ? "已还原当前用户的登录启动项。其他系统启动设置保持不变。"
            : "已备份并移除这条登录启动项，可在此恢复。当前进程不受影响。");
    }
}
