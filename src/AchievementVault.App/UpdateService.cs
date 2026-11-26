using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AchievementVault.Core;

namespace AchievementVault.App;

public sealed record UpdateInfo(Version Version, string Tag, string ZipUrl, string? Sha256Url, string ReleaseUrl, string Notes);

/// <summary>
/// Checks this project's GitHub releases and installs newer versions in place.
/// The release workflow publishes AchievementVault-&lt;tag&gt;-win-x64.zip plus a .sha256 file; the download is
/// verified against it before anything is replaced.
/// </summary>
public static class UpdateService
{
    public const string Repo = "Tis-Emman/AchievementVault";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementVault-Updater");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public static Version CurrentVersion
    {
        get
        {
            var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var core = info?.Split('+', '-')[0];
            return Version.TryParse(core, out var v) ? v : Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0);
        }
    }

    /// <summary>Running from a build output folder (bin\Debug, bin\Release): never self-replace there.</summary>
    public static bool IsDevBuild => AppContext.BaseDirectory.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase);

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct));
        var r = doc.RootElement;
        string tag = r.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Normalize(CurrentVersion)) return null;

        string? zip = null, sha = null;
        foreach (var a in r.GetProperty("assets").EnumerateArray())
        {
            string name = a.GetProperty("name").GetString() ?? "";
            string url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) zip = url;
            else if (name.EndsWith("-win-x64.zip.sha256", StringComparison.OrdinalIgnoreCase)) sha = url;
        }
        if (zip is null) return null;
        return new UpdateInfo(latest, tag, zip, sha, r.GetProperty("html_url").GetString() ?? "",
            r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "");
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>
    /// Downloads and verifies the update, then starts a helper that waits for this process to exit,
    /// copies the new files over the install folder and restarts the app. Returns when the helper is running.
    /// </summary>
    public static async Task InstallAsync(UpdateInfo update, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!update.ZipUrl.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to download an update from an unexpected location.");

        string work = Path.Combine(Path.GetTempPath(), "AchievementVault-update-" + update.Tag);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        string zip = Path.Combine(work, "update.zip");

        progress?.Report($"Downloading {update.Tag}…");
        await using (var s = await Http.GetStreamAsync(update.ZipUrl, ct))
        await using (var f = File.Create(zip))
            await s.CopyToAsync(f, ct);

        if (update.Sha256Url is not null)
        {
            progress?.Report("Verifying download…");
            string expected = (await Http.GetStringAsync(update.Sha256Url, ct)).Trim().Split(' ', '\t')[0];
            string actual;
            await using (var f = File.OpenRead(zip)) actual = Convert.ToHexString(await SHA256.HashDataAsync(f, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The downloaded update failed its checksum check, so it was not installed.");
        }
        else Log.Warn("Update has no .sha256 file; installing without checksum verification.");

        progress?.Report("Unpacking…");
        string staged = Path.Combine(work, "files");
        ZipFile.ExtractToDirectory(zip, staged);
        if (!File.Exists(Path.Combine(staged, "AchievementVault.exe")))
            throw new InvalidOperationException("The update package doesn't contain AchievementVault.exe.");

        string installDir = AppContext.BaseDirectory.TrimEnd('\\');
        string exe = Path.Combine(installDir, "AchievementVault.exe");
        int pid = Environment.ProcessId;
        string script = Path.Combine(work, "apply-update.cmd");
        File.WriteAllText(script, $"""
            @echo off
            rem Wait for Achievement Vault to exit, copy the new version in, restart it.
            :wait
            tasklist /FI "PID eq {pid}" 2>nul | find "{pid}" >nul && (timeout /t 1 /nobreak >nul & goto wait)
            robocopy "{staged}" "{installDir}" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul
            start "" "{exe}"
            """);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        Log.Info($"Update {update.Tag} staged; restarting to apply it.");
    }
}
