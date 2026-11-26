using System.Text.Json;

namespace AchievementVault.Core.Detection;

/// <summary>One achievement entry read from a local achievement file.</summary>
public sealed record LocalAchievement(int AppId, string ApiName, bool Earned, DateTime? UnlockedAt, double? Current, double? Max, string SourceFile);

/// <summary>
/// Reads the local achievement files that some PC game releases keep instead of talking to Steam
/// (Goldberg / GSE "achievements.json", CODEX / RUNE style "achievements.ini", OnlineFix "Stats\Achievements.ini",
/// EMPRESS). They contain real unlock times, and they stay on disk after a game is uninstalled.
/// </summary>
public static class LocalAchievementFiles
{
    public static IEnumerable<string> Roots()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pub = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public";
        var roots = new[]
        {
            Path.Combine(appData, "Goldberg SteamEmu Saves"),
            Path.Combine(appData, "GSE Saves"),
            Path.Combine(appData, "Steam", "CODEX"),
            Path.Combine(appData, "EMPRESS"),
            Path.Combine(localAppData, "SKIDROW"),
            Path.Combine(pub, "Documents", "Steam"),
            Path.Combine(pub, "Documents", "OnlineFix"),
            Path.Combine(pub, "Documents", "EMPRESS"),
        };
        return roots.Where(Directory.Exists);
    }

    /// <summary>All achievement files found, keyed by Steam app id.</summary>
    public static Dictionary<int, List<string>> FindFiles()
    {
        var result = new Dictionary<int, List<string>>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        foreach (var root in Roots())
        {
            foreach (var f in Directory.EnumerateFiles(root, "achievements.*", opts))
            {
                if (!f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;
                int? appId = AppIdFromPath(f, root);
                if (appId is null) continue;
                if (!result.TryGetValue(appId.Value, out var list)) result[appId.Value] = list = new();
                list.Add(f);
            }
        }
        return result;
    }

    /// <summary>
    /// Achievement files kept inside a game's own folder (some releases save "locally" next to the exe).
    /// Definition lists in steam_settings\ are skipped; they describe achievements but hold no progress.
    /// </summary>
    public static List<string> FindInGameFolder(string installPath)
    {
        var list = new List<string>();
        if (!Directory.Exists(installPath)) return list;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        try
        {
            foreach (var f in Directory.EnumerateFiles(installPath, "achievements.*", opts))
            {
                if (!f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (f.Contains(@"\steam_settings\", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(f);
            }
        }
        catch { }
        return list;
    }

    /// <summary>Emulator data folders for one app id (achievements, stats and often the actual save files in "remote").</summary>
    public static List<string> EmulatorFolders(int appId, string? installPath)
    {
        var result = new List<string>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        string id = appId.ToString();
        foreach (var root in Roots())
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(root, id, opts))
                    if (Directory.EnumerateFileSystemEntries(d).Any()) result.Add(d);
            }
            catch { }
        }
        if (installPath is not null)
            foreach (var f in FindInGameFolder(installPath))
            {
                var dir = Path.GetDirectoryName(f)!;
                // Never back up the game itself: only small data folders without executables.
                bool hasBinaries = Directory.EnumerateFiles(dir, "*.exe").Any() || Directory.EnumerateFiles(dir, "*.dll").Any();
                if (!hasBinaries && !string.Equals(dir.TrimEnd('\\'), installPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    result.Add(dir);
            }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly HashSet<string> SaveDirNames = new(StringComparer.OrdinalIgnoreCase)
        { "SaveGames", "Savegames", "Saves", "Save", "SaveData", "savegame", "Saved Games", "userdata_saves" };
    private static readonly HashSet<string> AssetDirNames = new(StringComparer.OrdinalIgnoreCase)
        { "Content", "Engine", "Paks", "StreamingAssets", "Plugins", "Binaries", "Data", "_Redist", "Redist" };

    /// <summary>
    /// Save folders that live inside a game's install folder (some games and offline releases save there).
    /// Uninstallers that wipe the install folder delete these, so they must be backed up.
    /// </summary>
    public static List<string> SaveFoldersInGameFolder(string installPath)
    {
        var result = new List<string>();
        if (!Directory.Exists(installPath)) return result;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true };
        try
        {
            foreach (var d in Directory.EnumerateDirectories(installPath, "*", opts))
            {
                if (!SaveDirNames.Contains(Path.GetFileName(d))) continue;
                var rel = Path.GetRelativePath(installPath, d).Split('\\');
                if (rel.Any(AssetDirNames.Contains) && !rel.Contains("Saved", StringComparer.OrdinalIgnoreCase)) continue;
                if (rel.Any(s => s.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))) continue; // Unity asset folders
                var files = Directory.EnumerateFiles(d, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(5000).ToList();
                if (files.Count == 0) continue;
                if (files.Any(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                                   || f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))) continue;
                if (files.Sum(f => new FileInfo(f).Length) > 1024L * 1024 * 1024) continue; // not a save folder at that size
                result.Add(d);
            }
        }
        catch { }
        // Keep only top-most matches.
        return result.Where(p => !result.Any(o => o != p && p.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>The app id is the nearest numeric folder name between the root and the file.</summary>
    private static int? AppIdFromPath(string file, string root)
    {
        var rel = Path.GetRelativePath(root, Path.GetDirectoryName(file)!);
        foreach (var part in rel.Split(Path.DirectorySeparatorChar).Reverse())
            if (int.TryParse(part, out int id) && id > 0) return id;
        return null;
    }

    public static List<LocalAchievement> Read(int appId, IEnumerable<string> files)
    {
        var byName = new Dictionary<string, LocalAchievement>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            IEnumerable<LocalAchievement> entries;
            try
            {
                string text = File.ReadAllText(f);
                entries = f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? ParseJson(appId, text, f) : ParseIni(appId, text, f);
            }
            catch (Exception ex) { Log.Warn($"Could not read {f}: {ex.Message}"); continue; }
            foreach (var e in entries)
            {
                // Merge across files: earned beats unearned, earliest unlock time wins.
                if (!byName.TryGetValue(e.ApiName, out var cur)
                    || (e.Earned && !cur.Earned)
                    || (e.Earned && cur.Earned && e.UnlockedAt < cur.UnlockedAt))
                    byName[e.ApiName] = e;
            }
        }
        return byName.Values.ToList();
    }

    private static IEnumerable<LocalAchievement> ParseJson(int appId, string text, string file)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                bool earned = GetBool(p.Value, "earned", "achieved", "Achieved");
                long t = GetLong(p.Value, "earned_time", "UnlockTime", "unlock_time", "time");
                yield return new LocalAchievement(appId, p.Name, earned, earned ? FromUnix(t) : null,
                    GetDouble(p.Value, "progress", "CurProgress"), GetDouble(p.Value, "max_progress", "MaxProgress"), file);
            }
        }
        else if (root.ValueKind == JsonValueKind.Array) // some formats store a list of {name, achieved, unlocktime}
        {
            foreach (var e in root.EnumerateArray())
            {
                string? name = e.TryGetProperty("name", out var n) ? n.GetString() : e.TryGetProperty("apiname", out var a) ? a.GetString() : null;
                if (name is null) continue;
                bool earned = GetBool(e, "achieved", "earned");
                yield return new LocalAchievement(appId, name, earned, earned ? FromUnix(GetLong(e, "unlocktime", "earned_time")) : null, null, null, file);
            }
        }
    }

    private static IEnumerable<LocalAchievement> ParseIni(int appId, string text, string file)
    {
        string? section = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<LocalAchievement>();

        void Flush()
        {
            if (section is null || section.Equals("SteamAchievements", StringComparison.OrdinalIgnoreCase) || values.Count == 0) return;
            bool earned = values.TryGetValue("Achieved", out var a) && (a == "1" || a.Equals("true", StringComparison.OrdinalIgnoreCase))
                          || values.TryGetValue("State", out var s) && s == "1";
            long t = 0;
            foreach (var k in new[] { "UnlockTime", "timestamp", "Time" })
                if (values.TryGetValue(k, out var tv) && long.TryParse(tv, out t)) break;
            double? cur = values.TryGetValue("CurProgress", out var c) && double.TryParse(c, out var cd) ? cd : null;
            double? max = values.TryGetValue("MaxProgress", out var m) && double.TryParse(m, out var md) ? md : null;
            results.Add(new LocalAchievement(appId, section, earned, earned ? FromUnix(t) : null, cur, max is > 0 ? max : null, file));
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                Flush();
                section = line[1..^1].Trim();
                values.Clear();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq > 0) values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        Flush();
        return results;
    }

    private static DateTime? FromUnix(long t) => t > 946684800 ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime : null;

    private static bool GetBool(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v))
                return v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.Number => v.GetDouble() != 0, JsonValueKind.String => v.GetString() is "1" or "true", _ => false };
        return false;
    }

    private static long GetLong(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        return 0;
    }

    private static double? GetDouble(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return null;
    }
}
