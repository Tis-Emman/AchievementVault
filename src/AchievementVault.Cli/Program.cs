using AchievementVault.Core;
using AchievementVault.Core.Saves;

// Achievement Vault command line. Handy for testing and scripting.
//   vault scan                 scan for games, fetch achievements, read saves, back up
//   vault list                 games and completion
//   vault show <game>          achievements for one game (id or part of the name)
//   vault timeline [n]         most recent unlocks
//   vault backups <game>       save backups
//   vault restore <game> [n]   restore backup #n (1 = newest)
//   vault identify <folder>    what the scanner makes of a folder
//   vault steam-accounts       Steam accounts on this PC and their cached achievements
//   vault dump-save <file>     decode a .NET BinaryFormatter save (dev tool)

string cmd = args.Length > 0 ? args[0] : "help";
switch (cmd)
{
    case "restore":
    {
        // vault restore <game> [n]   restores backup #n (1 = newest, as listed by "vault backups")
        using var engine = new VaultEngine();
        var g = Find(engine, args.ElementAtOrDefault(1));
        if (g is null) return;
        var list = engine.Db.GetBackups(g.Id);
        int n = int.TryParse(args.ElementAtOrDefault(2), out var x) ? x : 1;
        if (n < 1 || n > list.Count) { Console.WriteLine($"No backup #{n} ({list.Count} available)"); return; }
        engine.Backups.Restore(g, list[n - 1]);
        Console.WriteLine($"Restored {g.Name} from {list[n - 1].CreatedAt:g} {list[n - 1].Note}");
        return;
    }
    case "identify":
    {
        // What would the scanner make of this folder?
        var d = AchievementVault.Core.Detection.GameScanner.IdentifyGameFolder(args[1]);
        Console.WriteLine(d is null ? "not a game" : $"{d.Name} | source={d.Source} | steamAppId={d.SteamAppId} | exe={d.ExePath} | requireAchievements={d.RequireAchievements}");
        return;
    }
    case "steam-accounts":
    {
        // Lists Steam accounts on this PC and how many achievements each has in the local cache.
        var files = AchievementVault.Core.Detection.SteamLocalStats.StatFiles().ToList();
        foreach (var a in AchievementVault.Core.Detection.SteamLocalStats.Accounts())
        {
            int games = 0, ach = 0;
            foreach (var f in files.Where(f => f.account == a.AccountId))
            {
                int n = AchievementVault.Core.Detection.SteamLocalStats.ReadUnlocks(a.AccountId, f.appId).Count;
                if (n > 0) { games++; ach += n; }
            }
            Console.WriteLine($"{a.AccountId,-12} last-signed-in={a.MostRecent,-5} games-with-unlocks={games} achievements={ach}");
        }
        return;
    }
    case "dump-save":
        DumpSave(args[1]);
        return;
    case "scan":
    {
        using var engine = new VaultEngine();
        engine.Status += s => Console.WriteLine("  " + s);
        engine.Unlocked += e => Console.WriteLine($"  🏆 {e.Game.Name}: {e.Achievement.Name}");
        engine.BulkImported += e => Console.WriteLine($"  📥 {e.Game.Name}: imported {e.Count} achievements");
        await engine.FullScanAsync();
        PrintList(engine);
        return;
    }
    case "list":
    {
        using var engine = new VaultEngine();
        PrintList(engine);
        return;
    }
    case "show":
    {
        using var engine = new VaultEngine();
        var g = Find(engine, args.ElementAtOrDefault(1));
        if (g is null) return;
        var views = engine.Db.GetAchievementViews(g.Id);
        Console.WriteLine($"{g.Name}  [{views.Count(v => v.IsUnlocked)}/{views.Count}]  installed={g.Installed}  saves={string.Join("; ", g.SavePaths)}");
        foreach (var v in views.OrderByDescending(v => v.IsUnlocked).ThenBy(v => v.Def.Sort))
        {
            string mark = v.IsUnlocked ? "✔" : " ";
            string prog = v.Progress is { Target: > 0 } p && !v.IsUnlocked ? $"  [{p.Current:0.#}/{p.Target:0.#}]" : "";
            string when = v.Unlock is { } u ? $"  ({u.UnlockedAt:yyyy-MM-dd HH:mm}, {u.Source})" : "";
            Console.WriteLine($" {mark} {v.Def.Name,-28}{prog}{when}");
            if (!v.IsUnlocked && v.Progress?.Detail is { Length: > 0 } d) Console.WriteLine($"      {Trim(d, 150)}");
        }
        return;
    }
    case "timeline":
    {
        using var engine = new VaultEngine();
        int n = int.TryParse(args.ElementAtOrDefault(1), out var x) ? x : 20;
        var games = engine.Db.GetGames(true).ToDictionary(g => g.Id);
        var defs = games.Keys.SelectMany(engine.Db.GetAchievementDefs).ToDictionary(d => (d.GameId, d.ApiName));
        foreach (var u in engine.Db.GetUnlocks().Take(n))
            Console.WriteLine($"{u.UnlockedAt:yyyy-MM-dd HH:mm}  {games[u.GameId].Name,-20} {defs.GetValueOrDefault((u.GameId, u.ApiName))?.Name ?? u.ApiName}");
        return;
    }
    case "backups":
    {
        using var engine = new VaultEngine();
        var g = Find(engine, args.ElementAtOrDefault(1));
        if (g is null) return;
        foreach (var b in engine.Db.GetBackups(g.Id))
            Console.WriteLine($"{b.CreatedAt:yyyy-MM-dd HH:mm:ss}  {b.FileCount} files  {b.TotalBytes / 1024} KB  {b.Note}  {b.Folder}");
        return;
    }
    default:
        Console.WriteLine("Commands: scan | list | show <game> | timeline [n] | backups <game> | restore <game> [n] | identify <folder> | steam-accounts | dump-save <file>");
        return;
}

static void PrintList(VaultEngine engine)
{
    Console.WriteLine();
    foreach (var s in engine.Db.GetSummaries().OrderByDescending(s => s.Game.LastPlayedAt))
        Console.WriteLine($"{s.Game.Name,-30} {s.Unlocked,3}/{s.Total,-3} {s.Percent,5:0}%  {(s.Game.Installed ? "installed" : "uninstalled"),-11} {s.Game.Source,-10} decoder={(s.Game.ProfileId ?? "-"),-7} saves={s.Game.SavePaths.Count}");
}

static GameRecord? Find(VaultEngine engine, string? q)
{
    var games = engine.Db.GetGames(true);
    var g = games.FirstOrDefault(x => x.Id == q) ?? games.FirstOrDefault(x => q is not null && x.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
    if (g is null) Console.WriteLine("Game not found. Try: vault list");
    return g;
}

static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";

static void DumpSave(string path)
{
    if (NrbfReader.ReadFile(path) is not Dictionary<string, object?> d) return;
    foreach (var (k, v) in d)
    {
        string desc = v switch
        {
            Dictionary<string, object?> dd => $"dict[{dd.Count}] e.g. {string.Join(", ", dd.Take(4).Select(x => x.Key + "=" + Short(x.Value)))}",
            List<object?> l => $"list[{l.Count}] e.g. {string.Join(", ", l.Take(4).Select(Short))}",
            _ => Short(v),
        };
        Console.WriteLine($"{k}: {desc}");
    }

    static string Short(object? v) => v switch
    {
        null => "null",
        Dictionary<string, object?> d => "{" + string.Join(",", d.Take(6).Select(x => x.Key + ":" + (x.Value is Dictionary<string, object?> or List<object?> ? "…" : x.Value))) + "}",
        List<object?> l => $"[{l.Count}]",
        _ => v.ToString() ?? "",
    };
}



