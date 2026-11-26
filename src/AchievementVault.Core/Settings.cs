using System.Text.Json;

namespace AchievementVault.Core;

public sealed class VaultSettings
{
    /// <summary>Folders scanned for standalone / GOG games (searched up to 3 levels deep).</summary>
    public List<string> ScanFolders { get; set; } = DefaultScanFolders();

    /// <summary>Games added by hand (path to the game's .exe).</summary>
    public List<string> ManualGames { get; set; } = new();

    public bool ScanSteam { get; set; } = true;

    /// <summary>Steam accounts (32-bit account ids) whose achievements are imported. Empty = the account last signed in.</summary>
    public List<uint> SteamAccountIds { get; set; } = new();
    public bool ScanEpic { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public bool ShowUnlockPopups { get; set; } = true;
    public bool BackupSaves { get; set; } = true;
    public int KeepBackupsPerGame { get; set; } = 200;

    /// <summary>Disk budget per game. Oldest backups are pruned beyond this (the newest is always kept).</summary>
    public int MaxBackupMBPerGame { get; set; } = 2048;
    public int RescanMinutes { get; set; } = 15;

    /// <summary>Bumped when new default scan folders are introduced, so existing settings get them too.</summary>
    public int? SettingsVersion { get; set; }
    private const int CurrentVersion = 2;

    /// <summary>Places people often install downloaded games. (C:\Users is otherwise skipped when scanning drive roots.)</summary>
    public static IEnumerable<string> UserGameFolders()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var p in new[]
        {
            Path.Combine(home, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(home, "Games"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Games"),
        })
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) yield return p;
    }

    public static List<string> DefaultScanFolders()
    {
        var list = new List<string>(UserGameFolders());
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            list.Add(drive.RootDirectory.FullName);
            foreach (var sub in new[] { "Games", "GOG Games", "Program Files\\GOG Galaxy\\Games", "Program Files (x86)\\GOG Galaxy\\Games" })
            {
                var p = Path.Combine(drive.RootDirectory.FullName, sub);
                if (Directory.Exists(p)) list.Add(p);
            }
        }
        foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (!string.IsNullOrEmpty(pf) && Directory.Exists(pf)) list.Add(pf);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static VaultSettings Load(VaultPaths paths)
    {
        try
        {
            if (File.Exists(paths.SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<VaultSettings>(File.ReadAllText(paths.SettingsFile)) ?? new();
                if ((loaded.SettingsVersion ?? 1) < CurrentVersion)
                {
                    foreach (var f in UserGameFolders())
                        if (!loaded.ScanFolders.Contains(f, StringComparer.OrdinalIgnoreCase)) loaded.ScanFolders.Insert(0, f);
                    loaded.SettingsVersion = CurrentVersion;
                    loaded.Save(paths);
                }
                return loaded;
            }
        }
        catch (Exception ex) { Log.Warn("Settings unreadable, using defaults: " + ex.Message); }
        var s = new VaultSettings { SettingsVersion = CurrentVersion };
        s.Save(paths);
        return s;
    }

    public void Save(VaultPaths paths) => File.WriteAllText(paths.SettingsFile, JsonSerializer.Serialize(this, Json));
}

