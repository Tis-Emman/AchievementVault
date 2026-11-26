using System.Text.Json;
using System.Text.Json.Serialization;
using AchievementVault.Core.Online;
using AchievementVault.Core.Saves;

namespace AchievementVault.Core.Profiles;

/// <summary>
/// DREDGE (Black Salt Games). Rules come from the game's own AchievementData assets and AchievementManager
/// code (extracted into Profiles/Data/dredge.json by tools/profile-extractors/dredge). Saves are .NET
/// BinaryFormatter files read with <see cref="NrbfReader"/>. Every save slot is read; an achievement counts
/// if any slot proves it.
/// </summary>
public sealed class DredgeProfile : IGameProfile
{
    public string Id => "dredge";
    public string GameName => "DREDGE";
    public int? SteamAppId => 1562430;

    private const int InventoryGrid = 1;
    private const int SubEngine = 2, SubRod = 4, SubLight = 128;
    private const int EntBase = 0, EntDlc1 = 3, EntDlc2 = 4;

    private static readonly Lazy<DredgeData> Data = new(LoadData);

    /// <summary>One-off moments the game never writes to the save (it reports them straight to Steam/GOG).</summary>
    private static readonly Dictionary<string, string> NotInSave = new()
    {
        ["ABILITY_FOGHORN"] = "Triggered the moment you hear the foghorn echo.",
        ["ABILITY_BAIT"] = "Triggered the moment mixed bait attracts 3 species to one spot.",
        ["ABILITY_HASTE"] = "Triggered while the Haste burn meter stays above 50% for 10 seconds.",
        ["ABILITY_MANIFEST"] = "Triggered by one long Manifest teleport.",
        ["ABILITY_ATROPHY"] = "Triggered by using Atrophy far from the Disturbed Water.",
        ["DLC_4_12"] = "Triggered by evading the Gleaming Goliath's lunge inside an Ooze spill.",
        ["FULL_CARGO"] = "Triggered the moment your cargo hold is completely full.",
        ["FULL_EQUIPMENT"] = "Triggered the moment every equipment slot is filled.",
    };

    public bool Matches(GameRecord game) =>
        SteamCatalog.Normalize(game.Name) == "dredge"
        || (game.ExePath is not null && Path.GetFileName(game.ExePath).Equals("DREDGE.exe", StringComparison.OrdinalIgnoreCase))
        || game.SteamAppId == SteamAppId;

    private static string SaveRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Black Salt Games", "DREDGE");

    public IEnumerable<string> FindSavePaths(GameRecord game)
    {
        if (!Directory.Exists(SaveRoot)) yield break;
        // gog_galaxy\saves, eos\saves, steam\<id>\saves, or plain saves\ depending on the store build.
        foreach (var dir in Directory.EnumerateDirectories(SaveRoot, "saves", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
            yield return dir;
    }

    private IEnumerable<string> SaveFiles(GameRecord game)
    {
        var dirs = game.SavePaths.Count > 0 ? game.SavePaths : FindSavePaths(game).ToList();
        foreach (var d in dirs.Where(Directory.Exists))
            foreach (var f in Directory.EnumerateFiles(d, "dredge-save*.bin"))
                yield return f;
    }

    public ProfileEvaluation Evaluate(GameRecord game, IReadOnlySet<string> alreadyUnlocked)
    {
        var eval = new ProfileEvaluation();
        var slots = new List<object?>();
        foreach (var file in SaveFiles(game))
        {
            try
            {
                slots.Add(NrbfReader.ReadFile(file));
                var t = File.GetLastWriteTime(file);
                if (eval.SaveTime is null || t > eval.SaveTime) eval.SaveTime = t;
            }
            catch (Exception ex) { Log.Warn($"DREDGE: could not read {Path.GetFileName(file)}: {ex.Message}"); }
        }
        eval.Summary = $"{slots.Count} save slot(s) read";
        var data = Data.Value;

        foreach (var (id, conds) in data.Achievements)
        {
            if (NotInSave.TryGetValue(id, out var why))
            {
                eval.States[id] = new AchievementState { NotInSave = true, Detail = why + " The save file doesn't record this, so tick it yourself when you earn it." };
                continue;
            }
            AchievementState? best = null;
            foreach (var slot in slots)
            {
                var s = EvaluateOne(id, conds, slot, data, alreadyUnlocked);
                if (best is null || Better(s, best)) best = s;
            }
            eval.States[id] = best ?? new AchievementState();
        }
        return eval;
    }

    private static bool Better(AchievementState a, AchievementState b)
    {
        if (a.Unlocked != b.Unlocked) return a.Unlocked;
        double ra = a.Target is > 0 ? (a.Current ?? 0) / a.Target.Value : 0;
        double rb = b.Target is > 0 ? (b.Current ?? 0) / b.Target.Value : 0;
        return ra > rb;
    }

    // ------------------------------------------------------------------

    private AchievementState EvaluateOne(string id, List<Condition> conds, object? save, DredgeData data, IReadOnlySet<string> unlocked)
    {
        // Achievements whose logic lives in AchievementManager code rather than in data.
        switch (id)
        {
            case "CATCH_ALL_REGULAR_FISH": return CaughtAll(save, data.Fish.Where(f => !f.Aberration && f.Ent.Contains(EntBase)));
            case "CATCH_ALL_ABERRATIONS": return CaughtAll(save, data.Fish.Where(f => f.Aberration && f.Ent.Contains(EntBase)));
            case "DLC_3_1": return CaughtAll(save, data.Fish.Where(f => !f.Aberration && f.Ent.Contains(EntDlc1)));
            case "DLC_3_2": return CaughtAll(save, data.Fish.Where(f => f.Aberration && f.Ent.Contains(EntDlc1) && !f.Ent.Contains(EntDlc2)));
            case "DLC_4_1": return CaughtAll(save, data.Fish.Where(f => !f.Aberration && f.Ent.Contains(EntDlc2)));
            case "DLC_4_2": return CaughtAll(save, data.Fish.Where(f => f.Aberration && f.Ent.Contains(EntDlc2) && !f.HiddenUntilCaught && f.Parent is not null));
            case "DLC_3_8": return Flag(Caught(save, "colossal-squid") > 0, "Catch the Colossal Squid.");
            case "DLC_4_9":
            {
                var exotics = data.Fish.Where(f => f.Aberration && f.HiddenUntilCaught).ToList();
                return Flag(exotics.Any(f => Caught(save, f.Id) > 0), "Exotic aberrations: " + string.Join(", ", exotics.Select(f => f.Name)));
            }
            case "DLC_3_7": return CountInInventory(save, i => i.Contains("ice-block"), 5, "ice blocks in your cargo");
            case "DLC_4_11": return CountInInventory(save, i => i == "dark-splash", 5, "Dark Splashes in your cargo");
            case "ENDING":
                return Flag(save.StringSet("visitedNodes").Overlaps(new[] { "Finale_BadRegular", "Finale_BadRevealed" }), "Reach the ending by handing over the relics.");
            case "ENDING_ALT":
                return Flag(save.StringSet("visitedNodes").Contains("Finale_Good"), "Reach the other ending.");
        }

        if (conds.Count == 0) return new AchievementState();
        var parts = conds.Select(c => EvaluateCondition(c, save, data, unlocked)).ToList();
        if (parts.Count == 1) return parts[0];
        return new AchievementState
        {
            Unlocked = parts.All(p => p.Unlocked),
            Current = parts.Count(p => p.Unlocked), Target = parts.Count,
            Detail = string.Join(" · ", parts.Where(p => !p.Unlocked && p.Detail is not null).Select(p => p.Detail)),
        };
    }

    private AchievementState EvaluateCondition(Condition c, object? save, DredgeData data, IReadOnlySet<string> unlocked)
    {
        switch (c.Type)
        {
            case "IntCondition":
            {
                double v = save.Dict("intVariables").GetValueOrDefault(c.Key ?? "").Num();
                return Numeric(v, c.Target, c.EvaluationMode);
            }
            case "DecimalCondition":
            {
                double v = save.Dict("decimalVariables").GetValueOrDefault(c.Key ?? "").Num();
                return Numeric(v, c.Target, c.EvaluationMode, money: true);
            }
            case "FloatCondition":
            {
                double v = save.Dict("floatVariables").GetValueOrDefault(c.Key ?? "").Num();
                return Numeric(v, c.Target, c.EvaluationMode);
            }
            case "BoolCondition":
            {
                var vars = save.Dict("boolVariables");
                var keys = c.Keys ?? new();
                var missing = keys.Where(k => vars.GetValueOrDefault(k).Bool() != c.State).ToList();
                return Set(keys.Count - missing.Count, keys.Count, missing.Select(PrettyKey));
            }
            case "QuestCompleteCondition":
            {
                var quests = save.Dict("questEntries");
                var qs = c.Quests ?? new();
                var missing = qs.Where(q => quests.GetValueOrDefault(q).Get("state").Num() != 3).ToList();
                return Set(qs.Count - missing.Count, qs.Count, missing.Select(q => data.QuestNames.GetValueOrDefault(q, q)), "Quests left: ");
            }
            case "QuestStepCompleteCondition":
            {
                var done = save.Dict("questEntries").Values.SelectMany(q => q.StringSet("completedStepIds")).ToHashSet();
                var steps = c.QuestSteps ?? new();
                var missing = steps.Where(s => !done.Contains(s)).ToList();
                return Set(steps.Count - missing.Count, steps.Count, missing);
            }
            case "UpgradeOwnedCondition":
            {
                var owned = save.StringSet("upgradeIdsOwned");
                var ups = c.Upgrades ?? new();
                var missing = ups.Where(u => !owned.Contains(u)).ToList();
                return Set(ups.Count - missing.Count, ups.Count, missing.Select(PrettyKey));
            }
            case "ResearchCompleteCondition":
            {
                var done = save.StringSet("itemIdsResearched");
                var items = c.Items ?? new();
                var missing = items.Where(i => !done.Contains(i)).ToList();
                return Set(items.Count - missing.Count, items.Count, missing.Select(i => data.ResearchNames.GetValueOrDefault(i, i)), "Still to research: ");
            }
            case "NodeVisitedCondition":
            {
                var visited = save.StringSet("visitedNodes");
                var nodes = c.NodeNames ?? new();
                var missing = nodes.Where(n => !visited.Contains(n)).ToList();
                return Set(nodes.Count - missing.Count, nodes.Count, missing.Select(n => Words(n.Replace("_Complete", ""))), "Unsolved: ");
            }
            case "AbilityOwnedCondition":
            {
                var owned = save.StringSet("unlockedAbilities");
                var abs = c.Abilities ?? new();
                var missing = abs.Where(a => !owned.Contains(a.ToLowerInvariant())).ToList();
                return Set(abs.Count - missing.Count, abs.Count, missing.Select(PrettyKey), "Not upgraded yet: ");
            }
            case "AchievementEarnedCondition":
            {
                var req = c.Achievements ?? new();
                int have = req.Count(unlocked.Contains);
                return new AchievementState { Unlocked = have == req.Count, Current = have, Target = req.Count, Detail = $"{req.Count - have} base-game achievement(s) still needed" };
            }
            case "EngineSpeedCondition": return EquipmentSum(save, data, SubEngine, e => e.Speed, c.Target, "kn");
            case "FishingSpeedCondition": return EquipmentSum(save, data, SubRod, e => e.Fishing, c.Target, "%");
            case "LightStrengthCondition": return EquipmentSum(save, data, SubLight, e => e.Lumens, c.Target, "lm");
        }
        return new AchievementState { Detail = "Unknown condition " + c.Type };
    }

    // ---------------- helpers ----------------

    private static int Caught(object? save, string fishId) => (int)save.Dict("caughtFishCounts").GetValueOrDefault(fishId).Num();

    private static AchievementState CaughtAll(object? save, IEnumerable<FishInfo> fish)
    {
        var list = fish.ToList();
        var missing = list.Where(f => Caught(save, f.Id) <= 0).ToList();
        return Set(list.Count - missing.Count, list.Count, missing.Select(f => f.Name), "Not caught yet: ");
    }

    private static AchievementState CountInInventory(object? save, Func<string, bool> match, int target, string what)
    {
        int n = InventoryItems(save).Count(i => match(i.Id));
        return new AchievementState { Unlocked = n >= target, Current = n, Target = target, Detail = $"{n}/{target} {what} at the last save" };
    }

    private record struct InvItem(string Id, bool Damaged);

    private static IEnumerable<InvItem> InventoryItems(object? save)
    {
        var grid = save.Dict("grids").GetValueOrDefault(InventoryGrid.ToString());
        foreach (var it in grid.List("spatialItems"))
            if (it.Get("id") is string id)
                yield return new InvItem(id, it.Get("isOnDamagedCell").Bool());
    }

    private static AchievementState EquipmentSum(object? save, DredgeData data, int subtype, Func<EquipInfo, double> stat, double target, string unit)
    {
        double total = 0;
        foreach (var it in InventoryItems(save))
            if (!it.Damaged && data.Equipment.TryGetValue(it.Id, out var e) && e.Sub == subtype)
                total += stat(e);
        double shownTotal = unit == "%" ? total * 100 : total, shownTarget = unit == "%" ? target * 100 : target;
        return new AchievementState
        {
            Unlocked = total >= target - 1e-4,
            Current = Math.Round(shownTotal, 1), Target = shownTarget,
            Detail = $"Equipped at last save: {shownTotal:0.#}{unit} of {shownTarget:0.#}{unit}",
        };
    }

    private static AchievementState Numeric(double v, double target, int mode, bool money = false)
    {
        // NumericalEvaluationMode: GTE, GT, LTE, LT, EQUAL
        bool ok = mode switch { 1 => v > target, 2 => v <= target, 3 => v < target, 4 => Math.Abs(v - target) < 1e-9, _ => v >= target };
        return new AchievementState
        {
            Unlocked = ok, Current = Math.Round(v, 2), Target = target,
            Detail = money ? $"${v:#,0} of ${target:#,0}" : $"{v:#,0} / {target:#,0}",
        };
    }

    private static AchievementState Set(int have, int total, IEnumerable<string> missing, string prefix = "Missing: ")
    {
        var m = missing.ToList();
        return new AchievementState
        {
            Unlocked = total > 0 && have >= total,
            Current = have, Target = total,
            Detail = m.Count == 0 ? null : prefix + string.Join(", ", m.Take(25)) + (m.Count > 25 ? $" (+{m.Count - 25} more)" : ""),
        };
    }

    private static AchievementState Flag(bool ok, string hint) =>
        new() { Unlocked = ok, Current = ok ? 1 : 0, Target = 1, Detail = ok ? null : hint };

    private static readonly Dictionary<string, string> Regions = new()
    {
        ["ds"] = "Devil's Spine", ["gc"] = "Gale Cliffs", ["sb"] = "Stellar Basin", ["ts"] = "Twisted Strand",
    };

    private static string PrettyKey(string key)
    {
        if (key.StartsWith("has-visited-dock-dock.", StringComparison.Ordinal))
        {
            var dock = key["has-visited-dock-dock.".Length..];
            var m = System.Text.RegularExpressions.Regex.Match(dock, "^(.*)-(ds|gc|sb|ts)$");
            if (m.Success) return $"{Words(m.Groups[1].Value)} ({Regions[m.Groups[2].Value]})";
            return dock == "ds-temple" ? "Temple (Devil's Spine)" : Words(dock);
        }
        return Words(key.Replace("spied-", ""));
    }

    private static string Words(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, "([a-z])([A-Z])", "$1 $2").Replace('-', ' ').Replace('_', ' ').Replace('.', ' ');
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    /// <summary>Some DLC fish have no English name in the game files ("X Aberration 1", "???").</summary>
    private static string FishName(FishInfo f)
    {
        if (string.IsNullOrWhiteSpace(f.Name)) // IDs-only data: "anchovy-ab-1" -> "aberrated Anchovy"
        {
            var ab = System.Text.RegularExpressions.Regex.Match(f.Id, @"^(.*)-ab-\d+$");
            return ab.Success ? $"aberrated {Words(ab.Groups[1].Value)}" : Words(f.Id);
        }
        var m = System.Text.RegularExpressions.Regex.Match(f.Name, @"^(.*) Aberration \d+$");
        if (m.Success) return $"aberrated {m.Groups[1].Value}";
        if (f.Name.Trim('?').Length == 0) return Words(System.Text.RegularExpressions.Regex.Replace(f.Id, @"-ab-\d+$", "")) + (f.Aberration ? " (aberration)" : "");
        return f.Name;
    }

    private static readonly Dictionary<string, string> RelicQuests = new()
    {
        ["Quest_RelicSub1"] = "Deliver the Key", ["Quest_RelicSub2"] = "Surrender the Music Box",
        ["Quest_RelicSub3"] = "Entrust the Ring", ["Quest_RelicSub4"] = "Relinquish the Necklace",
        ["Quest_RelicSub5"] = "Give up the Pocket Watch",
    };

    // ---------------- data ----------------

    private static DredgeData LoadData()
    {
        // Prefer a locally generated file (has the game's own English names); fall back to the embedded IDs-only data.
        var local = ProfileRegistry.DataOverrideDir is { } dir ? Path.Combine(dir, "dredge.json") : null;
        using Stream s = local is not null && File.Exists(local)
            ? File.OpenRead(local)
            : typeof(DredgeProfile).Assembly.GetManifestResourceStream("AchievementVault.Core.Profiles.Data.dredge.json")
              ?? throw new InvalidOperationException("dredge.json resource missing");
        var data = JsonSerializer.Deserialize<DredgeData>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        foreach (var f in data.Fish) f.Name = FishName(f);
        foreach (var q in data.Achievements.Values.SelectMany(c => c).SelectMany(c => c.Quests ?? new()))
            if (!data.QuestNames.ContainsKey(q)) data.QuestNames[q] = Words(q.Replace("Quest_", ""));
        foreach (var r in data.Achievements.Values.SelectMany(c => c).SelectMany(c => c.Items ?? new()))
            if (!data.ResearchNames.ContainsKey(r)) data.ResearchNames[r] = Words(System.Text.RegularExpressions.Regex.Replace(r, @"(\D)(\d)", "$1 $2"));
        foreach (var (q, n) in RelicQuests) data.QuestNames[q] = n;
        return data;
    }

    private sealed class DredgeData
    {
        public Dictionary<string, List<Condition>> Achievements { get; set; } = new();
        public List<FishInfo> Fish { get; set; } = new();
        public Dictionary<string, EquipInfo> Equipment { get; set; } = new();
        public Dictionary<string, string> QuestNames { get; set; } = new();
        public Dictionary<string, string> ResearchNames { get; set; } = new();
    }

    private sealed class Condition
    {
        public string Type { get; set; } = "";
        public string? Key { get; set; }
        public double Target { get; set; }
        public int EvaluationMode { get; set; }
        public List<string>? Keys { get; set; }
        public bool State { get; set; }
        public List<string>? Quests { get; set; }
        public List<string>? QuestSteps { get; set; }
        public List<string>? Upgrades { get; set; }
        public List<string>? Items { get; set; }
        public List<string>? NodeNames { get; set; }
        public List<string>? Abilities { get; set; }
        public List<string>? Achievements { get; set; }
    }

    private sealed class FishInfo
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Aberration { get; set; }
        public List<int> Ent { get; set; } = new();
        public bool HiddenUntilCaught { get; set; }
        public string? Parent { get; set; }
    }

    private sealed class EquipInfo
    {
        public int Sub { get; set; }
        public double Speed { get; set; }
        public double Lumens { get; set; }
        public double Fishing { get; set; }
        public string? Name { get; set; }
    }
}
