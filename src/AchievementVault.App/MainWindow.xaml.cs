using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

namespace AchievementVault.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged o) o.PropertyChanged -= OnVmChanged;
            if (e.NewValue is INotifyPropertyChanged n) n.PropertyChanged += OnVmChanged;
        };
        Loaded += (_, _) => ScrollTimelineToTop();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) ScrollTimelineToTop();
    }

    // The newest unlocks are at the top; always open the timeline there.
    private void ScrollTimelineToTop() =>
        Dispatcher.BeginInvoke(() => TimelineScroll.ScrollToTop(), DispatcherPriority.Loaded);
}
