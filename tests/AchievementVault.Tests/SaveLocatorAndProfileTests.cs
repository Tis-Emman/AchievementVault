using AchievementVault.Core;
using AchievementVault.Core.Profiles;
using AchievementVault.Core.Saves;

namespace AchievementVault.Tests;

public class SaveLocatorAndProfileTests
{
    [Fact]
    public void Manifest_lookup_resolves_install_relative_saves_to_their_folder()
    {
        using var t = new TempDir();
        var paths = new VaultPaths(Path.Combine(t.Path, "vault"));
        File.WriteAllText(Path.Combine(paths.Cache, "ludusavi-manifest.yaml"), """
            Other Game:
              files:
                <base>/nothing:
                  tags:
                    - save
            My Test Game:
              files:
                "<base>/SaveData/*.sav":
                  tags:
                    - save
                <base>/settings.cfg:
                  tags:
                    - config
              registry:
                HKEY_LOCAL_MACHINE/SOFTWARE/Ignored:
                  tags:
                    - save
              steam:
                id: 12345
            """);
        var install = t.Dir("install");
        t.File(@"install\SaveData\slot1.sav", "a");
        t.File(@"install\SaveData\slot2.sav", "b");
        t.File(@"install\settings.cfg", "c");

        var locator = new SaveLocator(paths);
        var rules = locator.Lookup(new[] { ("g", "My Test Game", (int?)null) });
        Assert.True(rules.ContainsKey("g"));

        var resolved = SaveLocator.Resolve(rules["g"], install);
        Assert.Equal(new[] { Path.Combine(install, "SaveData") }, resolved); // folder, not files; config and HKLM skipped
    }

    [Fact]
    public void Manifest_lookup_matches_by_steam_id_when_names_differ()
    {
        using var t = new TempDir();
        var paths = new VaultPaths(Path.Combine(t.Path, "vault"));
        File.WriteAllText(Path.Combine(paths.Cache, "ludusavi-manifest.yaml"), """
            Official Title Of The Game:
              files:
                <base>/save.dat:
                  tags:
                    - save
              steam:
                id: 777
            """);
        var rules = new SaveLocator(paths).Lookup(new[] { ("g", "Folder Name", (int?)777) });
        Assert.True(rules.ContainsKey("g"));
    }

    [Fact]
    public void Dredge_profile_covers_all_60_achievements_with_the_embedded_ids_only_data()
    {
        ProfileRegistry.DataOverrideDir = null;
        using var t = new TempDir();
        var emptySaves = t.Dir("saves"); // never fall back to a real DREDGE install on the test machine
        var profile = new DredgeProfile();
        var game = new GameRecord { Id = "dredge", Name = "DREDGE", SavePathsJson = System.Text.Json.JsonSerializer.Serialize(new[] { emptySaves }) };
        Assert.True(profile.Matches(game));

        var eval = profile.Evaluate(game, new HashSet<string>());
        Assert.Equal(60, eval.States.Count);
        Assert.Equal(8, eval.States.Values.Count(s => s.NotInSave));
        Assert.DoesNotContain(eval.States.Values, s => s.Unlocked);
    }
}
