using System.Diagnostics;
using AchievementVault.Core;
using AchievementVault.Core.Saves;

namespace AchievementVault.Tests;

/// <summary>
/// Starts harmless copies of cmd.exe named like uninstallers and checks the guard links them to the right game.
/// </summary>
public class UninstallGuardTests
{
    private static GameRecord? WaitForHit(IReadOnlyList<GameRecord> games, string exe, string args)
    {
        GameRecord? hit = null;
        using var done = new ManualResetEventSlim();
        using var guard = new UninstallGuard(() => games, (g, _) => { hit = g; done.Set(); });
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!;
        done.Wait(TimeSpan.FromSeconds(8));
        try { p.Kill(true); } catch { }
        return hit;
    }

    [Fact]
    public void Detects_uninstaller_running_from_the_game_folder()
    {
        using var t = new TempDir();
        var gameDir = t.Dir("Game");
        var unins = Path.Combine(gameDir, "unins000.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), unins);
        var game = new GameRecord { Id = "g", Name = "Game", InstallPath = gameDir, Installed = true };

        var hit = WaitForHit(new[] { game }, unins, "/c ping -n 6 127.0.0.1 >nul");
        Assert.Equal("g", hit?.Id);
    }

    [Fact]
    public void Detects_inno_second_phase_copy_running_from_temp()
    {
        using var t = new TempDir();
        var gameDir = t.Dir("Game2");
        var tmp = Path.Combine(t.Path, "_iu14D2N.tmp");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), tmp);
        var game = new GameRecord { Id = "g2", Name = "Game 2", InstallPath = gameDir, Installed = true };

        var hit = WaitForHit(new[] { game }, tmp, $"/c ping -n 6 127.0.0.1 >nul & rem /SECONDPHASE=\"{gameDir}\\unins000.exe\"");
        Assert.Equal("g2", hit?.Id);
    }

    [Fact]
    public void Ignores_uninstallers_of_unknown_programs()
    {
        using var t = new TempDir();
        var other = t.Dir("SomeApp");
        var unins = Path.Combine(other, "unins000.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), unins);
        var game = new GameRecord { Id = "g", Name = "Game", InstallPath = t.Dir("Game"), Installed = true };

        Assert.Null(WaitForHit(new[] { game }, unins, "/c ping -n 4 127.0.0.1 >nul"));
    }
}
