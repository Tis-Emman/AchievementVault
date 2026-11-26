using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AchievementVault.Core;
using AchievementVault.Core.Profiles;

namespace AchievementVault.App;

public enum Page { Library, Timeline, Settings }

public sealed class MainViewModel : Observable
{
    private readonly VaultEngine _engine;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _refreshThrottle;

    public MainViewModel(VaultEngine engine)
    {
        _engine = engine;
        _ui = Application.Current.Dispatcher;
        _refreshThrottle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _refreshThrottle.Tick += (_, _) => { _refreshThrottle.Stop(); Reload(); };

        engine.LibraryChanged += () => _ui.BeginInvoke(() => { _refreshThrottle.Stop(); _refreshThrottle.Start(); });
        engine.Status += s => _ui.BeginInvoke(() => StatusText = s);

        ScanCommand = new RelayCommand(async _ => { IsBusy = true; try { await _engine.FullScanAsync(); } finally { IsBusy = false; } }, _ => !IsBusy);
        BackupNowCommand = new RelayCommand(async _ => { if (SelectedGame is { } g) await _engine.BackupNowAsync(g.Id); }, _ => SelectedGame is not null);
        OpenSaveFolderCommand = new RelayCommand(_ => OpenSaveFolder(), _ => SelectedGame?.Game.SavePaths.Any(x => !Core.Saves.RegistrySaves.IsRegistry(x)) == true);
        OpenInstallFolderCommand = new RelayCommand(_ => Open(SelectedGame?.Game.InstallPath), _ => SelectedGame?.Game.InstallPath is { } p && System.IO.Directory.Exists(p));
        OpenBackupCommand = new RelayCommand(p => { if (p is BackupItemVm b) Open(b.Record.Folder); });
        RestoreBackupCommand = new RelayCommand(p => { if (p is BackupItemVm b) Restore(b); });
        RefreshListCommand = new RelayCommand(async _ => await RefreshList());
        HideGameCommand = new RelayCommand(_ => HideGame(), _ => SelectedGame is not null);
        AddGameCommand = new RelayCommand(async _ => await AddGame());
        AddFolderCommand = new RelayCommand(_ => AddFolder());
        RemoveFolderCommand = new RelayCommand(p => { if (p is string s) { ScanFolders.Remove(s); SaveSettings(); } });
        OpenDataFolderCommand = new RelayCommand(_ => Open(_engine.Paths.Root));
        ShowPageCommand = new RelayCommand(p => { if (p is string s && Enum.TryParse<Page>(s, out var pg)) CurrentPage = pg; });
        SetFilterCommand = new RelayCommand(p => { if (p is string s && Enum.TryParse<AchievementFilter>(s, out var f)) Filter = f; });
        InstallUpdateCommand = new RelayCommand(async _ => await InstallUpdateAsync(), _ => HasUpdate && !IsBusy);
        CheckUpdatesCommand = new RelayCommand(async _ => await CheckUpdatesAsync(userInitiated: true));

        LoadSettings();
        Reload();
    }

    // ---------------------------------------------------------------- state

    public ObservableCollection<GameItemVm> Games { get; } = new();
    public ObservableCollection<AchievementItemVm> Achievements { get; } = new();
    public ObservableCollection<BackupItemVm> Backups { get; } = new();
    public ObservableCollection<TimelineGroupVm> Timeline { get; } = new();
    public ObservableCollection<StatTile> Stats { get; } = new();
    public ObservableCollection<string> ScanFolders { get; } = new();
    public ObservableCollection<SteamAccountVm> SteamAccounts { get; } = new();
    private List<GameItemVm> _allGames = new();

    private Page _page = Page.Library;
    public Page CurrentPage
    {
        get => _page;
        set
        {
            if (!Set(ref _page, value)) return;
            Raise(nameof(IsLibrary)); Raise(nameof(IsTimeline)); Raise(nameof(IsSettings));
            if (value == Page.Timeline) LoadTimeline();
        }
    }
    public bool IsLibrary { get => _page == Page.Library; set { if (value) CurrentPage = Page.Library; } }
    public bool IsTimeline { get => _page == Page.Timeline; set { if (value) CurrentPage = Page.Timeline; } }
    public bool IsSettings { get => _page == Page.Settings; set { if (value) CurrentPage = Page.Settings; } }

    private string _status = "Ready";
    public string StatusText { get => _status; set => Set(ref _status, value); }

    private bool _busy;
    public bool IsBusy { get => _busy; set { Set(ref _busy, value); CommandManager.InvalidateRequerySuggested(); } }

    private string _search = "";
    public string SearchText { get => _search; set { if (Set(ref _search, value)) ApplyGameFilter(); } }

    private bool _installedOnly;
    public bool InstalledOnly { get => _installedOnly; set { if (Set(ref _installedOnly, value)) ApplyGameFilter(); } }

    private GameItemVm? _selected;
    public GameItemVm? SelectedGame
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Raise(nameof(HasSelection));
            Raise(nameof(SavePathsText));
            Raise(nameof(DecoderText));
            Raise(nameof(SteamAppIdText));
            LoadSelected();
        }
    }
    public bool HasSelection => _selected is not null;

    public string SavePathsText => _selected is null ? "" :
        _selected.Game.SavePaths.Count == 0 ? "Save location unknown" : string.Join("\n", _selected.Game.SavePaths);

    public string DecoderText => _selected is null ? "" :
        ProfileRegistry.ForGame(_selected.Game) is { } p ? $"Save decoder: {p.GameName}. Achievements are detected automatically from your saves."
        : _selected.Total == 0 ? "No achievement list found yet. Enter the game's Steam App ID below to load it."
        : "No save decoder for this game yet. Unlocks come from achievement files when available, or tick them yourself.";

    private string _steamIdInput = "";
    public string SteamAppIdText { get => _selected?.Game.SteamAppId?.ToString() ?? ""; set => _steamIdInput = value; }

    private AchievementFilter _filter = AchievementFilter.All;
    public AchievementFilter Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) { Raise(nameof(FilterAll)); Raise(nameof(FilterUnlocked)); Raise(nameof(FilterLocked)); LoadAchievements(); } }
    }
    public bool FilterAll { get => _filter == AchievementFilter.All; set { if (value) Filter = AchievementFilter.All; } }
    public bool FilterUnlocked { get => _filter == AchievementFilter.Unlocked; set { if (value) Filter = AchievementFilter.Unlocked; } }
    public bool FilterLocked { get => _filter == AchievementFilter.Locked; set { if (value) Filter = AchievementFilter.Locked; } }

    private int _detailTab;
    public int DetailTab
    {
        get => _detailTab;
        set { if (Set(ref _detailTab, value)) { Raise(nameof(IsAchTab)); Raise(nameof(IsSavesTab)); Raise(nameof(IsInfoTab)); } }
    }
    public bool IsAchTab { get => _detailTab == 0; set { if (value) DetailTab = 0; } }
    public bool IsSavesTab { get => _detailTab == 1; set { if (value) DetailTab = 1; } }
    public bool IsInfoTab { get => _detailTab == 2; set { if (value) DetailTab = 2; } }

    public void ShowBackupsFor(string gameId)
    {
        SelectGame(gameId);
        DetailTab = 1;
    }

    // ---------------------------------------------------------------- settings

    private bool _startWithWindows, _popups, _backups, _scanSteam, _scanEpic;
    private int _keepBackups, _rescanMinutes, _maxBackupMb;
    public bool StartWithWindows { get => _startWithWindows; set { if (Set(ref _startWithWindows, value)) SaveSettings(); } }
    public bool ShowPopups { get => _popups; set { if (Set(ref _popups, value)) SaveSettings(); } }
    public bool BackupSaves { get => _backups; set { if (Set(ref _backups, value)) SaveSettings(); } }
    public bool ScanSteam { get => _scanSteam; set { if (Set(ref _scanSteam, value)) SaveSettings(); } }
    public bool ScanEpic { get => _scanEpic; set { if (Set(ref _scanEpic, value)) SaveSettings(); } }
    public int KeepBackups { get => _keepBackups; set { if (Set(ref _keepBackups, Math.Clamp(value, 5, 10000))) SaveSettings(); } }
    public int RescanMinutes { get => _rescanMinutes; set { if (Set(ref _rescanMinutes, Math.Clamp(value, 1, 1440))) SaveSettings(); } }
    public int MaxBackupMB { get => _maxBackupMb; set { if (Set(ref _maxBackupMb, Math.Clamp(value, 50, 1_000_000))) SaveSettings(); } }
    public string DataFolder => _engine.Paths.Root;

    // ---------------------------------------------------------------- updates

    public event Action? ExitRequested;

    public string VersionText => $"Version {UpdateService.CurrentVersion.ToString(3)}" + (UpdateService.IsDevBuild ? " (development build)" : "");

    private bool _checkUpdates;
    public bool CheckForUpdates { get => _checkUpdates; set { if (Set(ref _checkUpdates, value)) { _engine.Settings.CheckForUpdates = value; _engine.UpdateSettings(_engine.Settings); } } }

    private UpdateInfo? _update;
    public UpdateInfo? AvailableUpdate
    {
        get => _update;
        private set { Set(ref _update, value); Raise(nameof(HasUpdate)); Raise(nameof(UpdateButtonText)); }
    }
    public bool HasUpdate => _update is not null;
    public string UpdateButtonText => _update is null ? "" : $"⬆ Update to {_update.Tag}";

    private string _updateStatus = "";
    public string UpdateStatus { get => _updateStatus; set => Set(ref _updateStatus, value); }

    public async Task CheckUpdatesAsync(bool userInitiated)
    {
        if (!userInitiated && !_engine.Settings.CheckForUpdates) return;
        try
        {
            UpdateStatus = "Checking for updates…";
            AvailableUpdate = await UpdateService.CheckAsync();
            UpdateStatus = AvailableUpdate is null ? $"You're up to date ({UpdateService.CurrentVersion.ToString(3)})." : $"{AvailableUpdate.Tag} is available.";
            if (AvailableUpdate is not null) StatusText = $"Achievement Vault {AvailableUpdate.Tag} is available. Click \"Update\" in the top bar.";
        }
        catch (Exception ex)
        {
            UpdateStatus = "Couldn't check for updates: " + ex.Message;
            if (userInitiated) Log.Warn("Update check failed: " + ex.Message);
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_update is null) return;
        if (UpdateService.IsDevBuild)
        {
            MessageBox.Show("This is a development build, so it won't replace itself. Download the new version from GitHub instead.",
                "Achievement Vault", MessageBoxButton.OK, MessageBoxImage.Information);
            Process.Start(new ProcessStartInfo(_update.ReleaseUrl) { UseShellExecute = true });
            return;
        }
        var notes = _update.Notes.Length > 600 ? _update.Notes[..600] + "…" : _update.Notes;
        if (MessageBox.Show($"Install Achievement Vault {_update.Tag}?\n\nThe app will close, update and reopen. Your vault data isn't touched.\n\n{notes}",
                "Update available", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        IsBusy = true;
        try
        {
            await UpdateService.InstallAsync(_update, new Progress<string>(s => StatusText = s));
            ExitRequested?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            MessageBox.Show("The update couldn't be installed: " + ex.Message, "Achievement Vault", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; }
    }

    private void LoadSettings()
    {
        var s = _engine.Settings;
        _startWithWindows = s.StartWithWindows; _popups = s.ShowUnlockPopups; _backups = s.BackupSaves;
        _scanSteam = s.ScanSteam; _scanEpic = s.ScanEpic; _keepBackups = s.KeepBackupsPerGame; _rescanMinutes = s.RescanMinutes; _maxBackupMb = s.MaxBackupMBPerGame; _checkUpdates = s.CheckForUpdates;
        ScanFolders.Clear();
        foreach (var f in s.ScanFolders) ScanFolders.Add(f);
        SteamAccounts.Clear();
        var selected = _engine.SelectedSteamAccounts();
        var withStats = Core.Detection.SteamLocalStats.StatFiles().Select(f => f.account).ToHashSet();
        var accounts = Core.Detection.SteamLocalStats.Accounts();
        foreach (var id in withStats.Where(id => accounts.All(a => a.AccountId != id)))
            accounts.Add(new Core.Detection.SteamAccount(id, "", "", false));
        foreach (var a in accounts.OrderByDescending(a => a.MostRecent))
        {
            string label = (a.PersonaName.Length > 0 ? a.PersonaName : "Unknown account") + $"  (ID {a.AccountId})" + (a.MostRecent ? " · last signed in" : "");
            SteamAccounts.Add(new SteamAccountVm(a.AccountId, label, selected.Contains(a.AccountId), OnSteamAccountsChanged));
        }
    }

    private async void OnSteamAccountsChanged()
    {
        _engine.Settings.SteamAccountIds = SteamAccounts.Where(a => a.IsSelected).Select(a => a.AccountId).ToList();
        _engine.UpdateSettings(_engine.Settings);
        await _engine.ImportSteamStatsAsync();
    }

    private void SaveSettings()
    {
        var s = _engine.Settings;
        s.StartWithWindows = _startWithWindows; s.ShowUnlockPopups = _popups; s.BackupSaves = _backups;
        s.ScanSteam = _scanSteam; s.ScanEpic = _scanEpic; s.KeepBackupsPerGame = _keepBackups; s.RescanMinutes = _rescanMinutes; s.MaxBackupMBPerGame = _maxBackupMb;
        s.ScanFolders = ScanFolders.ToList();
        _engine.UpdateSettings(s);
        StartupRegistration.Apply(s.StartWithWindows);
    }

    // ---------------------------------------------------------------- commands

    public ICommand ScanCommand { get; }
    public ICommand BackupNowCommand { get; }
    public ICommand OpenSaveFolderCommand { get; }
    public ICommand OpenInstallFolderCommand { get; }
    public ICommand OpenBackupCommand { get; }
    public ICommand RestoreBackupCommand { get; }
    public ICommand RefreshListCommand { get; }
    public ICommand HideGameCommand { get; }
    public ICommand AddGameCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveFolderCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand ShowPageCommand { get; }
    public ICommand SetFilterCommand { get; }
    public ICommand InstallUpdateCommand { get; }
    public ICommand CheckUpdatesCommand { get; }

    // ---------------------------------------------------------------- loading

    public void Reload()
    {
        var summaries = _engine.Db.GetSummaries()
            .OrderByDescending(s => s.Game.LastPlayedAt ?? s.LastUnlock ?? DateTime.MinValue)
            .ThenBy(s => s.Game.Name).ToList();

        var byId = _allGames.ToDictionary(g => g.Id);
        _allGames = summaries.Select(s =>
        {
            if (byId.TryGetValue(s.Game.Id, out var vm)) { vm.Update(s); return vm; }
            return new GameItemVm(s);
        }).ToList();
        ApplyGameFilter();

        if (_selected is not null)
        {
            var again = _allGames.FirstOrDefault(g => g.Id == _selected.Id);
            if (again is null) SelectedGame = Games.FirstOrDefault();
            else
            {
                Raise(nameof(SavePathsText)); Raise(nameof(DecoderText));
                // Only rebuild the detail lists when this game's data changed (keeps scroll position).
                if (DetailSignature(again.Id) != _detailSig) LoadSelected();
            }
        }
        else SelectedGame = Games.FirstOrDefault();

        int totalAch = summaries.Sum(s => s.Total), unlocked = summaries.Sum(s => s.Unlocked);
        Stats.Clear();
        Stats.Add(new StatTile { Value = summaries.Count.ToString(), Label = "games in vault" });
        Stats.Add(new StatTile { Value = unlocked.ToString("#,0"), Label = "achievements earned" });
        Stats.Add(new StatTile { Value = totalAch == 0 ? "â€“" : $"{100.0 * unlocked / totalAch:0}%", Label = "overall completion" });
        Stats.Add(new StatTile { Value = summaries.Count(s => s.Total > 0 && s.Unlocked >= s.Total).ToString(), Label = "games completed" });

        if (IsTimeline) LoadTimeline();
    }

    private void ApplyGameFilter()
    {
        var q = _allGames.Where(g => (!_installedOnly || g.Installed)
                                     && (_search.Length == 0 || g.Name.Contains(_search, StringComparison.OrdinalIgnoreCase))).ToList();
        // Sync without resetting selection.
        for (int i = Games.Count - 1; i >= 0; i--) if (!q.Contains(Games[i])) Games.RemoveAt(i);
        for (int i = 0; i < q.Count; i++)
        {
            int at = Games.IndexOf(q[i]);
            if (at < 0) Games.Insert(i, q[i]);
            else if (at != i) Games.Move(at, i);
        }
    }

    private string _detailSig = "";

    private string DetailSignature(string gameId)
    {
        var p = _engine.Db.GetProgress(gameId);
        return $"{_engine.Db.GetUnlocks(gameId).Count}|{_engine.Db.GetAchievementDefs(gameId).Count}|{_engine.Db.GetBackups(gameId).Count}|"
               + p.Sum(x => x.Current).ToString("R") + "|" + string.Concat(p.Select(x => x.Detail?.Length ?? 0));
    }

    private void LoadSelected()
    {
        LoadAchievements();
        Backups.Clear();
        if (_selected is null) return;
        _detailSig = DetailSignature(_selected.Id);
        foreach (var b in _engine.Db.GetBackups(_selected.Id)) Backups.Add(new BackupItemVm(b));
        Raise(nameof(BackupSummary));
    }

    public string BackupSummary => Backups.Count == 0 ? "No backups yet. They're made automatically every time the game saves."
        : $"{Backups.Count} backup(s), newest {Backups[0].When}";

    private void LoadAchievements()
    {
        Achievements.Clear();
        if (_selected is null) return;
        bool hasDecoder = ProfileRegistry.ForGame(_selected.Game) is not null;
        var views = _engine.Db.GetAchievementViews(_selected.Id);
        IEnumerable<AchievementView> list = _filter switch
        {
            AchievementFilter.Unlocked => views.Where(v => v.IsUnlocked).OrderByDescending(v => v.Unlock!.UnlockedAt),
            AchievementFilter.Locked => views.Where(v => !v.IsUnlocked).OrderByDescending(v => Ratio(v)).ThenBy(v => v.Def.Sort),
            _ => views.OrderByDescending(v => v.IsUnlocked).ThenByDescending(v => v.Unlock?.UnlockedAt).ThenByDescending(Ratio).ThenBy(v => v.Def.Sort),
        };
        foreach (var v in list)
        {
            bool notInSave = v.Progress is { Target: 0, Current: < 0 };
            bool canTick = !hasDecoder || notInSave;
            Achievements.Add(new AchievementItemVm(v, canTick, Toggle));
        }
    }

    private static double Ratio(AchievementView v) => v.Progress is { Target: > 0 } p && p.Current >= 0 ? p.Current / p.Target : 0;

    private void Toggle(AchievementItemVm a, bool unlocked)
    {
        if (_selected is null) return;
        _engine.SetManualUnlock(_selected.Id, a.ApiName, unlocked);
    }

    private void LoadTimeline()
    {
        Timeline.Clear();
        var games = _engine.Db.GetGames(includeHidden: true).ToDictionary(g => g.Id);
        var defs = new Dictionary<(string, string), AchievementDef>();
        foreach (var g in games.Keys)
            foreach (var d in _engine.Db.GetAchievementDefs(g)) defs[(g, d.ApiName)] = d;

        var items = _engine.Db.GetUnlocks().Take(500).Select(u =>
        {
            defs.TryGetValue((u.GameId, u.ApiName), out var d);
            return new TimelineItemVm
            {
                GameName = games.TryGetValue(u.GameId, out var g) ? g.Name : u.GameId,
                Name = d?.Name ?? u.ApiName.Replace('_', ' '),
                Description = d is { Hidden: false } ? d.Description : d?.Description ?? "",
                IconUrl = d?.IconUrl,
                When = u.UnlockedAt,
            };
        });
        foreach (var grp in items.GroupBy(i => i.DayText))
            Timeline.Add(new TimelineGroupVm { Day = grp.Key, Items = grp.ToList() });
    }

    // ---------------------------------------------------------------- actions

    private void OpenSaveFolder()
    {
        var p = _selected?.Game.SavePaths.FirstOrDefault(x => !Core.Saves.RegistrySaves.IsRegistry(x));
        if (p is null) return;
        Open(System.IO.File.Exists(p) ? System.IO.Path.GetDirectoryName(p) : p);
    }

    private static void Open(string? path)
    {
        if (string.IsNullOrEmpty(path) || !(System.IO.Directory.Exists(path) || System.IO.File.Exists(path))) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void Restore(BackupItemVm b)
    {
        if (_selected is null) return;
        var game = _selected.Game;
        var r = MessageBox.Show(
            $"Restore {game.Name} saves from {b.When}?\n\nYour current saves are backed up first, so you can undo this.\nClose the game before restoring.",
            "Restore saves", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        try
        {
            _engine.Backups.Restore(game, b.Record);
            StatusText = $"Restored {game.Name} saves from {b.When}";
            LoadSelected();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Restore failed: " + ex.Message, "Achievement Vault", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task RefreshList()
    {
        if (_selected is null) return;
        int? id = int.TryParse(_steamIdInput.Trim(), out var v) ? v : null;
        IsBusy = true;
        try { await _engine.RefreshAchievementListAsync(_selected.Id, id); }
        catch (Exception ex) { StatusText = "Could not load achievement list: " + ex.Message; }
        finally { IsBusy = false; }
    }

    private void HideGame()
    {
        if (_selected is null) return;
        var r = MessageBox.Show($"Hide {_selected.Name} from the library?\n\nIts achievements and backups are kept in the vault.",
            "Hide game", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        _engine.Db.SetHiddenFromLibrary(_selected.Id, true);
        SelectedGame = null;
        Reload();
    }

    private async Task AddGame()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose the game's .exe", Filter = "Games (*.exe)|*.exe" };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        try { await _engine.AddManualGameAsync(dlg.FileName); }
        finally { IsBusy = false; }
    }

    private void AddFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Folder to scan for games" };
        if (dlg.ShowDialog() != true) return;
        if (!ScanFolders.Contains(dlg.FolderName, StringComparer.OrdinalIgnoreCase)) ScanFolders.Add(dlg.FolderName);
        SaveSettings();
    }

    public void SelectGame(string gameId)
    {
        CurrentPage = Page.Library;
        SearchText = "";
        SelectedGame = _allGames.FirstOrDefault(g => g.Id == gameId) ?? SelectedGame;
    }
}




