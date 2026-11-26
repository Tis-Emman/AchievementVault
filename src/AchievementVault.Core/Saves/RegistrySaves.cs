using System.Diagnostics;
using Microsoft.Win32;

namespace AchievementVault.Core.Saves;

/// <summary>
/// Some games keep saves/settings in the registry (e.g. Unity's PlayerPrefs under HKCU\Software\&lt;Company&gt;\&lt;Product&gt;).
/// They appear in a game's save list as "reg:HKEY_CURRENT_USER\…". Only the current user's hive is handled
/// (no admin rights needed, and that's where games keep player data).
/// </summary>
public static class RegistrySaves
{
    public const string Prefix = "reg:";
    private const string Hkcu = "HKEY_CURRENT_USER";

    public static bool IsRegistry(string savePath) => savePath.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Normalizes "HKEY_CURRENT_USER/SOFTWARE/X" (manifest style) to "reg:HKEY_CURRENT_USER\SOFTWARE\X"; null if not HKCU.</summary>
    public static string? Normalize(string key)
    {
        key = key.Replace('/', '\\').Trim().TrimEnd('\\');
        if (key.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase)) key = Hkcu + key[4..];
        if (!key.StartsWith(Hkcu + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        return Prefix + key;
    }

    private static string SubKey(string savePath) => savePath[(Prefix.Length + Hkcu.Length + 1)..];

    public static bool Exists(string savePath)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(SubKey(savePath));
            return k is not null;
        }
        catch { return false; }
    }

    /// <summary>Unity games: HKCU\Software\&lt;company&gt;\&lt;product&gt; from &lt;Game&gt;_Data\app.info.</summary>
    public static string? UnityPlayerPrefsKey(string installPath)
    {
        try
        {
            foreach (var data in Directory.EnumerateDirectories(installPath, "*_Data"))
            {
                var info = Path.Combine(data, "app.info");
                if (!File.Exists(info)) continue;
                var lines = File.ReadAllLines(info);
                if (lines.Length < 2 || lines[0].Trim().Length == 0 || lines[1].Trim().Length == 0) continue;
                var key = Normalize($@"{Hkcu}\Software\{lines[0].Trim()}\{lines[1].Trim()}");
                if (key is not null && Exists(key)) return key;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Exports the key (and its subkeys) to a .reg file. Returns false if the key doesn't exist.</summary>
    public static bool Export(string savePath, string regFile)
    {
        if (!Exists(savePath)) return false;
        return RunReg($"export \"{savePath[Prefix.Length..]}\" \"{regFile}\" /y") && File.Exists(regFile);
    }

    public static bool Import(string regFile) => RunReg($"import \"{regFile}\"");

    private static bool RunReg(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch (Exception ex) { Log.Warn("reg.exe failed: " + ex.Message); return false; }
    }
}
