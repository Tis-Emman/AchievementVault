# Achievement Vault

A personal, offline-first achievement and save-game vault for Windows.

Achievement Vault finds the games on your PC and records every achievement you earn, with its date. It also
keeps versioned backups of your save files. **All of it stays after you uninstall a game.** Reinstall a year
later and your history is still there, with your saves one click away.

![Library](docs/screenshots/library.png)

| Unlock history | Timeline |
|---|---|
| ![Unlocked](docs/screenshots/unlocked.png) | ![Timeline](docs/screenshots/timeline.png) |

## Features

- **Finds your games** in Steam and Epic libraries, GOG offline installs, other installer-based installs, and
  Unity / Unreal / Godot / GameMaker games anywhere in your scan folders. You can also add any `.exe` by hand.
- **Records achievements with real unlock times** from several sources (below), and shows pop-ups as you earn them.
- **Shows progress on locked achievements** where a save decoder exists, e.g. *36 / 67 fish caught — missing:
  Anchovy, Barreleye, …*
- **Backs up saves** every time a game saves, with versioning, a per-game size budget, and one-click restore.
  Registry-based saves (Unity PlayerPrefs and others) are included.
- **Uninstall protection.** When a game's uninstaller starts, the vault takes a safety copy of its saves before
  anything is deleted. This matters for games that keep saves inside their install folder.
- **Welcome back.** Reinstalling a game offers to restore its saves.
- Runs quietly in the tray and starts with Windows. Everything is stored locally in one folder.

## Where unlocks come from

| Source | Covers | Unlock time |
|---|---|---|
| **Save decoders** (game profiles) | Games with a profile; currently **DREDGE** (all 60 achievements incl. DLC) | First save that proves it |
| **Steam client cache** (`Steam\appcache\stats`) | Steam games, for the Steam accounts you choose in Settings | Exact |
| **Local achievement files** | Offline builds using a Steam API emulator (Goldberg-compatible `achievements.json` and common `achievements.ini` layouts) | Exact |
| **Manual** | Anything else: click *Mark as earned* | When you click |

Achievement names, descriptions, icons, rarity and hidden flags come from Steam's public
`IPlayerService/GetGameAchievements` endpoint (no API key needed). Note that this endpoint is public but
undocumented, so Valve could change it. Game art comes from the Steam CDN.

## Install

**Download:** grab the latest `AchievementVault-*-win-x64.zip` from
[Releases](../../releases), unzip it anywhere, and run `AchievementVault.exe`. It requires the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

**Updates:** the app checks this repository's latest release once a day and shows an *Update* button when a
newer version exists. The download is verified against the release's SHA-256 checksum, then the app restarts
into the new version. Your vault data is never touched. You can turn this off in Settings.

**Build from source** (needs the .NET 10 SDK):

```
dotnet build
dotnet test
dotnet run --project src/AchievementVault.App
```

App switches: `--minimized` (start in the tray), `--no-scan` (show the vault without scanning),
`--game <id>`, `--page Library|Timeline|Settings`, `--filter All|Unlocked|Locked`.

## How it works

**Detection.** Scan folders (default: Downloads, Desktop, `~\Games`, every drive root, Program Files) are searched
3 levels deep every 15 minutes:
- GOG `goggame-*.info`
- Unity (`X.exe` + `X_Data`), Unreal (`Engine` + `*-Shipping.exe`), Godot (`X.exe` + `X.pck`), GameMaker (`data.win`)
- any folder whose exe sits next to a `steam_appid.txt` or Steam emulator settings file
- installer-based installs (Inno Setup `unins000.dat`) that include a Steam app id file

A Steam app id found in the folder gives an exact match. Otherwise the game is matched by name.

**Save locations** come from the game's profile, or from the community
[Ludusavi manifest](https://github.com/mtkennerly/ludusavi-manifest) (save locations for tens of thousands of
games, downloaded weekly). The vault also adds emulator data folders for the game's app id and `SaveGames`-style
folders inside the install folder. It never backs up folders that contain `.exe`/`.dll` files.

**Backups** live in `saves\<game>\<timestamp>\` with a `backup.json` that records where each piece came from.
Retention: the newest 200 backups, plus one per day for older ones, within 2 GB per game (both configurable).
Safety copies made before an uninstall or restore are never pruned.

**Uninstall protection.** The vault watches for uninstallers started from a known game's folder: `unins000.exe`,
Inno Setup's `%TEMP%\_iuXXXX.tmp /SECONDPHASE=…` copy, NSIS `Au_.exe`, and `uninstall*.exe`. Inno Setup
uninstallers remove the whole install folder but leave AppData and Documents alone. They also ask
"Are you sure?" first, which gives the vault time to snapshot the saves.

## Your data

Everything lives in `Documents\AchievementVault\` (override with the `ACHIEVEMENT_VAULT_HOME` environment variable):

| Path | Contents |
|---|---|
| `vault.db` | SQLite: games, achievement definitions, unlocks, progress, backup index |
| `saves\` | versioned save backups |
| `profiles\` | optional locally generated profile data (see DREDGE below) |
| `icons\`, `cache\` | artwork and the save-location manifest |
| `settings.json`, `logs\` | settings and logs |

Copy that folder to keep your history across PC reinstalls. The app only talks to Steam's public store and CDN
endpoints and GitHub (for the manifest). It never sends your library or any account data anywhere.

## Command line

```
vault scan                  scan, fetch achievement lists, read saves, back up
vault list                  games and completion
vault show <game>           achievements for one game
vault timeline [n]          most recent unlocks
vault backups <game>        save backups
vault restore <game> [n]    restore backup #n (1 = newest)
vault identify <folder>     what the scanner makes of a folder
vault steam-accounts        Steam accounts on this PC and their cached achievements
vault dump-save <file>      print the structure of a .NET BinaryFormatter save (dev tool)
```

## Project layout

```
src/AchievementVault.Core     engine: detection, Steam catalog, save decoders, backups, SQLite
src/AchievementVault.App      WPF desktop app, tray icon, pop-ups
src/AchievementVault.Cli      command line
tests/AchievementVault.Tests  xUnit tests (backups, registry, detection, manifest, uninstall guard, DREDGE)
tools/profile-extractors      dev-time scripts that read achievement rules from a game you own
```

## Adding a save decoder for a game

1. **Find the save format.** Many Unity games use .NET BinaryFormatter. `vault dump-save <file>` prints the
   structure safely: `NrbfReader` parses the bytes without loading any game code.
2. **Find the achievement rules.** For Unity/Mono games, decompile `<Game>_Data\Managed\Assembly-CSharp.dll`
   (e.g. with `ilspycmd`) and look for the achievement manager. Rules stored in assets can be read with UnityPy;
   `tools/profile-extractors/dredge` is a worked example.
3. **Implement `IGameProfile`** (see `Profiles/DredgeProfile.cs`). `Matches` recognises the game,
   `FindSavePaths` returns save folders, and `Evaluate` returns unlocked state, progress and a hint per achievement,
   keyed by the Steam API name.
4. **Register it** in `ProfileRegistry.All`.

Achievements that a save can't prove (one-off moments reported straight to the platform) should return
`NotInSave = true`. The UI then offers *Mark as earned* for them.

### DREDGE

- Rules come from the game's own `AchievementManager` and `AchievementData` assets, so they match the in-game logic.
- The repository ships IDs and rule values only. Owners can generate English names from their own install with
  `tools/profile-extractors/dredge`.
- 8 achievements are one-off moments the game never writes to the save, such as Perfect Packing and
  From the Fog. Tick them yourself.
- Speed and light achievements use the sum of equipped gear at the last save. That's a lower bound, so they never
  unlock early.

## Disclaimer

Achievement Vault is an independent project. It is not affiliated with or endorsed by Valve, Epic Games, GOG, or any
game publisher. It only reads files already on your PC and public store data. It does not modify games, bypass any
protection, or unlock achievements on any platform. Game names, artwork and achievement data belong to their
respective owners.

## License

[MIT](LICENSE)
