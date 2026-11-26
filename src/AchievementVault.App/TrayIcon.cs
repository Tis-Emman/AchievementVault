using WinForms = System.Windows.Forms;

namespace AchievementVault.App;

/// <summary>System tray icon with a small menu. The app keeps running here when the window is closed.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;

    public TrayIcon(Action open, Action scan, Action exit)
    {
        var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/vault.ico"))?.Stream;
        _icon = new WinForms.NotifyIcon
        {
            Icon = stream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(stream),
            Text = "Achievement Vault",
            Visible = true,
            ContextMenuStrip = new WinForms.ContextMenuStrip(),
        };
        _icon.ContextMenuStrip.Items.Add("Open Achievement Vault", null, (_, _) => open());
        _icon.ContextMenuStrip.Items.Add("Scan now", null, (_, _) => scan());
        _icon.ContextMenuStrip.Items.Add(new WinForms.ToolStripSeparator());
        _icon.ContextMenuStrip.Items.Add("Exit", null, (_, _) => exit());
        _icon.DoubleClick += (_, _) => open();
    }

    public void SetText(string text) => _icon.Text = text.Length > 63 ? text[..63] : text;

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
