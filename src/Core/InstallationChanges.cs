namespace Afterglow.Core;

/// <summary>A registration is a hint, not proof that an app was installed or removed.
/// Compare only complete samples from this run. Never retain uninstall commands.</summary>
internal sealed class InstallationChanges
{
    private readonly Dictionary<string,Registration> _previous = [];
    private readonly HashSet<string> _pending = [];
    private bool _initialized;
    internal bool NeedsConfirmation => _pending.Count != 0;

    internal void Observe(Dictionary<string, Registration> registrations, bool complete,
        IEnumerable<(string Path, string Kind)> references, List<Observation> events)
    {
        if (!complete)
        {
            _pending.Clear();
            return;
        }
        if (!_initialized)
        {
            foreach (var pair in registrations) _previous.Add(pair.Key, pair.Value);
            _initialized = true;
            return;
        }

        List<Observation> changes = [];
        foreach (var (key,current) in registrations)
        {
            _pending.Remove(key);
            if (!_previous.TryGetValue(key,out var old))
                changes.Add(new("system",$"新增安装记录 · {current.Display}",
                    "本次看到新的软件登记。安装、更新或修复都可能新增记录。",false));
            else if (old != current)
                changes.Add(new("system",$"安装记录有变化 · {current.Display}",
                    "登记名称、版本或安装位置已变化。请结合近期安装或更新核对。",false));
            _previous[key] = current;
        }
        foreach (var (key,previous) in _previous.ToArray())
        {
            if (registrations.ContainsKey(key) || _pending.Add(key)) continue;
            _pending.Remove(key);
            _previous.Remove(key);

            // During a package upgrade an installer may switch registry keys. Suppress
            // uninstallation hints for replaced or shared executable references.
            string icon = previous.Icon;
            if (registrations.Values.Any(r =>
                string.Equals(previous.Display,r.Display,StringComparison.OrdinalIgnoreCase) ||
                icon.Length>0 && string.Equals(icon,r.Icon,StringComparison.OrdinalIgnoreCase))) continue;

            bool specific = AppIdentity.IsLocal(icon) && !AppIdentity.IsWindows(icon) &&
                !_previous.Values.Any(r=>string.Equals(icon,r.Icon,StringComparison.OrdinalIgnoreCase));
            string[] matches = specific ? references
                .Where(item=>string.Equals(icon,item.Path,StringComparison.OrdinalIgnoreCase))
                .Select(item=>item.Kind).Distinct().Order().ToArray() : [];
            string message = matches.Length==0
                ? "两次核对均未看到原软件登记。可能已卸载或更换版本，不能据此确认已清理。"
                : $"原软件登记已连续两次未见。以下项目仍引用原登记的程序路径：{string.Join("、",matches)}。请复查，不据此判断为恶意行为。";
            changes.Add(new("system",$"安装记录不再可见 · {previous.Display}",message,false));
        }
        if (changes.Count>6)
            events.Add(new("system","软件安装记录批量变化",$"本次共 {changes.Count} 项变更，可在 Windows 的「已安装的应用」中核对。",false));
        else events.AddRange(changes);
    }
}
