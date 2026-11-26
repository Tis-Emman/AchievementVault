using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AchievementVault.Core.Saves;

/// <summary>
/// Versioned save backups. Each backup is a folder:
///   saves/&lt;gameId&gt;/&lt;yyyyMMdd-HHmmss&gt;/&lt;n&gt;/...   (copy of save location n)
///   saves/&lt;gameId&gt;/&lt;yyyyMMdd-HHmmss&gt;/backup.json  (where each location came from)
/// A new backup is only made when the save content actually changed.
/// </summary>
public sealed class SaveBackupService
{
    private readonly VaultPaths _paths;
    private readonly VaultDb _db;

    public SaveBackupService(VaultPaths paths, VaultDb db) { _paths = paths; _db = db; }

    private sealed record BackupManifest(string GameId, DateTime CreatedAt, List<BackupLocation> Locations);
    private sealed record BackupLocation(int Index, string OriginalPath, bool IsDirectory, bool IsRegistry = false);

    /// <summary>Back up the given save locations if their content changed since the last backup.</summary>
    public SaveBackupRecord? BackupIfChanged(GameRecord game, int keep, long maxBytes = long.MaxValue, string? note = null)
    {
        var locations = game.SavePaths.Where(p => RegistrySaves.IsRegistry(p) ? RegistrySaves.Exists(p) : Directory.Exists(p) || File.Exists(p)).ToList();
        if (locations.Count == 0) return null;

        // Registry keys are exported to .reg files first so they can be hashed and stored like any other file.
        string staging = Path.Combine(Path.GetTempPath(), "vault-reg-" + Guid.NewGuid().ToString("N")[..8]);
        var regExports = new Dictionary<int, string>();
        for (int i = 0; i < locations.Count; i++)
        {
            if (!RegistrySaves.IsRegistry(locations[i])) continue;
            Directory.CreateDirectory(staging);
            var file = Path.Combine(staging, $"{i}.reg");
            if (RegistrySaves.Export(locations[i], file)) regExports[i] = file;
        }
        try
        {
        var hashInputs = locations.Select((p, i) => regExports.TryGetValue(i, out var r) ? r : p).Where((p, i) => !RegistrySaves.IsRegistry(p)).ToList();
        string hash = HashLocations(hashInputs, out int fileCount, out long bytes);
        if (fileCount == 0) return null;
        var last = _db.GetBackups(game.Id).FirstOrDefault();
        if (last is not null && last.Hash == hash && note is null) return null;

        var now = DateTime.Now;
        string folder = Path.Combine(_paths.SaveBackups, game.Id, now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(folder);
        var manifest = new BackupManifest(game.Id, now, new());
        for (int i = 0; i < locations.Count; i++)
        {
            string src = locations[i];
            string dst = Path.Combine(folder, i.ToString());
            if (RegistrySaves.IsRegistry(src))
            {
                if (!regExports.TryGetValue(i, out var exported)) continue;
                Directory.CreateDirectory(dst);
                File.Copy(exported, Path.Combine(dst, "registry.reg"));
                manifest.Locations.Add(new BackupLocation(i, src, false, IsRegistry: true));
                continue;
            }
            bool isDir = Directory.Exists(src);
            if (isDir) CopyDirectory(src, dst);
            else { Directory.CreateDirectory(dst); CopyShared(src, Path.Combine(dst, Path.GetFileName(src))); }
            manifest.Locations.Add(new BackupLocation(i, src, isDir));
        }
        File.WriteAllText(Path.Combine(folder, "backup.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        var rec = new SaveBackupRecord { GameId = game.Id, CreatedAt = now, Folder = folder, FileCount = fileCount, TotalBytes = bytes, Hash = hash, Note = note };
        rec.Id = _db.AddBackup(rec);
        Prune(game.Id, keep, maxBytes);
        Log.Info($"Backed up {fileCount} save file(s) for {game.Name} ({bytes / 1024} KB)");
        return rec;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    /// <summary>Restores a backup to the original locations. The current saves are backed up first.</summary>
    public void Restore(GameRecord game, SaveBackupRecord backup)
    {
        var manifestPath = Path.Combine(backup.Folder, "backup.json");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath))
                       ?? throw new InvalidOperationException("Backup manifest is unreadable.");

        BackupIfChanged(game, int.MaxValue, long.MaxValue, note: $"Automatic safety copy before restoring {backup.CreatedAt:g}");

        foreach (var loc in manifest.Locations)
        {
            string src = Path.Combine(backup.Folder, loc.Index.ToString());
            if (loc.IsRegistry)
            {
                var reg = Path.Combine(src, "registry.reg");
                if (File.Exists(reg) && !RegistrySaves.Import(reg)) Log.Warn($"Registry import failed for {loc.OriginalPath}");
                continue;
            }
            if (loc.IsDirectory)
            {
                Directory.CreateDirectory(loc.OriginalPath);
                CopyDirectory(src, loc.OriginalPath);
            }
            else
            {
                var file = Directory.EnumerateFiles(src).FirstOrDefault();
                if (file is null) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(loc.OriginalPath)!);
                File.Copy(file, loc.OriginalPath, overwrite: true);
            }
        }
        Log.Info($"Restored {game.Name} saves from {backup.CreatedAt:g}");
    }

    /// <summary>
    /// Keep the newest <paramref name="keep"/> backups plus one per day for older ones, then trim the oldest
    /// until the game fits in <paramref name="maxBytes"/>. The newest backup and restore safety copies are never pruned.
    /// </summary>
    private void Prune(string gameId, int keep, long maxBytes)
    {
        var all = _db.GetBackups(gameId); // newest first
        var keepSet = new HashSet<long>(all.Take(keep).Select(b => b.Id));
        foreach (var day in all.Skip(keep).GroupBy(b => b.CreatedAt.Date))
            keepSet.Add(day.First().Id);

        var doomed = all.Where(b => !keepSet.Contains(b.Id) && !IsSafetyCopy(b)).ToList();
        long total = all.Where(b => !doomed.Contains(b)).Sum(b => b.TotalBytes);
        foreach (var b in all.Skip(1).Reverse()) // oldest first, never the newest
        {
            if (total <= maxBytes) break;
            if (doomed.Contains(b) || IsSafetyCopy(b)) continue;
            doomed.Add(b);
            total -= b.TotalBytes;
        }
        foreach (var b in doomed)
        {
            try { if (Directory.Exists(b.Folder)) Directory.Delete(b.Folder, recursive: true); _db.DeleteBackupRow(b.Id); }
            catch (Exception ex) { Log.Warn($"Could not prune backup {b.Folder}: {ex.Message}"); }
        }
    }

    private static bool IsSafetyCopy(SaveBackupRecord b) => b.Note?.Contains("safety copy", StringComparison.OrdinalIgnoreCase) == true;

    private static string HashLocations(List<string> locations, out int fileCount, out long bytes)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        fileCount = 0; bytes = 0;
        foreach (var loc in locations)
        {
            IEnumerable<string> files = Directory.Exists(loc)
                ? Directory.EnumerateFiles(loc, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                : new[] { loc };
            foreach (var f in files)
            {
                byte[] content;
                try { content = NrbfReader.ReadShared(f); } catch { continue; }
                sha.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(Path.GetDirectoryName(loc) ?? loc, f).ToLowerInvariant()));
                sha.AppendData(SHA256.HashData(content));
                fileCount++; bytes += content.Length;
            }
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            string target = Path.Combine(dst, Path.GetRelativePath(src, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyShared(f, target);
        }
    }

    private static void CopyShared(string src, string dst) => File.WriteAllBytes(dst, NrbfReader.ReadShared(src));
}


