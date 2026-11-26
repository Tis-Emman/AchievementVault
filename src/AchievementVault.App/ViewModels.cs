using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AchievementVault.Core;
using AchievementVault.Core.Profiles;

namespace AchievementVault.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _run;
    private readonly Func<object?, bool>? _can;
    public RelayCommand(Action<object?> run, Func<object?, bool>? can = null) { _run = run; _can = can; }
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
    public bool CanExecute(object? p) => _can?.Invoke(p) ?? true;
    public void Execute(object? p) => _run(p);
}

// ---------------------------------------------------------------- library

public sealed class GameItemVm : Observable
{
    public GameSummary Summary { get; private set; }
    public GameRecord Game => Summary.Game;
    public string Id => Game.Id;
    public string Name => Game.Name;
    public string? HeaderUrl => Game.HeaderImageUrl;
    public int Unlocked => Summary.Unlocked;
    public int Total => Summary.Total;
    public double Percent => Summary.Percent;
    public string CountText => Total == 0 ? "No achievement list" : $"{Unlocked} / {Total}";
    public bool Installed => Game.Installed;
    public bool HasDecoder => ProfileRegistry.ForGame(Game) is not null;
    public bool IsComplete => Total > 0 && Unlocked >= Total;

    public string StatusText => Game.Installed ? "Installed" : (Game.InstallPath is null ? "Install not found" : "Uninstalled");

    public string LastPlayedText => Game.LastPlayedAt is { } t ? $"Last played {Humanize(t)}" : "Not played yet";

    public GameItemVm(GameSummary s) => Summary = s;

    public void Update(GameSummary s)
    {
        Summary = s;
        Raise(string.Empty);
    }

    public static string Humanize(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        if (d.TotalDays < 2) return "yesterday";
        if (d.TotalDays < 30) return $"{(int)d.TotalDays} days ago";
        return t.ToString("d MMM yyyy");
    }
}

public sealed class AchievementItemVm : Observable
{
    private readonly AchievementView _v;
    private readonly Action<AchievementItemVm, bool> _toggle;
    private bool _revealed;

    public AchievementItemVm(AchievementView v, bool canTick, Action<AchievementItemVm, bool> toggle)
    {
        _v = v;
        _toggle = toggle;
        CanTick = canTick;
        ToggleCommand = new RelayCommand(_ => _toggle(this, !IsUnlocked));
        RevealCommand = new RelayCommand(_ => { _revealed = true; Raise(nameof(DescriptionText)); Raise(nameof(IsConcealed)); });
    }

    public string ApiName => _v.Def.ApiName;
    public string Name => _v.Def.Name;
    public bool IsUnlocked => _v.IsUnlocked;
    public bool IsConcealed => _v.Def.Hidden && !IsUnlocked && !_revealed;
    public string DescriptionText => IsConcealed ? "Hidden achievement. Click to reveal." : (_v.Def.Description.Length > 0 ? _v.Def.Description : "No description.");
    public string? IconUrl => IsUnlocked ? _v.Def.IconUrl : (_v.Def.IconGrayUrl ?? _v.Def.IconUrl);
    public string? RarityText => _v.Def.GlobalPercent is { } p ? $"{p:0.#}% of players" : null;
    public bool IsRare => _v.Def.GlobalPercent is < 10;

    public string? UnlockText => _v.Unlock is { } u ? $"{u.UnlockedAt:d MMM yyyy, HH:mm}" : null;
    public string? SourceText => _v.Unlock?.Source switch
    {
        UnlockSource.SaveDecoder => "from save",
        UnlockSource.LocalFile => "from achievement file",
        UnlockSource.Manual => "ticked by you",
        UnlockSource.Platform => "from platform",
        _ => null,
    };
    public bool IsManual => _v.Unlock?.Source == UnlockSource.Manual;

    /// <summary>Show the "mark as earned" control: no decoder, or the decoder says the save can't prove it.</summary>
    public bool CanTick { get; }
    public bool ShowTick => CanTick && (!IsUnlocked || IsManual);

    public bool NotInSave => _v.Progress is { Target: 0, Current: < 0 };
    public bool HasProgress => !IsUnlocked && _v.Progress is { Target: > 1 } p && p.Current >= 0;
    public double ProgressValue => _v.Progress is { Target: > 0 } p ? Math.Clamp(p.Current / p.Target * 100, 0, 100) : 0;
    public string? ProgressText => HasProgress && _v.Progress is { } p ? $"{p.Current:#,0.#} / {p.Target:#,0.#}" : null;
    public string? DetailText => IsUnlocked ? null : _v.Progress?.Detail;
    public bool HasDetail => !string.IsNullOrEmpty(DetailText) && !IsConcealed;

    public ICommand ToggleCommand { get; }
    public ICommand RevealCommand { get; }
}

public sealed class BackupItemVm
{
    public SaveBackupRecord Record { get; }
    public BackupItemVm(SaveBackupRecord r) => Record = r;
    public string When => Record.CreatedAt.ToString("ddd d MMM yyyy, HH:mm:ss");
    public string Size => $"{Record.FileCount} file(s) · {FormatBytes(Record.TotalBytes)}";
    public string? Note => Record.Note;
    public bool HasNote => !string.IsNullOrEmpty(Record.Note);

    public static string FormatBytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{b / 1024.0 / 1024:0.#} MB",
        _ => $"{b / 1024.0 / 1024 / 1024:0.##} GB",
    };
}

public sealed class TimelineItemVm
{
    public required string GameName { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string? IconUrl { get; init; }
    public DateTime When { get; init; }
    public string TimeText => When.ToString("HH:mm");
    public string DayText => When.Date == DateTime.Today ? "Today" : When.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : When.ToString("dddd d MMMM yyyy");
}

public sealed class TimelineGroupVm
{
    public required string Day { get; init; }
    public required List<TimelineItemVm> Items { get; init; }
}

public sealed class SteamAccountVm : Observable
{
    private readonly Action _changed;
    private bool _selected;
    public SteamAccountVm(uint id, string label, bool selected, Action changed) { AccountId = id; Label = label; _selected = selected; _changed = changed; }
    public uint AccountId { get; }
    public string Label { get; }
    public bool IsSelected { get => _selected; set { if (Set(ref _selected, value)) _changed(); } }
}

public sealed class FolderVm
{
    public required string Path { get; init; }
}

public sealed class StatTile
{
    public required string Value { get; init; }
    public required string Label { get; init; }
}

public enum AchievementFilter { All, Unlocked, Locked }

public sealed class Collections
{
    public static ObservableCollection<T> Of<T>(IEnumerable<T> items) => new(items);
}
