namespace AchievementVault.Core.Profiles;

/// <summary>Result for one achievement after reading a game's save files.</summary>
public sealed class AchievementState
{
    public bool Unlocked { get; set; }
    public double? Current { get; set; }
    public double? Target { get; set; }
    public string? Detail { get; set; }

    /// <summary>The save file holds no trace of this one (e.g. a one-off moment). The player ticks it manually.</summary>
    public bool NotInSave { get; set; }
}

public sealed class ProfileEvaluation
{
    public Dictionary<string, AchievementState> States { get; } = new();
    public DateTime? SaveTime { get; set; }
    public string? Summary { get; set; }   // e.g. "3 save slots read"
}

/// <summary>
/// A game profile knows how to find one game's saves and decide which achievements they prove.
/// Add a class implementing this (and register it in <see cref="ProfileRegistry"/>) to support a new game.
/// </summary>
public interface IGameProfile
{
    string Id { get; }
    string GameName { get; }

    /// <summary>Steam app id used to fetch achievement names/icons (optional; otherwise searched by name).</summary>
    int? SteamAppId { get; }

    bool Matches(GameRecord game);

    /// <summary>Save folders/files on this PC. Return empty to fall back to the generic save locator.</summary>
    IEnumerable<string> FindSavePaths(GameRecord game);

    /// <summary>Read the saves and evaluate achievements. <paramref name="alreadyUnlocked"/> lets meta-achievements ("get all others") resolve.</summary>
    ProfileEvaluation Evaluate(GameRecord game, IReadOnlySet<string> alreadyUnlocked);
}

public static class ProfileRegistry
{
    /// <summary>
    /// Folder for locally generated profile data (e.g. &lt;vault&gt;\profiles\dredge.json with names extracted from the
    /// player's own game files). When present it replaces the embedded, names-free data.
    /// </summary>
    public static string? DataOverrideDir { get; set; }

    public static IReadOnlyList<IGameProfile> All { get; } = new IGameProfile[]
    {
        new DredgeProfile(),
    };

    public static IGameProfile? ForGame(GameRecord game) =>
        (game.ProfileId is not null ? All.FirstOrDefault(p => p.Id == game.ProfileId) : null)
        ?? All.FirstOrDefault(p => p.Matches(game));

    public static IGameProfile? ById(string? id) => id is null ? null : All.FirstOrDefault(p => p.Id == id);
}
