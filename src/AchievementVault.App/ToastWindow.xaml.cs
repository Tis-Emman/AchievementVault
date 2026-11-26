using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AchievementVault.App;

/// <summary>Small pop-up in the bottom-right corner. Several stack upwards.</summary>
public partial class ToastWindow : Window
{
    private static readonly List<ToastWindow> Open = new();
    private readonly Action? _onClick;

    public ToastWindow(string kicker, string title, string subtitle, string? iconUrl, Action? onClick)
    {
        InitializeComponent();
        _onClick = onClick;
        Kicker.Text = kicker;
        TitleText.Text = title;
        Sub.Text = subtitle;
        if (iconUrl is not null && App.Engine?.Catalog.CachedImagePath(iconUrl) is { } local)
        {
            try
            {
                IconImage.Source = new BitmapImage(new Uri(local));
                Fallback.Visibility = Visibility.Collapsed;
            }
            catch { }
        }
        Loaded += (_, _) => Present();
    }

    public static void Show(string kicker, string title, string subtitle, string? iconUrl, Action? onClick = null)
    {
        var t = new ToastWindow(kicker, title, subtitle, iconUrl, onClick);
        t.Show();
    }

    private void Present()
    {
        var area = SystemParameters.WorkArea;
        double y = area.Bottom - ActualHeight - 8;
        foreach (var o in Open) y -= o.ActualHeight;
        Left = area.Right - ActualWidth - 8;
        Top = y;
        Open.Add(this);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        timer.Tick += (_, _) => { timer.Stop(); FadeOut(); };
        timer.Start();
    }

    private void FadeOut()
    {
        var a = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300));
        a.Completed += (_, _) => { Open.Remove(this); Close(); };
        BeginAnimation(OpacityProperty, a);
    }

    private void OnClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _onClick?.Invoke();
        FadeOut();
    }
}

