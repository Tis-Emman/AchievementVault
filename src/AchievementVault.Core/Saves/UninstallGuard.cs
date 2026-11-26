using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AchievementVault.Core.Saves;

/// <summary>
/// Watches for game uninstallers (Inno Setup "unins000.exe", used by GOG offline installers and many others, plus generic
/// "uninstall*.exe") starting from a known game's folder, and immediately snapshots that game's saves.
/// Inno uninstallers ask "Are you sureâ€¦?" before deleting anything, which gives the snapshot time to finish.
/// This matters for saves kept inside the game folder: those uninstallers remove the whole folder.
/// </summary>
public sealed class UninstallGuard : IDisposable
{
    private readonly Func<IReadOnlyList<GameRecord>> _games;
    private readonly Action<GameRecord, string> _onUninstallerStarted;
    private readonly Timer _timer;
    private readonly HashSet<int> _seenPids = new();

    public UninstallGuard(Func<IReadOnlyList<GameRecord>> games, Action<GameRecord, string> onUninstallerStarted)
    {
        _games = games;
        _onUninstallerStarted = onUninstallerStarted;
        _timer = new Timer(_ => Poll(), null, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1500));
    }

    // unins000.exe (Inno) immediately relaunches itself from %TEMP% as "_iuXXXX.tmp" with /SECONDPHASE="<game>\unins000.exe";
    // NSIS uninstallers run as %TEMP%\~nsuA.tmp\Au_.exe with _?=<install dir>.
    private static bool LooksLikeUninstaller(string name) =>
        name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || name.StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Au_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("_iu", StringComparison.OrdinalIgnoreCase); // "_iu14D2N.tmp" (.NET may or may not strip ".tmp")

    private void Poll()
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (!LooksLikeUninstaller(p.ProcessName) || _seenPids.Contains(p.Id)) continue;
                    _seenPids.Add(p.Id);
                    var hints = new List<string>();
                    if (ImagePath(p.Id) is { } exe) hints.Add(exe);
                    if (CommandLine(p.Id) is { } cmd) hints.Add(cmd);
                    var games = _games();
                    var game = games.FirstOrDefault(g => g.InstallPath is { } ip && hints.Any(h => MentionsFolder(h, ip)));
                    if (game is not null) _onUninstallerStarted(game, string.Join(" | ", hints));
                }
            }
            if (_seenPids.Count > 500) _seenPids.Clear();
        }
        catch (Exception ex) { Log.Warn("Uninstall guard: " + ex.Message); }
    }

    private static bool MentionsFolder(string text, string installPath)
    {
        string ip = installPath.TrimEnd('\\');
        int i = text.IndexOf(ip, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;
        int end = i + ip.Length;
        return end == text.Length || text[end] is '\\' or '"' or ' ';
    }

    private static string? CommandLine(int pid)
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (var o in s.Get()) using (o) return o["CommandLine"] as string;
        }
        catch { }
        return null;
    }

    private static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    public void Dispose() => _timer.Dispose();
}


