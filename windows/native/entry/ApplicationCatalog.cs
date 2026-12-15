using DeepSeek.Cua.Protocol;

namespace DeepSeek.Cua.Windows;

internal sealed record ShellApplication(string AppId, string DisplayName, bool HasShellName, string? TargetPath = null);
internal sealed record ResolvedWindow(nint Handle, string AppId, string? ExecutablePath, string ProcessName,
    uint ProcessId, uint? IntegrityLevel, string? ShellId = null, WindowTraits Traits = default);
internal sealed record CatalogApplication(string AppId, string DisplayName, string? ExecutablePath, bool IsRunning,
    bool Ambiguous = false);

// AUMIDs are ordinal. Only local executable paths are case-insensitive. In particular, don't
// conflate browser profiles or packaged apps just because they have the same host executable.
internal static class ApplicationCatalog
{
    internal static bool IsExecutable(string? path) => path is { Length: > 3 } && char.IsAsciiLetter(path[0])
        && path[1] == ':' && path[2] == '\\' && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    internal static bool SamePath(string? a, string? b) => IsExecutable(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Resolve the StartApps form {known-folder-guid}\relative.exe using the OS, not a hardcoded drive.
    internal static string? Target(string appId, string? link, Func<Guid, string?> knownFolder)
    {
        if (IsExecutable(link)) return link;
        if (IsExecutable(appId)) return appId;
        if (appId.Length <= 39 || appId[38] != '\\' || !Guid.TryParseExact(appId[..38], "B", out var id)) return null;
        var suffix = appId[39..];
        if (suffix.Contains(':') || suffix.Contains('/') || suffix.Split('\\').Any(part => part is "" or "." or "..")) return null;
        if (knownFolder(id) is not { } root) return null;
        var path = root.TrimEnd('\\') + "\\" + suffix;
        return IsExecutable(path) ? path : null;
    }

    internal static bool Matches(string appId, string? targetPath, ResolvedWindow window)
    {
        if (appId == window.AppId || SamePath(appId, window.AppId)) return true;
        // A path-only window has no explicit window/package identity. Only such windows
        // may be associated through Shell metadata; a display name is never an identity.
        if (!SamePath(window.ExecutablePath, window.AppId)) return false;
        if (IsExecutable(targetPath)) return SamePath(targetPath, window.ExecutablePath);
        return window.ShellId == appId;
    }

    internal static CatalogApplication[] Merge(ShellApplication[] shell, ResolvedWindow[] windows, bool includeWindowOnly)
    {
        var rows = new List<CatalogApplication>();
        var used = new HashSet<nint>();
        var links = shell.Where(x => x.TargetPath != null).GroupBy(x => x.TargetPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.AppId).Distinct(StringComparer.Ordinal).Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var group in shell.Where(x => x.AppId.Length != 0).GroupBy(x => x.AppId, StringComparer.Ordinal))
        {
            var entry = group.OrderByDescending(x => x.HasShellName).ThenBy(x => x.DisplayName, StringComparer.Ordinal).First();
            var paths = group.Select(x => x.TargetPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var path = paths.Length == 1 ? paths[0] : null;
            bool shared = path != null && links[path] > 1;
            var matches = windows.Where(w => Matches(entry.AppId, shared ? null : path, w)).ToArray();
            var aliases = matches.Where(w => w.AppId != entry.AppId).Select(w => w.ExecutablePath)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            bool ambiguous = paths.Length > 1 || aliases.Length > 1 || (shared && matches.Length == 0 &&
                windows.Any(w => SamePath(path, w.ExecutablePath)));
            if (!ambiguous) foreach (var w in matches) used.Add(w.Handle);
            var binding = shared || ambiguous ? null : path ?? aliases.SingleOrDefault();
            rows.Add(new(entry.AppId, entry.DisplayName, binding, matches.Length > 0, ambiguous));
        }
        if (includeWindowOnly)
        {
            foreach (var group in windows.Where(w => !used.Contains(w.Handle) && w.AppId.Length > 0 && w.ProcessName.Length > 0)
                .GroupBy(w => w.AppId, StringComparer.Ordinal))
            {
                if (rows.Any(row => row.AppId == group.Key)) continue;
                var first = group.OrderBy(w => w.ProcessName, StringComparer.Ordinal).First();
                rows.Add(new(first.AppId, first.ProcessName, first.ExecutablePath, true));
            }
        }
        return rows.OrderBy(x => x.AppId, StringComparer.Ordinal).ToArray();
    }

    internal static CatalogApplication Select(IReadOnlyList<CatalogApplication> applications, string selector)
    {
        var entry = applications.FirstOrDefault(app => app.AppId == selector)
            ?? throw new NativeFailure("APP_NOT_FOUND", "Use an exact application id or an existing absolute .exe file path");
        if (entry.Ambiguous) throw new NativeFailure("AMBIGUOUS_APP", "应用目录关联不唯一，请从运行列表选择确切的应用 ID；未启动新实例");
        return entry;
    }
}
