using System.Text.Json;
using System.Text.RegularExpressions;
using AchievementVault.Core.Online;

namespace AchievementVault.Core.Detection;

/// <summary>A game found on disk during a scan.</summary>
public sealed record DetectedGame(
    string Name,
    GameSource Source,
    string InstallPath,
    string? ExePath,
    int? SteamAppId = null,
    string? StoreId = null,
    bool RequireAchievements = false); // heuristic finds are only kept if Steam knows achievements for them

/// <summary>
/// Finds installed games: GOG / standalone installs (goggame-*.info), Unity & Unreal game folders,
/// Steam libraries, Epic manifests, and games added by hand.
/// </summary>
public static partial class GameScanner
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "System Volume Information", "ProgramData", "Recovery", "PerfLogs",
        "Users", "Intel", "AMD", "NVIDIA", "Microsoft", "Windows Defender", "WindowsApps", "Common Files",
        "dotnet", "Microsoft SDKs", "Microsoft Visual Studio", "Reference Assemblies", "Windows Kits",
        "node_modules", ".git", "MonoBleedingEdge", "Engine", "_Redist", "redist", "DirectX", "Steam", "Epic Games",
        "Android", "Java", "Unity", "Unity Hub", "Docker", "Git", "Python", "PostgreSQL", "VirtualBox",
    };

    public static List<DetectedGame> Scan(VaultSettings settings, CancellationToken ct = default)
    {
        var found = new List<DetectedGame>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(DetectedGame g)
        {
            if (seenPaths.Add(Path.GetFullPath(g.InstallPath).TrimEnd('\\'))) found.Add(g);
        }

        if (settings.ScanSteam) foreach (var g in SafeEnum(ScanSteam, "Steam")) Add(g);
        if (settings.ScanEpic) foreach (var g in SafeEnum(ScanEpic, "Epic")) Add(g);
        foreach (var root in settings.ScanFolders.Where(Directory.Exists))
            foreach (var g in SafeEnum(() => ScanFolder(root, 3, ct), root)) Add(g);
        foreach (var exe in settings.ManualGames.Where(File.Exists))
        {
            var dir = Path.GetDirectoryName(exe)!;
            var gog = ReadGogInfo(dir);
            Add(new DetectedGame(gog?.Name ?? PrettyName(Path.GetFileNameWithoutExtension(exe)), GameSource.Manual, dir, exe, SteamAppId: FindSteamAppId(dir), StoreId: gog?.GameId));
        }
        return found;
    }

    private static IEnumerable<DetectedGame> SafeEnum(Func<IEnumerable<DetectedGame>> f, string what)
    {
        try { return f().ToList(); }
        catch (Exception ex) { Log.Warn($"Scan of {what} failed: {ex.Message}"); return Array.Empty<DetectedGame>(); }
    }

    // ---------------- folders (GOG / Unity / Unreal) ----------------

    private static IEnumerable<DetectedGame> ScanFolder(string root, int maxDepth, CancellationToken ct)
    {
        var queue = new Queue<(string dir, int depth)>();
        queue.Enqueue((root, 0));
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();
            DetectedGame? game = null;
            try { game = IdentifyGameFolder(dir); } catch { }
            if (game is not null)
            {
                yield return game;
                continue; // don't descend into a game
            }
            if (depth >= maxDepth) continue;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir, "*", opts).ToList(); } catch { continue; }
            foreach (var s in subs)
            {
                var name = Path.GetFileName(s);
                if (SkipDirs.Contains(name) || name.StartsWith('.') || name.StartsWith('$')) continue;
                queue.Enqueue((s, depth + 1));
            }
        }
    }

    /// <summary>Returns a game if this folder is a game's install root.</summary>
    public static DetectedGame? IdentifyGameFolder(string dir)
    {
        var g = IdentifyByLayout(dir);
        if (g is null || g.SteamAppId is not null) return g;
        // Many releases ship a file naming the exact Steam app id; use it for a precise match.
        var appId = FindSteamAppId(dir);
        return appId is null ? g : g with { SteamAppId = appId };
    }

    private static DetectedGame? IdentifyByLayout(string dir)
    {
        var gog = ReadGogInfo(dir);
        if (gog is not null)
        {
            string? exe = gog.ExeRelative is null ? null : Path.Combine(dir, gog.ExeRelative);
            return new DetectedGame(gog.Name, GameSource.Gog, dir, exe is not null && File.Exists(exe) ? exe : FindMainExe(dir), StoreId: gog.GameId);
        }

        // Offline installs: an Inno Setup uninstall log plus a Steam app id file (steam_appid.txt / emulator .ini).
        // Kept whatever the engine, and even without a Steam achievement list, so their saves are always protected.
        if (ReadInnoAppName(dir) is { } innoName && FindSteamAppId(dir) is { } innoApp)
            return new DetectedGame(innoName, GameSource.Offline, dir, FindMainExe(dir), SteamAppId: innoApp);

        // Unity: Foo.exe + Foo_Data\
        foreach (var data in Directory.EnumerateDirectories(dir, "*_Data"))
        {
            string baseName = Path.GetFileName(data)[..^5];
            string exe = Path.Combine(dir, baseName + ".exe");
            if (File.Exists(exe) && (File.Exists(Path.Combine(dir, "UnityPlayer.dll")) || Directory.Exists(Path.Combine(data, "Managed")) || File.Exists(Path.Combine(data, "globalgamemanagers"))))
                return new DetectedGame(PrettyName(baseName), GameSource.Standalone, dir, exe, RequireAchievements: true);
        }

        // Unreal: Engine\ + <Project>\Binaries\Win64\*-Shipping.exe
        if (Directory.Exists(Path.Combine(dir, "Engine")))
        {
            foreach (var proj in Directory.EnumerateDirectories(dir))
            {
                var bin = Path.Combine(proj, "Binaries", "Win64");
                if (!Directory.Exists(bin)) continue;
                var ship = Directory.EnumerateFiles(bin, "*-Shipping.exe").FirstOrDefault();
                if (ship is null) continue;
                var topExe = Directory.EnumerateFiles(dir, "*.exe").FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
                string name = PrettyName(Path.GetFileNameWithoutExtension(topExe ?? Path.GetFileName(dir)));
                return new DetectedGame(name, GameSource.Standalone, dir, topExe ?? ship, RequireAchievements: true);
            }
        }

        // Godot: Foo.exe + Foo.pck
        foreach (var pck in Directory.EnumerateFiles(dir, "*.pck"))
        {
            string exe = Path.ChangeExtension(pck, ".exe");
            if (File.Exists(exe))
                return new DetectedGame(PrettyName(Path.GetFileNameWithoutExtension(exe)), GameSource.Standalone, dir, exe, RequireAchievements: true);
        }

        // GameMaker: data.win next to the game's exe
        if (File.Exists(Path.Combine(dir, "data.win")) && FindMainExe(dir) is { } gmExe)
            return new DetectedGame(PrettyName(Path.GetFileNameWithoutExtension(gmExe)), GameSource.Standalone, dir, gmExe, RequireAchievements: true);

        // Any engine: a Steam emulator/app-id file sitting next to the game's exe identifies it exactly.
        if (EmulatorMarkerAppId(dir) is { } markerApp && FindMainExe(dir) is { } markerExe)
            return new DetectedGame(PrettyName(Path.GetFileNameWithoutExtension(markerExe)), GameSource.Standalone, dir, markerExe, SteamAppId: markerApp);

        return null;
    }

    /// <summary>If the folder was installed by an Inno Setup installer, returns the app name from its uninstall log header.</summary>
    public static string? ReadInnoAppName(string dir)
    {
        foreach (var dat in Directory.EnumerateFiles(dir, "unins*.dat"))
        {
            try
            {
                var fi = new FileInfo(dat);
                if (fi.Length < 448) continue;
                byte[] b = new byte[320];
                using (var fs = new FileStream(dat, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) fs.ReadExactly(b);
                string id = System.Text.Encoding.ASCII.GetString(b, 0, 64).TrimEnd('\0');
                if (!id.StartsWith("Inno Setup Uninstall Log", StringComparison.Ordinal)) continue;
                // Header: ID[64], AppId[128], AppName[128] (ANSI)
                string appName = System.Text.Encoding.Latin1.GetString(b, 192, 128).Split('\0')[0].Trim();
                string appId = System.Text.Encoding.Latin1.GetString(b, 64, 128).Split('\0')[0].Trim();
                // Strip a trailing "[…]" / "(…)" tag the installer may have added to the title.
                string name = Regex.Replace(appName.Length > 0 ? appName : appId, @"\s*[\[\(][^\]\)]*[\]\)]\s*$", "").Trim();
                return name.Length > 0 ? name : Path.GetFileName(dir);
            }
            catch { }
        }
        return null;
    }

    /// <summary>App id from emulator/app-id files directly in the folder or one level down (cheap; used while walking drives).</summary>
    private static int? EmulatorMarkerAppId(string dir)
    {
        IEnumerable<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(dir).Concat(Directory.EnumerateDirectories(dir, "steam_settings").SelectMany(Directory.EnumerateFiles));
        }
        catch { return null; }
        foreach (var f in candidates)
        {
            if (!AppIdFiles.Contains(Path.GetFileName(f))) continue;
            try
            {
                string text = File.ReadAllText(f);
                var m = f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    ? Regex.Match(text, @"^\s*(\d{2,9})")
                    : Regex.Match(text, @"(?im)^\s*(?:RealAppId|AppId|app_id)\s*=\s*(\d{2,9})");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var id) && id != 480) return id;
            }
            catch { }
        }
        return null;
    }

    private static readonly HashSet<string> AppIdFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam_appid.txt", "steam_emu.ini", "OnlineFix.ini", "cream_api.ini", "SmartSteamEmu.ini", "configs.app.ini",
    };

    /// <summary>Looks inside a game folder for a file stating its Steam app id (steam_appid.txt, emulator .ini files).</summary>
    public static int? FindSteamAppId(string dir)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 9, IgnoreInaccessible = true };
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.*", opts))
            {
                if (!AppIdFiles.Contains(Path.GetFileName(f))) continue;
                string text;
                try { text = File.ReadAllText(f); } catch { continue; }
                var m = f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    ? Regex.Match(text, @"^\s*(\d{2,9})")
                    : Regex.Match(text, @"(?im)^\s*(?:RealAppId|AppId|app_id)\s*=\s*(\d{2,9})");
                if (m.Success && int.TryParse(m.Groups[1].Value, out var id) && id != 480) return id; // 480 = Spacewar test app
            }
        }
        catch { }
        return null;
    }

    private sealed record GogInfo(string Name, string GameId, string? ExeRelative);

    private static GogInfo? ReadGogInfo(string dir)
    {
        GogInfo? best = null;
        foreach (var f in Directory.EnumerateFiles(dir, "goggame-*.info"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f));
                var r = doc.RootElement;
                string id = r.GetProperty("gameId").GetString() ?? "";
                string root = r.TryGetProperty("rootGameId", out var rg) ? rg.GetString() ?? id : id;
                string name = r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string? exe = null;
                if (r.TryGetProperty("playTasks", out var tasks))
                    foreach (var t in tasks.EnumerateArray())
                        if (t.TryGetProperty("isPrimary", out var p) && p.GetBoolean() && t.TryGetProperty("path", out var path))
                            exe = path.GetString();
                if (id == root) return new GogInfo(name, id, exe); // the base game, not a DLC
                best ??= new GogInfo(name, root, exe);
            }
            catch { }
        }
        return best;
    }

    private static string? FindMainExe(string dir) =>
        Directory.EnumerateFiles(dir, "*.exe")
            .Where(f => !Regex.IsMatch(Path.GetFileName(f), "^(unins|UnityCrashHandler|setup|vc_?redist|dxsetup)", RegexOptions.IgnoreCase))
            .OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();

    // ---------------- Steam ----------------

    private static readonly HashSet<int> SteamTools = new() { 228980, 1070560, 1391110, 1493710, 1628350, 1826330, 2180100, 2348590 };

    private static IEnumerable<DetectedGame> ScanSteam()
    {
        string? steam = SteamRoot();
        if (steam is null) yield break;
        var libs = new List<string> { steam };
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (Match m in VdfPathRx().Matches(File.ReadAllText(vdf)))
                libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));

        foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var apps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(apps)) continue;
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                string text = File.ReadAllText(acf);
                if (!int.TryParse(AcfValue(text, "appid"), out int appId) || SteamTools.Contains(appId)) continue;
                string name = AcfValue(text, "name") ?? $"Steam app {appId}";
                string installDir = Path.Combine(apps, "common", AcfValue(text, "installdir") ?? "");
                if (!Directory.Exists(installDir)) continue;
                if (Regex.IsMatch(name, "Redistributable|Proton|Steam Linux Runtime|Steamworks|SDK|Dedicated Server", RegexOptions.IgnoreCase)) continue;
                yield return new DetectedGame(name, GameSource.Steam, installDir, FindMainExe(installDir), SteamAppId: appId, StoreId: appId.ToString(), RequireAchievements: true);
            }
        }
    }

    public static string? SteamRoot()
    {
        foreach (var p in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
            if (Directory.Exists(p)) return p;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string sp && Directory.Exists(sp)) return sp.Replace('/', '\\');
        }
        catch { }
        return null;
    }

    private static string? AcfValue(string text, string key)
    {
        var m = Regex.Match(text, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    // ---------------- Epic ----------------

    private static IEnumerable<DetectedGame> ScanEpic()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*.item"))
        {
            JsonElement r;
            try { r = JsonDocument.Parse(File.ReadAllText(f)).RootElement; } catch { continue; }
            string app = r.TryGetProperty("AppName", out var a) ? a.GetString() ?? "" : "";
            if (app.StartsWith("UE_", StringComparison.OrdinalIgnoreCase)) continue; // Unreal Engine installs
            if (r.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
            {
                var list = cats.EnumerateArray().Select(c => c.GetString() ?? "").ToList();
                if (!list.Contains("games") || list.Any(c => c.StartsWith("plugins") || c.StartsWith("engines"))) continue;
            }
            string name = r.TryGetProperty("DisplayName", out var n) ? n.GetString() ?? app : app;
            string loc = r.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
            string? exe = r.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() : null;
            if (!Directory.Exists(loc)) continue;
            yield return new DetectedGame(name, GameSource.Epic, loc, exe is null ? null : Path.Combine(loc, exe), StoreId: app);
        }
    }

    // ---------------- helpers ----------------

    public static string Slug(string name)
    {
        var s = SteamCatalog.Normalize(name);
        return s.Length == 0 ? "game-" + Math.Abs(name.GetHashCode()) : s;
    }

    /// <summary>"HollowKnight" -> "Hollow Knight", "my_game" -> "My Game".</summary>
    public static string PrettyName(string raw)
    {
        var s = raw.Replace('_', ' ').Replace('-', ' ');
        s = CamelRx().Replace(s, "$1 $2");
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)] private static partial Regex VdfPathRx();
    [GeneratedRegex("([a-z])([A-Z])")] private static partial Regex CamelRx();
}

