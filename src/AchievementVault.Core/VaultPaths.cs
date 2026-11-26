namespace AchievementVault.Core;

/// <summary>Where the vault keeps its data. Everything lives under one folder you can copy anywhere.</summary>
public sealed class VaultPaths
{
    public string Root { get; }
    public string Database => Path.Combine(Root, "vault.db");
    public string SaveBackups => Path.Combine(Root, "saves");
    public string IconCache => Path.Combine(Root, "icons");
    public string Cache => Path.Combine(Root, "cache");
    public string Logs => Path.Combine(Root, "logs");
    public string SettingsFile => Path.Combine(Root, "settings.json");

    public VaultPaths(string? root = null)
    {
        Root = root ?? Environment.GetEnvironmentVariable("ACHIEVEMENT_VAULT_HOME")
               ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AchievementVault");
        foreach (var d in new[] { Root, SaveBackups, IconCache, Cache, Logs })
            Directory.CreateDirectory(d);
    }
}

public static class Log
{
    private static readonly object Gate = new();
    public static string? FilePath { get; set; }
    public static event Action<string>? Written;

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex is null ? msg : $"{msg}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {msg}";
        lock (Gate)
        {
            try { if (FilePath is not null) File.AppendAllText(FilePath, line + Environment.NewLine); } catch { }
        }
        Written?.Invoke(line);
    }
}
