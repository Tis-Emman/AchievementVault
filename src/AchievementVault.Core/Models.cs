namespace AchievementVault.Core;

public enum GameSource { Standalone, Gog, Steam, Epic, Manual, Offline }

/// <summary>A game the vault knows about. Kept forever, even after uninstall.</summary>
public sealed class GameRecord
{
    public string Id { get; set; } = "";            // stable slug, e.g. "dredge"
    public string Name { get; set; } = "";
    public GameSource Source { get; set; }
    public string? InstallPath { get; set; }
    public string? ExePath { get; set; }
    public int? SteamAppId { get; set; }           // used to fetch achievement definitions
    public string? StoreId { get; set; }           // GOG / Epic product id
    public string? ProfileId { get; set; }         // decoder profile, e.g. "dredge"
    public string? SavePathsJson { get; set; }     // JSON array of save folders/files
    public bool Installed { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public DateTime? LastPlayedAt { get; set; }    // last time a save changed
    public string? HeaderImageUrl { get; set; }

    public IReadOnlyList<string> SavePaths =>
        string.IsNullOrEmpty(SavePathsJson) ? Array.Empty<string>()
        : System.Text.Json.JsonSerializer.Deserialize<List<string>>(SavePathsJson) ?? new();
}

public sealed class AchievementDef
{
    public string GameId { get; set; } = "";
    public string ApiName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Hidden { get; set; }
    public string? IconUrl { get; set; }
    public string? IconGrayUrl { get; set; }
    public double? GlobalPercent { get; set; }
    public int Sort { get; set; }
}

public enum UnlockSource { SaveDecoder, Manual, Platform, LocalFile }

public sealed class UnlockRecord
{
    public string GameId { get; set; } = "";
    public string ApiName { get; set; } = "";
    public DateTime UnlockedAt { get; set; }
    public UnlockSource Source { get; set; }
}

public sealed class ProgressRecord
{
    public string GameId { get; set; } = "";
    public string ApiName { get; set; } = "";
    public double Current { get; set; }
    public double Target { get; set; }
    public string? Detail { get; set; }   // e.g. "Missing: Gnashing Pike, Lantern Fish"
}

public sealed class SaveBackupRecord
{
    public long Id { get; set; }
    public string GameId { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string Folder { get; set; } = "";
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public string Hash { get; set; } = "";
    public string? Note { get; set; }
}

/// <summary>A row for the UI: definition + unlock + progress joined.</summary>
public sealed class AchievementView
{
    public required AchievementDef Def { get; init; }
    public UnlockRecord? Unlock { get; init; }
    public ProgressRecord? Progress { get; init; }
    public bool IsUnlocked => Unlock is not null;
}

public sealed class GameSummary
{
    public required GameRecord Game { get; init; }
    public int Total { get; init; }
    public int Unlocked { get; init; }
    public DateTime? LastUnlock { get; init; }
    public double Percent => Total == 0 ? 0 : 100.0 * Unlocked / Total;
}
