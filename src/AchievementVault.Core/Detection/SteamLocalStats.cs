using System.Text;
using System.Text.RegularExpressions;

namespace AchievementVault.Core.Detection;

public sealed record SteamAccount(uint AccountId, string SteamId64, string PersonaName, bool MostRecent);

/// <summary>
/// Reads the Steam client's local achievement cache (Steam\appcache\stats):
///   UserGameStatsSchema_&lt;appid&gt;.bin    which stat bit is which achievement
///   UserGameStats_&lt;account&gt;_&lt;appid&gt;.bin  the account's bitfields + unlock times
/// Gives real unlock times for genuine Steam games, with no API key and no login.
/// </summary>
public static class SteamLocalStats
{
    private const ulong SteamId64Base = 76561197960265728UL;

    public static string? StatsDir()
    {
        var root = GameScanner.SteamRoot();
        if (root is null) return null;
        var d = Path.Combine(root, "appcache", "stats");
        return Directory.Exists(d) ? d : null;
    }

    public static List<SteamAccount> Accounts()
    {
        var list = new List<SteamAccount>();
        var root = GameScanner.SteamRoot();
        var vdf = root is null ? null : Path.Combine(root, "config", "loginusers.vdf");
        if (vdf is null || !File.Exists(vdf)) return list;
        var text = File.ReadAllText(vdf);
        var raw = new List<(SteamAccount acc, long ts)>();
        foreach (Match m in Regex.Matches(text, "\"(7656\\d{13})\"\\s*\\{(.*?)\\}", RegexOptions.Singleline))
        {
            string id64 = m.Groups[1].Value, body = m.Groups[2].Value;
            string persona = Regex.Match(body, "\"PersonaName\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
            bool recent = Regex.IsMatch(body, "\"MostRecent\"\\s+\"1\"", RegexOptions.IgnoreCase);
            long.TryParse(Regex.Match(body, "\"Timestamp\"\\s+\"(\\d+)\"", RegexOptions.IgnoreCase).Groups[1].Value, out long ts);
            if (ulong.TryParse(id64, out var v))
                raw.Add((new SteamAccount((uint)(v - SteamId64Base), id64, persona, recent), ts));
        }
        // Newer Steam builds don't always write MostRecent; fall back to the newest sign-in timestamp.
        if (raw.Count > 0 && !raw.Any(r => r.acc.MostRecent))
        {
            long max = raw.Max(r => r.ts);
            raw = raw.Select(r => (r.ts == max && max > 0 ? r.acc with { MostRecent = true } : r.acc, r.ts)).ToList();
        }
        list.AddRange(raw.Select(r => r.acc));
        return list;
    }

    /// <summary>(account, appId) pairs that have a stats file.</summary>
    public static IEnumerable<(uint account, int appId, string file)> StatFiles()
    {
        var dir = StatsDir();
        if (dir is null) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "UserGameStats_*_*.bin"))
        {
            var m = Regex.Match(Path.GetFileName(f), @"^UserGameStats_(\d+)_(\d+)\.bin$");
            if (m.Success && uint.TryParse(m.Groups[1].Value, out var acc) && int.TryParse(m.Groups[2].Value, out var app))
                yield return (acc, app, f);
        }
    }

    /// <summary>Unlocked achievements (api name → unlock time) for one account + game.</summary>
    public static Dictionary<string, DateTime?> ReadUnlocks(uint account, int appId)
    {
        var result = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        var dir = StatsDir();
        if (dir is null) return result;
        var schemaFile = Path.Combine(dir, $"UserGameStatsSchema_{appId}.bin");
        var userFile = Path.Combine(dir, $"UserGameStats_{account}_{appId}.bin");
        if (!File.Exists(schemaFile) || !File.Exists(userFile)) return result;

        var schema = BinaryKv.Parse(File.ReadAllBytes(schemaFile));
        var user = BinaryKv.Parse(File.ReadAllBytes(userFile));

        // schema: <appid> → stats → <statId> → bits → <bit> → name
        var stats = schema.Child(appId.ToString())?.Child("stats");
        var cache = user.Child("cache");
        if (stats is null || cache is null) return result;

        foreach (var (statId, stat) in stats.Children)
        {
            var bits = stat.Child("bits");
            var entry = cache.Child(statId);
            if (bits is null || entry is null) continue;
            long data = entry.Child("data")?.Int ?? 0;
            var times = entry.Child("AchievementTimes");
            foreach (var (bitKey, bit) in bits.Children)
            {
                if (!int.TryParse(bitKey, out int b) || b is < 0 or > 63) continue;
                if ((data & (1L << b)) == 0) continue;
                string? name = bit.Child("name")?.Str;
                if (string.IsNullOrEmpty(name)) continue;
                long t = times?.Child(bitKey)?.Int ?? 0;
                result[name] = t > 946684800 ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime : null;
            }
        }
        return result;
    }
}

/// <summary>Minimal reader for Valve's binary KeyValues format.</summary>
public sealed class BinaryKv
{
    public string? Str { get; private set; }
    public long? Int { get; private set; }
    public List<(string key, BinaryKv node)> Children { get; } = new();

    public BinaryKv? Child(string key)
    {
        foreach (var (k, n) in Children) if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return n;
        return null;
    }

    public static BinaryKv Parse(byte[] data)
    {
        int pos = 0;
        var root = new BinaryKv();
        ReadInto(root, data, ref pos);
        return root;
    }

    private static void ReadInto(BinaryKv node, byte[] d, ref int p)
    {
        while (p < d.Length)
        {
            byte type = d[p++];
            if (type is 8 or 11) return; // end of object
            string key = CString(d, ref p);
            var child = new BinaryKv();
            switch (type)
            {
                case 0: ReadInto(child, d, ref p); break;
                case 1: child.Str = CString(d, ref p); break;
                case 2: child.Int = BitConverter.ToInt32(d, p); p += 4; break;
                case 3: child.Str = BitConverter.ToSingle(d, p).ToString(System.Globalization.CultureInfo.InvariantCulture); p += 4; break;
                case 4: child.Int = BitConverter.ToInt32(d, p); p += 4; break;
                case 5: // wide string
                {
                    int start = p;
                    while (p + 1 < d.Length && (d[p] != 0 || d[p + 1] != 0)) p += 2;
                    child.Str = Encoding.Unicode.GetString(d, start, p - start);
                    p += 2;
                    break;
                }
                case 6: child.Int = BitConverter.ToInt32(d, p); p += 4; break;
                case 7: child.Int = (long)BitConverter.ToUInt64(d, p); p += 8; break;
                case 10: child.Int = BitConverter.ToInt64(d, p); p += 8; break;
                default: return; // unknown type: stop rather than misread
            }
            node.Children.Add((key, child));
        }
    }

    private static string CString(byte[] d, ref int p)
    {
        int start = p;
        while (p < d.Length && d[p] != 0) p++;
        var s = Encoding.UTF8.GetString(d, start, p - start);
        p++;
        return s;
    }
}
