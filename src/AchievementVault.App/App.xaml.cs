using System.Threading;
using System.Windows;
using AchievementVault.Core;

namespace AchievementVault.App;

public partial class App : Application
{
    public static VaultEngine? Engine { get; private set; }

    private Mutex? _single;
    private EventWaitHandle? _showSignal;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private MainViewModel? _vm;

    private const string MutexName = "AchievementVault.SingleInstance";
    private const string ShowEventName = "AchievementVault.ShowWindow";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Only one vault at a time; a second launch just brings the window forward.
        _single = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        new Thread(() => { while (_showSignal.WaitOne()) Dispatcher.BeginInvoke(ShowWindow); }) { IsBackground = true }.Start();

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("UI error", ex.Exception);
            ex.Handled = true;
        };

        Engine = new VaultEngine();
        StartupRegistration.Apply(Engine.Settings.StartWithWindows);

        _vm = new MainViewModel(Engine);
        _tray = new TrayIcon(ShowWindow, () => _ = Engine.FullScanAsync(), ExitApp);
        Engine.Status += s => Dispatcher.BeginInvoke(() => _tray?.SetText("Achievement Vault: " + s));
        // Pop-ups are collected for a moment so a burst (e.g. the first scan) becomes one summary instead of a wall of toasts.
        _toastTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); FlushToasts(); };
        Engine.Unlocked += ev => Dispatcher.BeginInvoke(() => QueueToast(ev.Game, 1, ev.Achievement));
        Engine.BulkImported += ev => Dispatcher.BeginInvoke(() => QueueToast(ev.Game, ev.Count, null));
        Engine.UninstallProtected += (g, b) => Dispatcher.BeginInvoke(() =>
            ToastWindow.Show(b is null ? "UNINSTALL DETECTED" : "SAVES PROTECTED",
                b is null ? "No save files found" : $"{b.FileCount} save file(s) backed up",
                $"{g.Name} is being uninstalled. Achievements stay in the vault.", g.HeaderImageUrl,
                () => { ShowWindow(); _vm.ShowBackupsFor(g.Id); }));
        Engine.Reinstalled += g => Dispatcher.BeginInvoke(() =>
            ToastWindow.Show("WELCOME BACK", g.Name, "Your saves are in the vault. Click to restore them.", g.HeaderImageUrl,
                () => { ShowWindow(); _vm.ShowBackupsFor(g.Id); }));

        // Updates: first check shortly after startup, then once a day.
        _vm.ExitRequested += ExitApp;
        _updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(24);
            await _vm.CheckUpdatesAsync(userInitiated: false);
            if (_vm.HasUpdate && _vm.AvailableUpdate is { } u && _notifiedUpdate != u.Tag)
            {
                _notifiedUpdate = u.Tag;
                ToastWindow.Show("UPDATE AVAILABLE", $"Achievement Vault {u.Tag}", "Click to open and install it.", null, ShowWindow);
            }
        };
        _updateTimer.Start();

        bool minimized = e.Args.Contains("--minimized");
        if (!minimized) ShowWindow();
        // Optional: --game <id> selects a game, --page <Library|Timeline|Settings> opens a page.
        int gi = Array.IndexOf(e.Args, "--game");
        if (gi >= 0 && gi + 1 < e.Args.Length) _vm.SelectGame(e.Args[gi + 1]);
        int pi = Array.IndexOf(e.Args, "--page");
        if (pi >= 0 && pi + 1 < e.Args.Length && Enum.TryParse<Page>(e.Args[pi + 1], true, out var page)) _vm.CurrentPage = page;
        int fi = Array.IndexOf(e.Args, "--filter");
        if (fi >= 0 && fi + 1 < e.Args.Length && Enum.TryParse<AchievementFilter>(e.Args[fi + 1], true, out var filter)) _vm.Filter = filter;

        // --update-now: install the latest release without asking (for scripting / testing the updater).
        if (e.Args.Contains("--update-now"))
        {
            await _vm.CheckUpdatesAsync(userInitiated: true);
            if (_vm.AvailableUpdate is { } upd && !UpdateService.IsDevBuild)
            {
                try { await UpdateService.InstallAsync(upd); ExitApp(); return; }
                catch (Exception ex) { Log.Error("Update failed", ex); }
            }
        }

        // --no-scan: show the vault as it is without scanning or watching (handy for demos and troubleshooting).
        if (e.Args.Contains("--no-scan")) return;
        try { await Engine.StartAsync(); }
        catch (Exception ex) { Log.Error("Engine start failed", ex); }
    }

    private System.Windows.Threading.DispatcherTimer? _toastTimer;
    private System.Windows.Threading.DispatcherTimer? _updateTimer;
    private string? _notifiedUpdate;
    private readonly List<(GameRecord game, int count, AchievementDef? ach)> _pendingToasts = new();

    private void QueueToast(GameRecord game, int count, AchievementDef? ach)
    {
        if (Engine is null || !Engine.Settings.ShowUnlockPopups) return;
        _pendingToasts.Add((game, count, ach));
        _toastTimer?.Stop();
        _toastTimer?.Start();
    }

    private void FlushToasts()
    {
        var items = _pendingToasts.ToList();
        _pendingToasts.Clear();
        if (items.Count == 0 || _vm is null) return;
        if (items.Count <= 3)
        {
            foreach (var (game, count, ach) in items)
            {
                if (ach is not null)
                    ToastWindow.Show("ACHIEVEMENT UNLOCKED", ach.Name, game.Name, ach.IconUrl, () => { ShowWindow(); _vm.SelectGame(game.Id); });
                else
                    ToastWindow.Show("ACHIEVEMENTS IMPORTED", $"{count} achievements recorded", game.Name, null, () => { ShowWindow(); _vm.SelectGame(game.Id); });
            }
            return;
        }
        int total = items.Sum(i => i.count);
        int games = items.Select(i => i.game.Id).Distinct().Count();
        var first = items[0].game;
        ToastWindow.Show("ACHIEVEMENTS RECORDED", $"{total} achievements", games == 1 ? first.Name : $"across {games} games", null,
            () => { ShowWindow(); _vm.CurrentPage = Page.Timeline; });
    }

    private void ShowWindow()
    {
        if (_vm is null) return;
        if (_window is null)
        {
            _window = new MainWindow { DataContext = _vm };
            _window.Closed += (_, _) => _window = null; // window closes to tray; the vault keeps running
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp()
    {
        _tray?.Dispose();
        Engine?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        Engine?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }
}
