using System.Text;
using AchievementVault.Core;
using AchievementVault.Core.Detection;
using AchievementVault.Core.Online;

namespace AchievementVault.Tests;

public class DetectionTests
{
    private static void FakeExe(string path) => File.WriteAllBytes(path, new byte[] { 0x4D, 0x5A, 0, 0 });

    private static void InnoLog(string path, string appName)
    {
        var b = new byte[1024];
        Encoding.ASCII.GetBytes("Inno Setup Uninstall Log (b)").CopyTo(b, 0);
        Encoding.ASCII.GetBytes(appName).CopyTo(b, 64);
        Encoding.ASCII.GetBytes(appName).CopyTo(b, 192);
        File.WriteAllBytes(path, b);
    }

    [Fact]
    public void Unity_layout_is_recognised()
    {
        using var t = new TempDir();
        var game = t.Dir("SuperGame");
        FakeExe(Path.Combine(game, "SuperGame.exe"));
        Directory.CreateDirectory(Path.Combine(game, "SuperGame_Data", "Managed"));

        var d = GameScanner.IdentifyGameFolder(game);
        Assert.NotNull(d);
        Assert.Equal("Super Game", d!.Name);
        Assert.True(d.RequireAchievements);
    }

    [Fact]
    public void Inno_install_with_app_id_file_is_an_offline_game_of_any_engine()
    {
        using var t = new TempDir();
        var game = t.Dir("Some Folder v1.2");
        FakeExe(Path.Combine(game, "game.exe"));
        FakeExe(Path.Combine(game, "unins000.exe"));
        InnoLog(Path.Combine(game, "unins000.dat"), "My Game [Edition]");
        t.File(@"Some Folder v1.2\steam_settings\steam_appid.txt", "620");

        var d = GameScanner.IdentifyGameFolder(game);
        Assert.NotNull(d);
        Assert.Equal(GameSource.Offline, d!.Source);
        Assert.Equal("My Game", d.Name);
        Assert.Equal(620, d.SteamAppId);
        Assert.False(d.RequireAchievements);
        Assert.EndsWith("game.exe", d.ExePath);
    }

    [Fact]
    public void Ordinary_folders_are_not_games()
    {
        using var t = new TempDir();
        var dir = t.Dir("Documents stuff");
        t.File(@"Documents stuff\notes.txt", "hello");
        Assert.Null(GameScanner.IdentifyGameFolder(dir));
    }

    [Theory]
    [InlineData("DREDGE", "dredge")]
    [InlineData("Diablo® IV", "diabloiv")]
    [InlineData("Tom Clancy's Rainbow Six® Siege", "tomclancysrainbowsixsiege")]
    public void Names_normalize_for_matching(string name, string expected) => Assert.Equal(expected, SteamCatalog.Normalize(name));

    [Fact]
    public void Local_achievement_files_json_and_ini_formats_are_read_and_merged()
    {
        using var t = new TempDir();
        var json = t.File(@"a\achievements.json", """
            { "ACH_A": { "earned": true, "earned_time": 1700000000 },
              "ACH_B": { "earned": false, "earned_time": 0 } }
            """);
        var ini = t.File(@"b\achievements.ini", """
            [SteamAchievements]
            Count=2
            [ACH_B]
            Achieved=1
            UnlockTime=1700000500
            [ACH_C]
            Achieved=0
            CurProgress=3
            MaxProgress=10
            """);

        var list = LocalAchievementFiles.Read(42, new[] { json, ini }).ToDictionary(a => a.ApiName);
        Assert.True(list["ACH_A"].Earned);
        Assert.True(list["ACH_B"].Earned); // earned in one file wins over unearned in another
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000500).LocalDateTime, list["ACH_B"].UnlockedAt);
        Assert.False(list["ACH_C"].Earned);
        Assert.Equal(3, list["ACH_C"].Current);
        Assert.Equal(10, list["ACH_C"].Max);
        Assert.DoesNotContain("SteamAchievements", list.Keys);
    }

    [Fact]
    public void Binary_keyvalues_parse_nested_values()
    {
        // { "cache": { "2": { "data": 5 } , "name": "x" } }
        var ms = new MemoryStream();
        void Str(string s) { ms.Write(Encoding.UTF8.GetBytes(s)); ms.WriteByte(0); }
        ms.WriteByte(0); Str("cache");
        ms.WriteByte(0); Str("2");
        ms.WriteByte(2); Str("data"); ms.Write(BitConverter.GetBytes(5));
        ms.WriteByte(8);
        ms.WriteByte(1); Str("name"); Str("x");
        ms.WriteByte(8);
        ms.WriteByte(8);

        var kv = BinaryKv.Parse(ms.ToArray());
        Assert.Equal(5, kv.Child("cache")!.Child("2")!.Child("data")!.Int);
        Assert.Equal("x", kv.Child("cache")!.Child("name")!.Str);
    }
}
