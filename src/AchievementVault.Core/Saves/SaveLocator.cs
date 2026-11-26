using AchievementVault.Core.Online;
using Microsoft.Extensions.FileSystemGlobbing;

namespace AchievementVault.Core.Saves;

/// <summary>
/// Works out where a game keeps its save files using the community Ludusavi manifest
/// (save locations for tens of thousands of PC games). Downloaded weekly and cached.
/// </summary>
public sealed class SaveLocator
{
    private const string ManifestUrl = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";
    private readonly VaultPaths _paths;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    public SaveLocator(VaultPaths paths) => _paths = paths;

    private string ManifestFile => Path.Combine(_paths.Cache, "ludusavi-manifest.yaml");

    public async Task EnsureManifestAsync(CancellationToken ct = default)
    {
        var fi = new FileInfo(ManifestFile);
        if (fi.Exists && fi.Length > 1_000_000 && DateTime.Now - fi.LastWriteTime < TimeSpan.FromDays(7)) return;
        try
        {
            Log.Info("Downloading save-location manifestâ€¦");
            var tmp = ManifestFile + ".tmp";
            await using (var s = await Http.GetStreamAsync(ManifestUrl, ct))
            await using (var f = File.Create(tmp))
                await s.CopyToAsync(f, ct);
            File.Move(tmp, ManifestFile, overwrite: true);
        }
        catch (Exception ex) { Log.Warn("Manifest download failed (will use cached copy if any): " + ex.Message); }
    }

    public sealed record ManifestFileRule(string Path, List<string> Tags, List<string> Os, List<string> Stores);

    /// <summary>Single pass over the manifest collecting entries for the requested games.</summary>
    public Dictionary<string, List<ManifestFileRule>> Lookup(IEnumerable<(string key, string name, int? steamId)> games)
    {
        var result = new Dictionary<string, List<ManifestFileRule>>();
        if (!File.Exists(ManifestFile)) return result;
        var wanted = games.ToList();
        var byName = wanted.GroupBy(g => SteamCatalog.Normalize(g.name)).ToDictionary(g => g.Key, g => g.Select(x => x.key).ToList());
        var bySteam = wanted.Where(g => g.steamId is not null).GroupBy(g => g.steamId!.Value).ToDictionary(g => g.Key, g => g.Select(x => x.key).ToList());

        string? currentName = null;
        List<ManifestFileRule>? rules = null;
        ManifestFileRule? rule = null;
        string section = "", sub = "";
        int? steamId = null;

        void Flush()
        {
            if (currentName is null || rules is null) return;
            var keys = new List<string>();
            if (byName.TryGetValue(SteamCatalog.Normalize(currentName), out var k1)) keys.AddRange(k1);
            if (steamId is not null && bySteam.TryGetValue(steamId.Value, out var k2)) keys.AddRange(k2);
            foreach (var k in keys.Distinct())
                if (!result.ContainsKey(k) || steamId is not null) result[k] = rules;
        }

        foreach (var raw in File.ReadLines(ManifestFile))
        {
            if (raw.Length == 0 || raw[0] == '#') continue;
            int indent = raw.Length - raw.TrimStart(' ').Length;
            string line = raw.Trim();
            if (indent == 0 && line.EndsWith(':'))
            {
                Flush();
                currentName = Unquote(line[..^1]);
                rules = new List<ManifestFileRule>();
                section = ""; steamId = null; rule = null;
                continue;
            }
            if (rules is null) continue;
            if (indent == 2) { section = line.TrimEnd(':'); rule = null; continue; }
            if (section == "steam" && indent == 4 && line.StartsWith("id:"))
            {
                if (int.TryParse(line[3..].Trim(), out var id)) steamId = id;
                continue;
            }
            if (section != "files" && section != "registry") continue;
            if (indent == 4 && line.EndsWith(':'))
            {
                var key = Unquote(line[..^1]);
                rule = new ManifestFileRule(section == "registry" ? RegistrySaves.Prefix + key : key, new(), new(), new());
                rules.Add(rule);
                continue;
            }
            if (rule is null) continue;
            if (indent == 6) { sub = line.TrimEnd(':'); continue; }
            if (sub == "tags" && line.StartsWith("- ")) rule.Tags.Add(line[2..].Trim());
            if (sub == "when")
            {
                var l = line.StartsWith("- ") ? line[2..] : line;
                if (l.StartsWith("os:")) rule.Os.Add(l[3..].Trim());
                if (l.StartsWith("store:")) rule.Stores.Add(l[6..].Trim());
            }
        }
        Flush();
        return result;
    }

    private static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && (s[0] == '"' && s[^1] == '"' || s[0] == '\'' && s[^1] == '\''))
        {
            s = s[1..^1];
            s = s.Replace("''", "'").Replace("\\\"", "\"");
        }
        return s;
    }

    /// <summary>Expands manifest rules into concrete existing save folders/files on this PC.</summary>
    public static List<string> Resolve(IEnumerable<ManifestFileRule> rules, string? installPath, string? storeUserId = null)
    {
        var results = new List<string>();
        foreach (var r in rules)
        {
            if (r.Os.Count > 0 && !r.Os.Contains("windows")) continue;
            if (r.Tags.Count > 0 && !r.Tags.Contains("save")) continue;
            if (RegistrySaves.IsRegistry(r.Path))
            {
                var key = RegistrySaves.Normalize(r.Path[RegistrySaves.Prefix.Length..]);
                if (key is not null && RegistrySaves.Exists(key) && !results.Contains(key, StringComparer.OrdinalIgnoreCase)) results.Add(key);
                continue;
            }
            foreach (var hit in Expand(r.Path, installPath, storeUserId))
            {
                // Back up the folder that holds save files rather than the files themselves,
                // so save slots created later are covered too (unless that folder is the game itself).
                var p = hit;
                if (File.Exists(hit) && Path.GetDirectoryName(hit) is { } dir && IsDataFolder(dir, installPath)) p = dir;
                if (!results.Contains(p, StringComparer.OrdinalIgnoreCase)) results.Add(p);
            }
        }
        // Drop entries nested inside another entry.
        return results.Where(p => !results.Any(o => o != p && p.StartsWith(o.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private static bool IsDataFolder(string dir, string? installPath)
    {
        try
        {
            if (installPath is not null && string.Equals(dir.TrimEnd('\\'), installPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
            if (Directory.EnumerateFiles(dir, "*.exe").Any() || Directory.EnumerateFiles(dir, "*.dll").Any()) return false;
            // Don't sweep up a huge shared folder (e.g. Documents) just because one save file sits there.
            return Directory.EnumerateFileSystemEntries(dir).Take(301).Count() <= 300;
        }
        catch { return false; }
    }

    public static IEnumerable<string> Expand(string pattern, string? installPath, string? storeUserId)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var map = new Dictionary<string, string?>
        {
            ["<home>"] = home,
            ["<winAppData>"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["<winLocalAppData>"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["<winLocalAppDataLow>"] = Path.Combine(home, "AppData", "LocalLow"),
            ["<winDocuments>"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["<winPublic>"] = Environment.GetEnvironmentVariable("PUBLIC"),
            ["<winProgramData>"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["<winDir>"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["<base>"] = installPath,
            ["<root>"] = installPath is null ? null : Path.GetDirectoryName(installPath),
            ["<game>"] = installPath is null ? null : Path.GetFileName(installPath),
            ["<storeUserId>"] = storeUserId ?? "*",
            ["<osUserName>"] = Environment.UserName,
            ["<storeGameId>"] = "*",
        };
        string p = pattern;
        foreach (var (k, v) in map)
        {
            if (!p.Contains(k)) continue;
            if (v is null) yield break;
            p = p.Replace(k, v);
        }
        if (p.Contains('<')) yield break; // unsupported placeholder (xdg, registryâ€¦)
        p = p.Replace('/', '\\');

        int wild = p.IndexOfAny(new[] { '*', '?' });
        if (wild < 0)
        {
            if (Directory.Exists(p) || File.Exists(p)) yield return p;
            yield break;
        }
        // Split at the last separator before the first wildcard.
        int sep = p.LastIndexOf('\\', wild);
        if (sep < 0) yield break;
        string baseDir = p[..sep];
        string rel = p[(sep + 1)..].Replace('\\', '/');
        if (!Directory.Exists(baseDir)) yield break;

        // Match directories as well as files.
        var hits = new List<string>();
        try
        {
            var depth = rel.Split('/').Length;
            foreach (var d in EnumerateDirs(baseDir, depth))
            {
                string relD = Path.GetRelativePath(baseDir, d).Replace('\\', '/');
                if (Glob(rel, relD)) hits.Add(d);
            }
            var m = new Matcher(StringComparison.OrdinalIgnoreCase);
            m.AddInclude(rel);
            foreach (var f in m.GetResultsInFullPath(baseDir)) hits.Add(f);
        }
        catch { }
        foreach (var h in hits.Distinct(StringComparer.OrdinalIgnoreCase)) yield return h;
    }

    private static IEnumerable<string> EnumerateDirs(string root, int maxDepth)
    {
        var q = new Queue<(string, int)>();
        q.Enqueue((root, 0));
        var opts = new EnumerationOptions { IgnoreInaccessible = true };
        while (q.Count > 0)
        {
            var (d, depth) = q.Dequeue();
            if (depth >= maxDepth) continue;
            foreach (var s in Directory.EnumerateDirectories(d, "*", opts))
            {
                yield return s;
                q.Enqueue((s, depth + 1));
            }
        }
    }

    private static bool Glob(string pattern, string path)
    {
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(path, rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

