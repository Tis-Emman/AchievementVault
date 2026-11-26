using Microsoft.Win32;

namespace AchievementVault.App;

/// <summary>Adds/removes the app from HKCU\...\Run so it starts (minimized to the tray) with Windows.</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AchievementVault";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            string exe = Environment.ProcessPath ?? "";
            if (enabled && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                key.SetValue(ValueName, $"\"{exe}\" --minimized");
            else if (!enabled)
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { Core.Log.Warn("Startup registration failed: " + ex.Message); }
    }
}
