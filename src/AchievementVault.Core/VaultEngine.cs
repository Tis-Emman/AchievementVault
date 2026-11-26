using System.Collections.Concurrent;
using System.Text.Json;
using AchievementVault.Core.Detection;
using AchievementVault.Core.Online;
using AchievementVault.Core.Profiles;
using AchievementVault.Core.Saves;

namespace AchievementVault.Core;

public sealed record UnlockEvent(GameRecord Game, AchievementDef Achievement, UnlockRecord Unlock);
public sealed record BulkImportEvent(GameRecord Game, int Count);

/// <summary>
/// The background brain: scans for games, fetches achievement lists, watches save folders,
/// backs saves up and records unlocks. UI-agnostic; the WPF app and the CLI both drive it.
/// </summary>
public sealed class VaultEngine : IDisposable
{
    public VaultPaths Paths { get; }
    public VaultDb Db { get; }
    public VaultSettings Settings { get; private set; }
    public SteamCatalog Catalog { get; }
    public SaveLocator Locator { get; }
    public SaveBackupService Backups { get; }

    public event Action<UnlockEvent>? Unlocked;
    public event Action<BulkImportEvent>? BulkImported;
    public event Action? LibraryChanged;
    public event Action<string>? Status;
    /// <summary>A game that had been uninstalled is installed again (offer to restore saves).</summary>
    public event Action<GameRecord>? Reinstalled;
    /// <summary>An uninstaller was caught starting; the backup (or null if no saves were found) was taken.</summary>
    public event Action<GameRecord, SaveBackupRecord?>? UninstallProtected;

    private UninstallGuard? _guard;
    private readonly ConcurrentDictionary<string, DateTime> _guardedAt = new();

    private readonly ConcurrentDictionary<string, List<FileSystemWatcher>> _watchers = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounce = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private Timer? _rescanTimer;

    public VaultEngine(VaultPaths? paths = null)
    {
        Paths = paths ?? new VaultPaths();
        Log.FilePath = Path.Combine(Paths.Logs, $"vault-{DateTime.Now:yyyyMM}.log");
        ProfileRegistry.DataOverrideDir = Path.Combine(Paths.Root, "profiles");
        Db = new VaultDb(Paths.Database);
        Settings = VaultSettings.Load(Paths);
        Catalog = new SteamCatalog(Paths);
        Locator = new SaveLocator(Paths);
        Backups = new SaveBackupService(Paths, Db);
    }

    public void UpdateSettings(VaultSettings s)
    {
        Settings = s;
        s.Save(Paths);
        StartRescanTimer();
    }

    private long MaxBackupBytes => Math.Max(1, Settings.MaxBackupMBPerGame) * 1024L * 1024L;

    private void Say(string msg) { Log.Info(msg); Status?.Invoke(msg); }

    /// <summary>Start watching: full scan now, then periodic rescans and live save watching.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        _guard ??= new UninstallGuard(() => Db.GetGames(includeHidden: true).Where(g => g.Installed).ToList(), OnUninstallerStarted);
        await FullScanAsync(ct);
        StartRescanTimer();
    }

    private void StartRescanTimer()
    {
        _rescanTimer?.Dispose();
        var every = TimeSpan.FromMinutes(Math.Max(1, Settings.RescanMinutes));
        _rescanTimer = new Timer(_ => _ = FullScanAsync(), null, every, every);
    }

    // ------------------------------------------------------------------ scanning

    public async Task FullScanAsync(CancellationToken ct = default)
    {
        if (!await _scanGate.WaitAsync(0, ct)) return; // a scan is already running
        try
        {
            Say("Scanning for gamesâ€¦");
            var detected = await Task.Run(() => GameScanner.Scan(Settings, ct), ct);
            var known = Db.GetGames(includeHidden: true).ToDictionary(g => g.Id);
            var seen = new HashSet<string>();

            foreach (var d in detected)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var id = await RegisterAsync(d, known, ct);
                    if (id is not null) seen.Add(id);
                }
                catch (Exception ex) { Log.Error($"Could not register {d.Name}", ex); }
            }

            // Games whose install folder disappeared are kept, just marked uninstalled.
            foreach (var g in Db.GetGames(includeHidden: true))
            {
                if (seen.Contains(g.Id)) continue;
                bool stillThere = g.InstallPath is not null && Directory.Exists(g.InstallPath);
                if (g.Installed && !stillThere)
                {
                    Db.MarkInstalled(g.Id, false);
                    Say($"{g.Name} was uninstalled. Its achievements and save backups stay in the vault.");
                }
            }

            await ImportLocalAchievementFilesAsync(ct);
            WatchLocalAchievementRoots();
            if (Settings.ScanSteam) await ImportSteamStatsAsync(ct);
            await RefreshSavePathsAsync(ct);
            foreach (var g in Db.GetGames(includeHidden: true).Where(g => g.SavePaths.Count > 0))
            {
                Watch(g);
                await ProcessGameAsync(g.Id, ct);
            }
            Db.SetMeta("last_scan", DateTime.Now.ToString("o"));
            _ = Task.Run(async () =>
            {
                foreach (var g in Db.GetGames(includeHidden: true))
                    await CacheIconsAsync(g, Db.GetAchievementDefs(g.Id));
            });
            Say($"Scan finished. {Db.GetGames().Count} game(s) in the vault.");
            LibraryChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Scan failed", ex); Status?.Invoke("Scan failed: " + ex.Message); }
        finally { _scanGate.Release(); }
    }

    /// <summary>Add or update a detected game. Returns its id, or null if it was skipped.</summary>
    private async Task<string?> RegisterAsync(DetectedGame d, Dictionary<string, GameRecord> known, CancellationToken ct)
    {
        // When the folder names an exact Steam app id, trust it over the folder name
        // (install folders are often named oddly, e.g. "Game.v1.2-Build123").
        if (d.SteamAppId is { } fileAppId)
        {
            var byApp = known.Values.FirstOrDefault(g => g.SteamAppId == fileAppId);
            if (byApp is not null) d = d with { Name = byApp.Name };
            else
            {
                try { if (await Catalog.GetAppNameAsync(fileAppId, ct) is { } steamName) d = d with { Name = steamName }; }
                catch (Exception ex) { Log.Warn($"App name lookup {fileAppId}: {ex.Message}"); }
            }
        }

        string id = GameScanner.Slug(d.Name);
        known.TryGetValue(id, out var existing);

        var probe = new GameRecord { Id = id, Name = d.Name, ExePath = d.ExePath, SteamAppId = d.SteamAppId ?? existing?.SteamAppId };
        var profile = ProfileRegistry.ForGame(probe);
        int? appId = probe.SteamAppId ?? profile?.SteamAppId;

        bool needsDefs = existing is null || Db.GetAchievementDefs(id).Count == 0 || StaleDefs(id);
        List<AchievementDef>? defs = null;
        if (needsDefs)
        {
            try
            {
                appId ??= await Catalog.FindAppIdAsync(d.Name, ct);
                if (appId is not null) defs = await Catalog.GetAchievementsAsync(id, appId.Value, ct);
            }
            catch (Exception ex) { Log.Warn($"Achievement lookup failed for {d.Name}: {ex.Message}"); }

            // Heuristic finds (Unity/Unreal folders, Steam tools) are only kept when they really have achievements.
            if (existing is null && d.RequireAchievements && profile is null && (defs is null || defs.Count == 0))
                return null;
        }

        var rec = new GameRecord
        {
            Id = id, Name = profile?.GameName ?? d.Name, Source = d.Source, InstallPath = d.InstallPath, ExePath = d.ExePath,
            SteamAppId = appId, StoreId = d.StoreId, ProfileId = profile?.Id, Installed = true,
            AddedAt = existing?.AddedAt ?? DateTime.Now, LastSeenAt = DateTime.Now,
            HeaderImageUrl = existing?.SteamAppId == appId && existing?.HeaderImageUrl is not null ? existing.HeaderImageUrl
                           : appId is null ? null : SteamCatalog.HeaderImage(appId.Value),
        };
        Db.UpsertGame(rec);
        if (existing is null) Say($"Found {rec.Name}" + (profile is not null ? " (save decoder available)" : ""));
        else if (!existing.Installed && existing.InstallPath is null)
            Say($"Found {rec.Name} (its achievement history was already in the vault)");
        else if (!existing.Installed)
        {
            Say($"{rec.Name} is installed again. Welcome back!");
            if (Db.GetBackups(id).Count > 0) Reinstalled?.Invoke(rec);
        }

        if (defs is { Count: > 0 })
        {
            Db.ReplaceAchievementDefs(id, defs);
            Db.SetMeta("defs_" + id, DateTime.Now.ToString("o"));
            _ = CacheIconsAsync(rec, defs);
        }
        return id;
    }

    private bool StaleDefs(string gameId) =>
        !DateTime.TryParse(Db.GetMeta("defs_" + gameId), out var t) || DateTime.Now - t > TimeSpan.FromDays(14);

    private async Task CacheIconsAsync(GameRecord g, List<AchievementDef> defs)
    {
        try
        {
            int fetched = 0;
            // Newer games use a hashed header path; ask the store for the real one if the default is missing.
            if (g.SteamAppId is { } app && g.HeaderImageUrl is not null && Catalog.CachedImagePath(g.HeaderImageUrl) is null
                && await Catalog.CacheImageAsync(g.HeaderImageUrl) is null)
            {
                try
                {
                    var real = await Catalog.GetHeaderImageAsync(app);
                    if (real is not null && real != g.HeaderImageUrl && await Catalog.CacheImageAsync(real) is not null)
                    {
                        g.HeaderImageUrl = real;
                        Db.SetHeaderImage(g.Id, real);
                        fetched++;
                    }
                }
                catch (Exception ex) { Log.Warn($"Header lookup for {g.Name}: {ex.Message}"); }
            }
            foreach (var url in defs.SelectMany(d => new[] { d.IconUrl, d.IconGrayUrl }).Prepend(g.HeaderImageUrl))
            {
                if (url is null || Catalog.CachedImagePath(url) is not null) continue;
                if (await Catalog.CacheImageAsync(url) is not null) fetched++;
            }
            if (fetched > 0) LibraryChanged?.Invoke();
        }
        catch (Exception ex) { Log.Warn("Icon caching: " + ex.Message); }
    }

    /// <summary>
    /// Work out save locations for every game, recomputed each scan:
    /// the game profile (if any) or the community manifest, plus emulator data folders for the game's
    /// Steam app id (offline builds using a Steam API emulator often keep the real saves there, e.g. GSE Saves\&lt;appid&gt;\remote).
    /// </summary>
    private async Task RefreshSavePathsAsync(CancellationToken ct)
    {
        var games = Db.GetGames(includeHidden: true);
        var baseline = new Dictionary<string, List<string>>();
        var needManifest = new List<GameRecord>();
        foreach (var g in games)
        {
            var fromProfile = ProfileRegistry.ForGame(g)?.FindSavePaths(g).ToList();
            if (fromProfile is { Count: > 0 }) baseline[g.Id] = fromProfile;
            else needManifest.Add(g);
        }

        if (needManifest.Count > 0)
        {
            await Locator.EnsureManifestAsync(ct);
            var found = await Task.Run(() => Locator.Lookup(needManifest.Select(g => (g.Id, g.Name, g.SteamAppId))), ct);
            foreach (var g in needManifest)
                baseline[g.Id] = found.TryGetValue(g.Id, out var rules) ? SaveLocator.Resolve(rules, g.InstallPath) : new List<string>();
        }

        foreach (var g in games)
        {
            var paths = baseline.GetValueOrDefault(g.Id) ?? new List<string>();
            if (g.Installed && g.InstallPath is not null)
            {
                foreach (var inFolder in await Task.Run(() => LocalAchievementFiles.SaveFoldersInGameFolder(g.InstallPath), ct))
                    if (!paths.Contains(inFolder, StringComparer.OrdinalIgnoreCase)) paths.Add(inFolder);
                // Unity games keep PlayerPrefs (often progress, sometimes the whole save) in the registry.
                if (RegistrySaves.UnityPlayerPrefsKey(g.InstallPath) is { } prefs && !paths.Contains(prefs, StringComparer.OrdinalIgnoreCase))
                    paths.Add(prefs);
            }
            if (g.SteamAppId is { } app)
                foreach (var extra in await Task.Run(() => LocalAchievementFiles.EmulatorFolders(app, g.Installed ? g.InstallPath : null), ct))
                    if (!paths.Any(p => extra.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(p, extra, StringComparison.OrdinalIgnoreCase)))
                        paths.Add(extra);
            // Keep previously known locations that still exist (e.g. found while the game was installed).
            foreach (var old in g.SavePaths)
                if ((Directory.Exists(old) || File.Exists(old)) && !paths.Contains(old, StringComparer.OrdinalIgnoreCase))
                    paths.Add(old);
            paths = paths.Where(p => !paths.Any(o => !ReferenceEquals(o, p) && p.StartsWith(o.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
            if (paths.Count > 0) SetSavePaths(g, paths);
        }
    }

    private void SetSavePaths(GameRecord g, List<string> paths)
    {
        var json = JsonSerializer.Serialize(paths);
        if (json == g.SavePathsJson) return;
        Db.SetSavePaths(g.Id, json);
        Log.Info($"Save location for {g.Name}: {string.Join("; ", paths)}");
    }

    // ------------------------------------------------------------------ local achievement files

    private readonly SemaphoreSlim _localGate = new(1, 1);

    /// <summary>
    /// Imports achievements from local achievement files (see <see cref="LocalAchievementFiles"/>).
    /// Games found only this way are added too, so history survives even for games that are no longer installed.
    /// </summary>
    public async Task ImportLocalAchievementFilesAsync(CancellationToken ct = default)
    {
        await _localGate.WaitAsync(ct);
        try
        {
            var files = await Task.Run(LocalAchievementFiles.FindFiles, ct);
            var games = Db.GetGames(includeHidden: true);
            // Also achievement files kept inside installed games' own folders.
            foreach (var g in games.Where(g => g.Installed && g.SteamAppId is not null && g.InstallPath is not null))
            {
                var inFolder = await Task.Run(() => LocalAchievementFiles.FindInGameFolder(g.InstallPath!), ct);
                if (inFolder.Count == 0) continue;
                if (!files.TryGetValue(g.SteamAppId!.Value, out var list)) files[g.SteamAppId.Value] = list = new();
                list.AddRange(inFolder.Where(x => !list.Contains(x, StringComparer.OrdinalIgnoreCase)));
            }
            if (files.Count == 0) return;

            foreach (var (appId, paths) in files)
            {
                ct.ThrowIfCancellationRequested();
                var entries = LocalAchievementFiles.Read(appId, paths);
                if (entries.Count == 0) continue; // empty placeholder files ("Count=0")

                var game = games.FirstOrDefault(g => g.SteamAppId == appId);
                if (game is null)
                {
                    string? name = null;
                    try { name = await Catalog.GetAppNameAsync(appId, ct); } catch (Exception ex) { Log.Warn($"App name lookup {appId}: {ex.Message}"); }
                    name ??= $"Steam app {appId}";
                    string id = GameScanner.Slug(name);
                    game = games.FirstOrDefault(g => g.Id == id);
                    if (game is null)
                    {
                        game = new GameRecord
                        {
                            Id = id, Name = name, Source = GameSource.Standalone, SteamAppId = appId, Installed = false,
                            AddedAt = DateTime.Now, HeaderImageUrl = SteamCatalog.HeaderImage(appId),
                        };
                        Db.UpsertGame(game);
                        games.Add(game);
                        Say($"Found achievement history for {name}");
                    }
                    else if (game.SteamAppId is null)
                    {
                        Db.SetSteamAppId(game.Id, appId);
                        game.SteamAppId = appId;
                    }
                }

                if (Db.GetAchievementDefs(game.Id).Count == 0 || StaleDefs(game.Id))
                {
                    try
                    {
                        var defs = await Catalog.GetAchievementsAsync(game.Id, appId, ct);
                        if (defs.Count > 0)
                        {
                            Db.ReplaceAchievementDefs(game.Id, defs);
                            Db.SetMeta("defs_" + game.Id, DateTime.Now.ToString("o"));
                            _ = CacheIconsAsync(game, defs);
                        }
                    }
                    catch (Exception ex) { Log.Warn($"Achievement list for {game.Name}: {ex.Message}"); }
                }

                var defsByName = Db.GetAchievementDefs(game.Id).ToDictionary(d => d.ApiName, StringComparer.OrdinalIgnoreCase);
                bool firstImport = !Db.GetUnlocks(game.Id).Any(u => u.Source == UnlockSource.LocalFile);
                var newly = new List<UnlockEvent>();
                foreach (var e in entries.Where(e => e.Earned))
                {
                    string api = defsByName.TryGetValue(e.ApiName, out var d) ? d.ApiName : e.ApiName;
                    var when = e.UnlockedAt ?? File.GetLastWriteTime(e.SourceFile);
                    if (Db.AddUnlock(game.Id, api, when, UnlockSource.LocalFile) && d is not null)
                        newly.Add(new UnlockEvent(game, d, new UnlockRecord { GameId = game.Id, ApiName = api, UnlockedAt = when, Source = UnlockSource.LocalFile }));
                }
                Db.UpsertProgress(entries.Where(e => !e.Earned && e.Max is > 0).Select(e => new ProgressRecord
                {
                    GameId = game.Id, ApiName = defsByName.TryGetValue(e.ApiName, out var d) ? d.ApiName : e.ApiName,
                    Current = e.Current ?? 0, Target = e.Max!.Value,
                }));
                var latest = entries.Where(e => e.UnlockedAt is not null).Select(e => e.UnlockedAt!.Value).DefaultIfEmpty().Max();
                if (latest != default && (game.LastPlayedAt is null || latest > game.LastPlayedAt)) Db.TouchPlayed(game.Id, latest);

                if (newly.Count > 0)
                {
                    if (firstImport && newly.Count > 3) BulkImported?.Invoke(new BulkImportEvent(game, newly.Count));
                    else foreach (var ev in newly) Unlocked?.Invoke(ev);
                }
            }
            LibraryChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Local achievement import failed", ex); }
        finally { _localGate.Release(); }
    }

    /// <summary>Accounts whose Steam achievements are imported (setting, or the last signed-in account).</summary>
    public IReadOnlySet<uint> SelectedSteamAccounts()
    {
        if (Settings.SteamAccountIds.Count > 0) return Settings.SteamAccountIds.ToHashSet();
        var recent = SteamLocalStats.Accounts().Where(a => a.MostRecent).Select(a => a.AccountId).ToHashSet();
        return recent;
    }

    /// <summary>Imports unlocks from the Steam client's local achievement cache for the selected accounts.</summary>
    public async Task ImportSteamStatsAsync(CancellationToken ct = default)
    {
        await _localGate.WaitAsync(ct);
        try
        {
            var accounts = SelectedSteamAccounts();
            if (accounts.Count == 0) return;
            var games = Db.GetGames(includeHidden: true);
            foreach (var group in SteamLocalStats.StatFiles().Where(f => accounts.Contains(f.account)).GroupBy(f => f.appId))
            {
                ct.ThrowIfCancellationRequested();
                int appId = group.Key;
                var unlocks = new Dictionary<string, DateTime?>();
                foreach (var (account, _, _) in group)
                    foreach (var (k, v) in SteamLocalStats.ReadUnlocks(account, appId))
                        if (!unlocks.TryGetValue(k, out var cur) || (v is not null && (cur is null || v < cur))) unlocks[k] = v;

                var game = games.FirstOrDefault(g => g.SteamAppId == appId);
                if (game is null)
                {
                    if (unlocks.Count == 0) continue; // nothing earned: don't add tools/demos to the library
                    string? name = null;
                    try { name = await Catalog.GetAppNameAsync(appId, ct); } catch { }
                    if (name is null) continue;
                    string id = GameScanner.Slug(name);
                    game = games.FirstOrDefault(g => g.Id == id);
                    if (game is null)
                    {
                        game = new GameRecord { Id = id, Name = name, Source = GameSource.Steam, SteamAppId = appId, Installed = false, AddedAt = DateTime.Now, HeaderImageUrl = SteamCatalog.HeaderImage(appId) };
                        Db.UpsertGame(game);
                        games.Add(game);
                        Say($"Found Steam achievement history for {name}");
                    }
                    else if (game.SteamAppId is null) { Db.SetSteamAppId(game.Id, appId); game.SteamAppId = appId; }
                }
                if (unlocks.Count == 0) continue;

                if (Db.GetAchievementDefs(game.Id).Count == 0)
                {
                    try
                    {
                        var defs = await Catalog.GetAchievementsAsync(game.Id, appId, ct);
                        if (defs.Count > 0) { Db.ReplaceAchievementDefs(game.Id, defs); Db.SetMeta("defs_" + game.Id, DateTime.Now.ToString("o")); }
                    }
                    catch (Exception ex) { Log.Warn($"Achievement list for {game.Name}: {ex.Message}"); }
                }
                var defsByName = Db.GetAchievementDefs(game.Id).ToDictionary(d => d.ApiName, StringComparer.OrdinalIgnoreCase);
                bool firstImport = !Db.GetUnlocks(game.Id).Any(u => u.Source == UnlockSource.Platform);
                var newly = new List<UnlockEvent>();
                var statFile = group.First().file;
                foreach (var (api, when) in unlocks)
                {
                    var t = when ?? File.GetLastWriteTime(statFile);
                    string apiName = defsByName.TryGetValue(api, out var d) ? d.ApiName : api;
                    if (Db.AddUnlock(game.Id, apiName, t, UnlockSource.Platform) && d is not null)
                        newly.Add(new UnlockEvent(game, d, new UnlockRecord { GameId = game.Id, ApiName = apiName, UnlockedAt = t, Source = UnlockSource.Platform }));
                }
                var latest = unlocks.Values.Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty().Max();
                if (latest != default && (game.LastPlayedAt is null || latest > game.LastPlayedAt)) Db.TouchPlayed(game.Id, latest);
                if (newly.Count > 0)
                {
                    if (firstImport && newly.Count > 3) BulkImported?.Invoke(new BulkImportEvent(game, newly.Count));
                    else foreach (var ev in newly) Unlocked?.Invoke(ev);
                }
            }
            WatchSteamStats();
            LibraryChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Steam stats import failed", ex); }
        finally { _localGate.Release(); }
    }

    private FileSystemWatcher? _steamWatcher;
    private CancellationTokenSource? _steamDebounce;

    private void WatchSteamStats()
    {
        if (_steamWatcher is not null) return;
        var dir = SteamLocalStats.StatsDir();
        if (dir is null) return;
        try
        {
            _steamWatcher = new FileSystemWatcher(dir, "UserGameStats_*.bin") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler h = (_, _) =>
            {
                var cts = new CancellationTokenSource();
                Interlocked.Exchange(ref _steamDebounce, cts)?.Cancel();
                _ = Task.Delay(2000, cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = ImportSteamStatsAsync(); }, TaskScheduler.Default);
            };
            _steamWatcher.Changed += h; _steamWatcher.Created += h;
            _steamWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Warn("Cannot watch Steam stats: " + ex.Message); }
    }

    private readonly List<FileSystemWatcher> _localWatchers = new();
    private CancellationTokenSource? _localDebounce;

    private void WatchLocalAchievementRoots()
    {
        lock (_localWatchers)
        {
            if (_localWatchers.Count > 0) return;
            foreach (var root in LocalAchievementFiles.Roots())
            {
                try
                {
                    var w = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
                    FileSystemEventHandler h = (_, e) =>
                    {
                        if (!e.Name?.Contains("chievement", StringComparison.OrdinalIgnoreCase) ?? true) return;
                        var cts = new CancellationTokenSource();
                        Interlocked.Exchange(ref _localDebounce, cts)?.Cancel();
                        _ = Task.Delay(2000, cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = ImportLocalAchievementFilesAsync(); }, TaskScheduler.Default);
                    };
                    w.Changed += h; w.Created += h;
                    w.EnableRaisingEvents = true;
                    _localWatchers.Add(w);
                }
                catch (Exception ex) { Log.Warn($"Cannot watch {root}: {ex.Message}"); }
            }
        }
    }

    // ------------------------------------------------------------------ watching

    private readonly ConcurrentDictionary<string, string> _watchSig = new();

    private void Watch(GameRecord g)
    {
        // Re-create watchers when a game's save locations change.
        string sig = string.Join("|", g.SavePaths);
        if (_watchSig.TryGetValue(g.Id, out var oldSig) && oldSig == sig) return;
        if (_watchers.TryRemove(g.Id, out var old)) foreach (var w in old) w.Dispose();
        _watchSig[g.Id] = sig;
        var list = new List<FileSystemWatcher>();
        foreach (var p in g.SavePaths)
        {
            try
            {
                FileSystemWatcher w;
                if (Directory.Exists(p)) w = new FileSystemWatcher(p) { IncludeSubdirectories = true };
                else if (File.Exists(p)) w = new FileSystemWatcher(Path.GetDirectoryName(p)!, Path.GetFileName(p));
                else continue;
                w.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime;
                FileSystemEventHandler h = (_, _) => Debounce(g.Id);
                w.Changed += h; w.Created += h; w.Deleted += h;
                w.Renamed += (_, _) => Debounce(g.Id);
                w.EnableRaisingEvents = true;
                list.Add(w);
            }
            catch (Exception ex) { Log.Warn($"Cannot watch {p}: {ex.Message}"); }
        }
        _watchers[g.Id] = list;
    }

    private void Debounce(string gameId)
    {
        var cts = new CancellationTokenSource();
        var old = _debounce.AddOrUpdate(gameId, cts, (_, prev) => { prev.Cancel(); return cts; });
        _ = Task.Delay(TimeSpan.FromSeconds(4), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            _ = ProcessGameAsync(gameId);
            _ = ImportLocalAchievementFilesAsync(); // emulator / in-folder achievement files live next to the saves
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ processing

    /// <summary>Back up saves (if changed) and evaluate achievements for one game.</summary>
    public async Task ProcessGameAsync(string gameId, CancellationToken ct = default)
    {
        await _processGate.WaitAsync(ct);
        try
        {
            var g = Db.GetGame(gameId);
            if (g is null) return;

            if (Settings.BackupSaves)
            {
                try
                {
                    var b = await Task.Run(() => Backups.BackupIfChanged(g, Settings.KeepBackupsPerGame, MaxBackupBytes), ct);
                    if (b is not null && LatestSaveWrite(g) is { } played && (g.LastPlayedAt is null || played > g.LastPlayedAt))
                        Db.TouchPlayed(g.Id, played);
                }
                catch (Exception ex) { Log.Error($"Backup failed for {g.Name}", ex); }
            }

            var profile = ProfileRegistry.ForGame(g);
            if (profile is null) return;
            var defs = Db.GetAchievementDefs(g.Id).ToDictionary(d => d.ApiName);
            bool firstImport = Db.GetUnlocks(g.Id).All(u => u.Source == UnlockSource.Manual);

            var newly = new List<UnlockEvent>();
            ProfileEvaluation? eval = null;
            // Two passes so "unlock everything else" achievements resolve in the same run.
            for (int pass = 0; pass < 2; pass++)
            {
                var have = Db.GetUnlocks(g.Id).Select(u => u.ApiName).ToHashSet();
                eval = await Task.Run(() => profile.Evaluate(g, have), ct);
                foreach (var (api, st) in eval.States)
                {
                    if (!st.Unlocked || have.Contains(api)) continue;
                    var when = firstImport ? (eval.SaveTime ?? DateTime.Now) : DateTime.Now;
                    if (Db.AddUnlock(g.Id, api, when, UnlockSource.SaveDecoder) && defs.TryGetValue(api, out var def))
                        newly.Add(new UnlockEvent(g, def, new UnlockRecord { GameId = g.Id, ApiName = api, UnlockedAt = when, Source = UnlockSource.SaveDecoder }));
                }
            }

            if (eval is not null)
            {
                Db.UpsertProgress(eval.States.Select(kv => new ProgressRecord
                {
                    GameId = g.Id, ApiName = kv.Key,
                    Current = kv.Value.NotInSave ? -1 : kv.Value.Current ?? (kv.Value.Unlocked ? 1 : 0),
                    Target = kv.Value.NotInSave ? 0 : kv.Value.Target ?? 1,
                    Detail = kv.Value.Detail,
                }));
                if (eval.SaveTime is { } st) Db.TouchPlayed(g.Id, st);
            }

            if (newly.Count > 0)
            {
                Say($"{g.Name}: {newly.Count} new achievement(s) recorded");
                if (firstImport && newly.Count > 3) BulkImported?.Invoke(new BulkImportEvent(g, newly.Count));
                else foreach (var e in newly) Unlocked?.Invoke(e);
            }
            LibraryChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error($"Processing {gameId} failed", ex); }
        finally { _processGate.Release(); }
    }

    /// <summary>When the game last wrote a save file (that's when it was last played).</summary>
    private static DateTime? LatestSaveWrite(GameRecord g)
    {
        DateTime? latest = null;
        foreach (var p in g.SavePaths)
        {
            try
            {
                IEnumerable<DateTime> times = Directory.Exists(p)
                    ? Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Select(File.GetLastWriteTime)
                    : File.Exists(p) ? new[] { File.GetLastWriteTime(p) } : Array.Empty<DateTime>();
                foreach (var t in times) if (latest is null || t > latest) latest = t;
            }
            catch { }
        }
        return latest > DateTime.Now ? DateTime.Now : latest;
    }

    // ------------------------------------------------------------------ uninstall protection

    /// <summary>Starts only the uninstall guard (used by tests; StartAsync starts it too).</summary>
    public void StartUninstallGuard() =>
        _guard ??= new UninstallGuard(() => Db.GetGames(includeHidden: true).Where(g => g.Installed).ToList(), OnUninstallerStarted);

    private void OnUninstallerStarted(GameRecord g, string evidence)
    {
        // One snapshot per uninstall run (the uninstaller is seen several times while it runs).
        if (_guardedAt.TryGetValue(g.Id, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(10)) return;
        _guardedAt[g.Id] = DateTime.Now;
        Log.Info($"Uninstaller detected for {g.Name}: {evidence}");
        SaveBackupRecord? b = null;
        try
        {
            // Fresh look at in-folder saves right now, before the folder disappears.
            var paths = g.SavePaths.ToList();
            if (g.InstallPath is not null)
            {
                paths.AddRange(LocalAchievementFiles.SaveFoldersInGameFolder(g.InstallPath).Where(p => !paths.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList());
                if (g.SteamAppId is { } app)
                    paths.AddRange(LocalAchievementFiles.EmulatorFolders(app, g.InstallPath).Where(p => !paths.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList());
            }
            g.SavePathsJson = JsonSerializer.Serialize(paths);
            b = Backups.BackupIfChanged(g, int.MaxValue, long.MaxValue, note: $"Safety copy before uninstall ({DateTime.Now:g})");
            if (paths.Count > 0) Db.SetSavePaths(g.Id, g.SavePathsJson);
            Say(b is null ? $"{g.Name} is being uninstalled. No save files were found to protect." : $"{g.Name} is being uninstalled. Saves protected ({b.FileCount} files).");
        }
        catch (Exception ex) { Log.Error($"Uninstall snapshot for {g.Name} failed", ex); }
        UninstallProtected?.Invoke(g, b);
        _ = ImportLocalAchievementFilesAsync(); // one last pass for any achievement files
    }

    // ------------------------------------------------------------------ user actions

    public void SetManualUnlock(string gameId, string apiName, bool unlocked)
    {
        if (unlocked) Db.AddUnlock(gameId, apiName, DateTime.Now, UnlockSource.Manual);
        else Db.RemoveManualUnlock(gameId, apiName);
        _ = ProcessGameAsync(gameId); // may complete a meta-achievement
        LibraryChanged?.Invoke();
    }

    public async Task AddManualGameAsync(string exePath)
    {
        if (!Settings.ManualGames.Contains(exePath, StringComparer.OrdinalIgnoreCase))
        {
            Settings.ManualGames.Add(exePath);
            Settings.Save(Paths);
        }
        await FullScanAsync();
    }

    public async Task RefreshAchievementListAsync(string gameId, int? steamAppId = null)
    {
        var g = Db.GetGame(gameId);
        if (g is null) return;
        int? appId = steamAppId ?? g.SteamAppId ?? await Catalog.FindAppIdAsync(g.Name);
        if (appId is null) { Say($"No Steam achievement list found for {g.Name}"); return; }
        Db.SetSteamAppId(g.Id, appId);
        var defs = await Catalog.GetAchievementsAsync(g.Id, appId.Value);
        Db.ReplaceAchievementDefs(g.Id, defs);
        Db.SetMeta("defs_" + g.Id, DateTime.Now.ToString("o"));
        g.SteamAppId = appId;
        g.HeaderImageUrl = SteamCatalog.HeaderImage(appId.Value);
        Db.UpsertGame(g);
        Say($"{g.Name}: {defs.Count} achievements loaded");
        await CacheIconsAsync(g, defs);
        await ProcessGameAsync(g.Id);
    }

    public async Task BackupNowAsync(string gameId)
    {
        var g = Db.GetGame(gameId);
        if (g is null) return;
        var b = await Task.Run(() => Backups.BackupIfChanged(g, Settings.KeepBackupsPerGame, MaxBackupBytes, note: "Manual backup"));
        Say(b is null ? $"{g.Name}: no save files found to back up" : $"{g.Name}: backup saved");
        LibraryChanged?.Invoke();
    }

    public void Dispose()
    {
        _rescanTimer?.Dispose();
        _guard?.Dispose();
        foreach (var list in _watchers.Values) foreach (var w in list) w.Dispose();
        _watchers.Clear();
        lock (_localWatchers) { foreach (var w in _localWatchers) w.Dispose(); _localWatchers.Clear(); }
        _steamWatcher?.Dispose();
    }
}







