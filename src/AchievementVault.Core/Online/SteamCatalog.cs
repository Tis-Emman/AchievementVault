using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AchievementVault.Core.Online;

/// <summary>
/// Fetches achievement definitions from Steam's public endpoints (no API key, no account).
/// Steam lists achievements for most PC games, including ones bought on GOG/Epic or installed standalone,
/// so it is the universal source for names, descriptions, icons and hidden flags.
/// </summary>
public sealed partial class SteamCatalog
{
    private static readonly HttpClient Http = CreateClient();
    private readonly VaultPaths _paths;

    public SteamCatalog(VaultPaths paths) => _paths = paths;

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementVault/1.0");
        return h;
    }

    public const string IconBase = "https://shared.akamai.steamstatic.com/community_assets/images/apps";
    public const string OldIconBase = "https://cdn.akamai.steamstatic.com/steamcommunity/public/images/apps";

    public static string HeaderImage(int appId) => $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg";

    /// <summary>The store's own header URL (newer games use a hashed path).</summary>
    public async Task<string?> GetHeaderImageAsync(int appId, CancellationToken ct = default)
    {
        var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&filters=basic";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        if (doc.RootElement.TryGetProperty(appId.ToString(), out var e) && e.TryGetProperty("data", out var data) && data.TryGetProperty("header_image", out var h))
            return h.GetString();
        return null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Missing = new();

    /// <summary>Find the Steam app id for a game name. Prefers an exact (normalized) title match.</summary>
    public async Task<int?> FindAppIdAsync(string gameName, CancellationToken ct = default)
    {
        string term = Uri.EscapeDataString(CleanName(gameName));
        var url = $"https://store.steampowered.com/api/storesearch/?term={term}&cc=us&l=english";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
            return null;

        string want = Normalize(gameName);
        int? first = null;
        foreach (var it in items.EnumerateArray())
        {
            if (it.TryGetProperty("type", out var type) && type.GetString() != "app") continue;
            int id = it.GetProperty("id").GetInt32();
            first ??= id;
            if (Normalize(it.GetProperty("name").GetString() ?? "") == want) return id;
        }
        // Only accept a fuzzy result when it clearly starts with the same words.
        var top = items[0];
        string topName = Normalize(top.GetProperty("name").GetString() ?? "");
        return topName.StartsWith(want, StringComparison.Ordinal) || want.StartsWith(topName, StringComparison.Ordinal) ? first : null;
    }

    /// <summary>Game title for a Steam app id (public store API).</summary>
    public async Task<string?> GetAppNameAsync(int appId, CancellationToken ct = default)
    {
        var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&filters=basic&l=english";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
        if (doc.RootElement.TryGetProperty(appId.ToString(), out var e) && e.TryGetProperty("success", out var ok) && ok.GetBoolean()
            && e.TryGetProperty("data", out var data) && data.TryGetProperty("name", out var name))
            return name.GetString();
        return null;
    }

    public async Task<List<AchievementDef>> GetAchievementsAsync(string gameId, int appId, CancellationToken ct = default)
    {
        var url = $"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appId}&language=english";
        var resp = await Http.GetFromJsonAsync<JsonElement>(url, ct);
        var list = new List<AchievementDef>();
        if (!resp.TryGetProperty("response", out var r) || !r.TryGetProperty("achievements", out var arr))
            return list;

        int i = 0;
        foreach (var a in arr.EnumerateArray())
        {
            string? icon = a.TryGetProperty("icon", out var ic) && ic.GetString() is { Length: > 0 } i1 ? i1 : null;
            string? gray = a.TryGetProperty("icon_gray", out var ig) && ig.GetString() is { Length: > 0 } i2 ? i2 : null;
            double? pct = a.TryGetProperty("player_percent_unlocked", out var pp) && double.TryParse(pp.GetString(),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
            list.Add(new AchievementDef
            {
                GameId = gameId,
                ApiName = a.GetProperty("internal_name").GetString() ?? $"ACH_{i}",
                Name = a.TryGetProperty("localized_name", out var n) ? n.GetString() ?? "" : "",
                Description = a.TryGetProperty("localized_desc", out var ds) ? ds.GetString() ?? "" : "",
                Hidden = a.TryGetProperty("hidden", out var h) && h.GetBoolean(),
                IconUrl = icon is null ? null : $"{IconBase}/{appId}/{icon}",
                IconGrayUrl = gray is null ? null : $"{IconBase}/{appId}/{gray}",
                GlobalPercent = pct,
                Sort = i++,
            });
        }
        return list;
    }

    /// <summary>Downloads an image once into the local cache and returns the local path (or null).</summary>
    public async Task<string?> CacheImageAsync(string? url, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(url)) return null;
        string name = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..16]
                      + Path.GetExtension(new Uri(url).AbsolutePath);
        string local = Path.Combine(_paths.IconCache, name);
        if (File.Exists(local)) return local;
        if (Missing.TryGetValue(url, out var when) && DateTime.Now - when < TimeSpan.FromHours(12)) return null;
        try
        {
            var bytes = await Http.GetByteArrayAsync(url, ct);
            await File.WriteAllBytesAsync(local, bytes, ct);
            return local;
        }
        catch (Exception ex)
        {
            Missing[url] = DateTime.Now;
            Log.Warn($"Image download failed {url}: {ex.Message}");
            return null;
        }
    }

    public string? CachedImagePath(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        string name = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..16]
                      + Path.GetExtension(new Uri(url).AbsolutePath);
        string local = Path.Combine(_paths.IconCache, name);
        return File.Exists(local) ? local : null;
    }

    public static string CleanName(string name) => TrademarkRx().Replace(name, "").Trim();

    public static string Normalize(string name) =>
        NonAlnumRx().Replace(CleanName(name).ToLowerInvariant().Replace("&", "and"), "");

    [GeneratedRegex("[â„¢Â®Â©]")] private static partial Regex TrademarkRx();
    [GeneratedRegex("[^a-z0-9]")] private static partial Regex NonAlnumRx();
}

