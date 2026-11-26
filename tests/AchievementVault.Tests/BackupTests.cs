using System.Text.Json;
using AchievementVault.Core;
using AchievementVault.Core.Saves;
using Microsoft.Win32;

namespace AchievementVault.Tests;

public class BackupTests
{
    private static (VaultDb db, SaveBackupService svc) NewVault(TempDir t)
    {
        var paths = new VaultPaths(Path.Combine(t.Path, "vault"));
        var db = new VaultDb(paths.Database);
        return (db, new SaveBackupService(paths, db));
    }

    private static GameRecord Game(VaultDb db, params string[] savePaths)
    {
        var g = new GameRecord { Id = "g", Name = "Test Game", AddedAt = DateTime.Now, SavePathsJson = JsonSerializer.Serialize(savePaths) };
        db.UpsertGame(g);
        return g;
    }

    [Fact]
    public void Backup_skips_unchanged_saves_and_restore_brings_back_old_content_with_a_safety_copy()
    {
        using var t = new TempDir();
        var (db, svc) = NewVault(t);
        var save = t.File(@"saves\slot1\save.dat", "version-1");
        var game = Game(db, Path.Combine(t.Path, "saves"));

        var first = svc.BackupIfChanged(game, 10);
        var unchanged = svc.BackupIfChanged(game, 10);
        File.WriteAllText(save, "version-2");
        var second = svc.BackupIfChanged(game, 10);

        Assert.NotNull(first);
        Assert.Null(unchanged);
        Assert.NotNull(second);

        svc.Restore(game, first!);
        Assert.Equal("version-1", File.ReadAllText(save));

        var all = db.GetBackups(game.Id);
        Assert.Equal(3, all.Count);
        Assert.StartsWith("Automatic safety copy", all[0].Note);
        Assert.Equal("version-2", File.ReadAllText(Path.Combine(all[0].Folder, "0", "slot1", "save.dat")));
    }

    [Fact]
    public void Prune_respects_size_budget_but_keeps_newest_and_safety_copies()
    {
        using var t = new TempDir();
        var (db, svc) = NewVault(t);
        var save = t.File(@"saves\big.dat", new string('x', 4000));
        var game = Game(db, Path.Combine(t.Path, "saves"));

        svc.BackupIfChanged(game, 100, maxBytes: long.MaxValue, note: "Safety copy before uninstall");
        for (int i = 0; i < 5; i++)
        {
            File.WriteAllText(save, new string((char)('a' + i), 4000));
            svc.BackupIfChanged(game, 100, maxBytes: 9000); // room for about two backups
        }

        var all = db.GetBackups(game.Id);
        Assert.Contains(all, b => b.Note?.Contains("Safety copy") == true);
        Assert.True(all.Where(b => b.Note is null).Sum(b => b.TotalBytes) <= 9000);
        Assert.Equal(new string('e', 4000), File.ReadAllText(Path.Combine(all[0].Folder, "0", "big.dat")));
    }

    [Fact]
    public void Registry_keys_are_backed_up_and_restored()
    {
        const string sub = @"Software\AchievementVaultTests\Game";
        using var t = new TempDir();
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(sub)) { k.SetValue("progress", "level-1"); }
            var (db, svc) = NewVault(t);
            var game = Game(db, RegistrySaves.Prefix + @"HKEY_CURRENT_USER\" + sub);

            var first = svc.BackupIfChanged(game, 10);
            Assert.NotNull(first);
            Assert.Null(svc.BackupIfChanged(game, 10));

            using (var k = Registry.CurrentUser.OpenSubKey(sub, true)!) k.SetValue("progress", "level-9");
            Assert.NotNull(svc.BackupIfChanged(game, 10));

            svc.Restore(game, first!);
            using var r = Registry.CurrentUser.OpenSubKey(sub)!;
            Assert.Equal("level-1", r.GetValue("progress"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\AchievementVaultTests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Registry_paths_are_normalized_and_only_current_user_is_accepted()
    {
        Assert.Equal(@"reg:HKEY_CURRENT_USER\SOFTWARE\Studio\Game", RegistrySaves.Normalize("HKEY_CURRENT_USER/SOFTWARE/Studio/Game"));
        Assert.Equal(@"reg:HKEY_CURRENT_USER\Software\X", RegistrySaves.Normalize(@"HKCU\Software\X\"));
        Assert.Null(RegistrySaves.Normalize(@"HKEY_LOCAL_MACHINE\SOFTWARE\X"));
    }
}
