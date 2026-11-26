using Microsoft.Data.Sqlite;

namespace AchievementVault.Core;

/// <summary>
/// Permanent local store (SQLite). Nothing is ever deleted when a game is uninstalled:
/// the game just gets Installed = false.
/// </summary>
public sealed class VaultDb
{
    private readonly string _cs;
    private readonly object _writeGate = new();

    public VaultDb(string path)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Cache = SqliteCacheMode.Shared }.ToString();
        Migrate();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        using var p = c.CreateCommand();
        p.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        p.ExecuteNonQuery();
        return c;
    }

    private void Migrate()
    {
        using var c = Open();
        Exec(c, """
            CREATE TABLE IF NOT EXISTS games(
              id TEXT PRIMARY KEY, name TEXT NOT NULL, source TEXT NOT NULL,
              install_path TEXT, exe_path TEXT, steam_appid INTEGER, store_id TEXT,
              profile_id TEXT, save_paths TEXT, installed INTEGER NOT NULL DEFAULT 1,
              added_at TEXT NOT NULL, last_seen_at TEXT, last_played_at TEXT, header_url TEXT,
              hidden_from_library INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS achievements(
              game_id TEXT NOT NULL REFERENCES games(id), api_name TEXT NOT NULL,
              name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '', hidden INTEGER NOT NULL DEFAULT 0,
              icon_url TEXT, icon_gray_url TEXT, global_pct REAL, sort INTEGER NOT NULL DEFAULT 0,
              PRIMARY KEY(game_id, api_name));
            CREATE TABLE IF NOT EXISTS unlocks(
              game_id TEXT NOT NULL REFERENCES games(id), api_name TEXT NOT NULL,
              unlocked_at TEXT NOT NULL, source TEXT NOT NULL,
              PRIMARY KEY(game_id, api_name));
            CREATE TABLE IF NOT EXISTS progress(
              game_id TEXT NOT NULL REFERENCES games(id), api_name TEXT NOT NULL,
              current REAL NOT NULL, target REAL NOT NULL, detail TEXT, updated_at TEXT NOT NULL,
              PRIMARY KEY(game_id, api_name));
            CREATE TABLE IF NOT EXISTS save_backups(
              id INTEGER PRIMARY KEY AUTOINCREMENT, game_id TEXT NOT NULL REFERENCES games(id),
              created_at TEXT NOT NULL, folder TEXT NOT NULL, file_count INTEGER NOT NULL,
              total_bytes INTEGER NOT NULL, hash TEXT NOT NULL, note TEXT);
            CREATE INDEX IF NOT EXISTS ix_backups_game ON save_backups(game_id, created_at);
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
            """);
        // Steam moved achievement icons to a new CDN path; rewrite any old URLs.
        Exec(c, "UPDATE achievements SET icon_url=REPLACE(icon_url,$old,$new), icon_gray_url=REPLACE(icon_gray_url,$old,$new) WHERE icon_url LIKE $like OR icon_gray_url LIKE $like",
            ("$old", Online.SteamCatalog.OldIconBase), ("$new", Online.SteamCatalog.IconBase), ("$like", Online.SteamCatalog.OldIconBase + "%"));
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static string Iso(DateTime d) => d.ToUniversalTime().ToString("o");
    private static DateTime FromIso(string s) => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind).ToLocalTime();
    private static DateTime? FromIsoN(object o) => o is string s && s.Length > 0 ? FromIso(s) : null;

    // ---------------- games ----------------

    public void UpsertGame(GameRecord g)
    {
        lock (_writeGate)
        {
            using var c = Open();
            Exec(c, """
                INSERT INTO games(id,name,source,install_path,exe_path,steam_appid,store_id,profile_id,save_paths,installed,added_at,last_seen_at,last_played_at,header_url)
                VALUES($id,$name,$src,$ip,$exe,$app,$store,$prof,$saves,$inst,$added,$seen,$played,$hdr)
                ON CONFLICT(id) DO UPDATE SET
                  name=excluded.name, source=excluded.source,
                  install_path=COALESCE(excluded.install_path, games.install_path),
                  exe_path=COALESCE(excluded.exe_path, games.exe_path),
                  steam_appid=COALESCE(excluded.steam_appid, games.steam_appid),
                  store_id=COALESCE(excluded.store_id, games.store_id),
                  profile_id=COALESCE(excluded.profile_id, games.profile_id),
                  save_paths=COALESCE(excluded.save_paths, games.save_paths),
                  installed=excluded.installed,
                  last_seen_at=COALESCE(excluded.last_seen_at, games.last_seen_at),
                  last_played_at=COALESCE(excluded.last_played_at, games.last_played_at),
                  header_url=COALESCE(excluded.header_url, games.header_url)
                """,
                ("$id", g.Id), ("$name", g.Name), ("$src", g.Source.ToString()), ("$ip", g.InstallPath), ("$exe", g.ExePath),
                ("$app", g.SteamAppId), ("$store", g.StoreId), ("$prof", g.ProfileId), ("$saves", g.SavePathsJson),
                ("$inst", g.Installed ? 1 : 0), ("$added", Iso(g.AddedAt == default ? DateTime.Now : g.AddedAt)),
                ("$seen", g.LastSeenAt is { } s ? Iso(s) : null), ("$played", g.LastPlayedAt is { } p ? Iso(p) : null),
                ("$hdr", g.HeaderImageUrl));
        }
    }

    public void SetSteamAppId(string gameId, int? appId)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET steam_appid=$a WHERE id=$id", ("$a", appId), ("$id", gameId)); }
    }

    public void SetSavePaths(string gameId, string? json)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET save_paths=$s WHERE id=$id", ("$s", json), ("$id", gameId)); }
    }

    public void SetHeaderImage(string gameId, string url)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET header_url=$u WHERE id=$id", ("$u", url), ("$id", gameId)); }
    }

    public void MarkInstalled(string gameId, bool installed)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET installed=$i WHERE id=$id", ("$i", installed ? 1 : 0), ("$id", gameId)); }
    }

    public void TouchPlayed(string gameId, DateTime when)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET last_played_at=$t WHERE id=$id", ("$t", Iso(when)), ("$id", gameId)); }
    }

    public void SetHiddenFromLibrary(string gameId, bool hidden)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "UPDATE games SET hidden_from_library=$h WHERE id=$id", ("$h", hidden ? 1 : 0), ("$id", gameId)); }
    }

    public List<GameRecord> GetGames(bool includeHidden = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,source,install_path,exe_path,steam_appid,store_id,profile_id,save_paths,installed,added_at,last_seen_at,last_played_at,header_url FROM games"
                          + (includeHidden ? "" : " WHERE hidden_from_library=0") + " ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<GameRecord>();
        while (r.Read())
        {
            list.Add(new GameRecord
            {
                Id = r.GetString(0), Name = r.GetString(1),
                Source = Enum.TryParse<GameSource>(r.GetString(2), out var s) ? s : GameSource.Standalone,
                InstallPath = r.IsDBNull(3) ? null : r.GetString(3), ExePath = r.IsDBNull(4) ? null : r.GetString(4),
                SteamAppId = r.IsDBNull(5) ? null : r.GetInt32(5), StoreId = r.IsDBNull(6) ? null : r.GetString(6),
                ProfileId = r.IsDBNull(7) ? null : r.GetString(7), SavePathsJson = r.IsDBNull(8) ? null : r.GetString(8),
                Installed = r.GetInt32(9) == 1, AddedAt = FromIso(r.GetString(10)),
                LastSeenAt = FromIsoN(r.GetValue(11)), LastPlayedAt = FromIsoN(r.GetValue(12)),
                HeaderImageUrl = r.IsDBNull(13) ? null : r.GetString(13),
            });
        }
        return list;
    }

    public GameRecord? GetGame(string id) => GetGames(includeHidden: true).FirstOrDefault(g => g.Id == id);

    // ---------------- achievements ----------------

    public void ReplaceAchievementDefs(string gameId, IEnumerable<AchievementDef> defs)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var d in defs)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO achievements(game_id,api_name,name,description,hidden,icon_url,icon_gray_url,global_pct,sort)
                    VALUES($g,$a,$n,$d,$h,$i,$ig,$p,$s)
                    ON CONFLICT(game_id,api_name) DO UPDATE SET name=excluded.name, description=excluded.description,
                      hidden=excluded.hidden, icon_url=excluded.icon_url, icon_gray_url=excluded.icon_gray_url,
                      global_pct=excluded.global_pct, sort=excluded.sort
                    """;
                cmd.Parameters.AddWithValue("$g", gameId);
                cmd.Parameters.AddWithValue("$a", d.ApiName);
                cmd.Parameters.AddWithValue("$n", d.Name);
                cmd.Parameters.AddWithValue("$d", d.Description ?? "");
                cmd.Parameters.AddWithValue("$h", d.Hidden ? 1 : 0);
                cmd.Parameters.AddWithValue("$i", (object?)d.IconUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ig", (object?)d.IconGrayUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$p", (object?)d.GlobalPercent ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$s", d.Sort);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<AchievementDef> GetAchievementDefs(string gameId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT api_name,name,description,hidden,icon_url,icon_gray_url,global_pct,sort FROM achievements WHERE game_id=$g ORDER BY sort";
        cmd.Parameters.AddWithValue("$g", gameId);
        using var r = cmd.ExecuteReader();
        var list = new List<AchievementDef>();
        while (r.Read())
            list.Add(new AchievementDef
            {
                GameId = gameId, ApiName = r.GetString(0), Name = r.GetString(1), Description = r.GetString(2),
                Hidden = r.GetInt32(3) == 1, IconUrl = r.IsDBNull(4) ? null : r.GetString(4),
                IconGrayUrl = r.IsDBNull(5) ? null : r.GetString(5), GlobalPercent = r.IsDBNull(6) ? null : r.GetDouble(6),
                Sort = r.GetInt32(7),
            });
        return list;
    }

    /// <summary>Records an unlock if not already recorded. Returns true if it was new.</summary>
    public bool AddUnlock(string gameId, string apiName, DateTime when, UnlockSource source)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO unlocks(game_id,api_name,unlocked_at,source) VALUES($g,$a,$t,$s)";
            cmd.Parameters.AddWithValue("$g", gameId);
            cmd.Parameters.AddWithValue("$a", apiName);
            cmd.Parameters.AddWithValue("$t", Iso(when));
            cmd.Parameters.AddWithValue("$s", source.ToString());
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Only manual unlocks can be removed; decoded unlocks are permanent history.</summary>
    public bool RemoveManualUnlock(string gameId, string apiName)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM unlocks WHERE game_id=$g AND api_name=$a AND source='Manual'";
            cmd.Parameters.AddWithValue("$g", gameId);
            cmd.Parameters.AddWithValue("$a", apiName);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public List<UnlockRecord> GetUnlocks(string? gameId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT game_id,api_name,unlocked_at,source FROM unlocks" + (gameId is null ? "" : " WHERE game_id=$g") + " ORDER BY unlocked_at DESC";
        if (gameId is not null) cmd.Parameters.AddWithValue("$g", gameId);
        using var r = cmd.ExecuteReader();
        var list = new List<UnlockRecord>();
        while (r.Read())
            list.Add(new UnlockRecord
            {
                GameId = r.GetString(0), ApiName = r.GetString(1), UnlockedAt = FromIso(r.GetString(2)),
                Source = Enum.TryParse<UnlockSource>(r.GetString(3), out var s) ? s : UnlockSource.SaveDecoder,
            });
        return list;
    }

    public void UpsertProgress(IEnumerable<ProgressRecord> items)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var p in items)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO progress(game_id,api_name,current,target,detail,updated_at) VALUES($g,$a,$c,$t,$d,$u)
                    ON CONFLICT(game_id,api_name) DO UPDATE SET current=excluded.current, target=excluded.target, detail=excluded.detail, updated_at=excluded.updated_at
                    """;
                cmd.Parameters.AddWithValue("$g", p.GameId);
                cmd.Parameters.AddWithValue("$a", p.ApiName);
                cmd.Parameters.AddWithValue("$c", p.Current);
                cmd.Parameters.AddWithValue("$t", p.Target);
                cmd.Parameters.AddWithValue("$d", (object?)p.Detail ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$u", Iso(DateTime.Now));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<ProgressRecord> GetProgress(string gameId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT api_name,current,target,detail FROM progress WHERE game_id=$g";
        cmd.Parameters.AddWithValue("$g", gameId);
        using var r = cmd.ExecuteReader();
        var list = new List<ProgressRecord>();
        while (r.Read())
            list.Add(new ProgressRecord { GameId = gameId, ApiName = r.GetString(0), Current = r.GetDouble(1), Target = r.GetDouble(2), Detail = r.IsDBNull(3) ? null : r.GetString(3) });
        return list;
    }

    public List<AchievementView> GetAchievementViews(string gameId)
    {
        var unlocks = GetUnlocks(gameId).ToDictionary(u => u.ApiName);
        var prog = GetProgress(gameId).ToDictionary(p => p.ApiName);
        var defs = GetAchievementDefs(gameId);
        var views = defs.Select(d => new AchievementView
        {
            Def = d,
            Unlock = unlocks.GetValueOrDefault(d.ApiName),
            Progress = prog.GetValueOrDefault(d.ApiName),
        }).ToList();
        // Unlocks whose name isn't in the official list (e.g. a release that renamed achievements) are kept and shown too.
        var known = defs.Select(d => d.ApiName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int sort = defs.Count;
        foreach (var u in unlocks.Values.Where(u => !known.Contains(u.ApiName)))
            views.Add(new AchievementView
            {
                Def = new AchievementDef { GameId = gameId, ApiName = u.ApiName, Name = u.ApiName.Replace('_', ' '), Description = "Recorded on this PC, but this name isn't in the official achievement list.", Sort = sort++ },
                Unlock = u,
            });
        return views;
    }

    public List<GameSummary> GetSummaries()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT g.id,
              (SELECT COUNT(*) FROM achievements a WHERE a.game_id=g.id),
              (SELECT COUNT(*) FROM unlocks u WHERE u.game_id=g.id AND EXISTS(SELECT 1 FROM achievements a WHERE a.game_id=u.game_id AND a.api_name=u.api_name)),
              (SELECT MAX(unlocked_at) FROM unlocks u WHERE u.game_id=g.id)
            FROM games g WHERE g.hidden_from_library=0
            """;
        var counts = new Dictionary<string, (int, int, DateTime?)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                counts[r.GetString(0)] = (r.GetInt32(1), r.GetInt32(2), FromIsoN(r.GetValue(3)));
        return GetGames().Select(g =>
        {
            var (t, u, l) = counts.GetValueOrDefault(g.Id);
            return new GameSummary { Game = g, Total = t, Unlocked = u, LastUnlock = l };
        }).ToList();
    }

    // ---------------- save backups ----------------

    public long AddBackup(SaveBackupRecord b)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO save_backups(game_id,created_at,folder,file_count,total_bytes,hash,note) VALUES($g,$t,$f,$n,$b,$h,$note); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$g", b.GameId);
            cmd.Parameters.AddWithValue("$t", Iso(b.CreatedAt));
            cmd.Parameters.AddWithValue("$f", b.Folder);
            cmd.Parameters.AddWithValue("$n", b.FileCount);
            cmd.Parameters.AddWithValue("$b", b.TotalBytes);
            cmd.Parameters.AddWithValue("$h", b.Hash);
            cmd.Parameters.AddWithValue("$note", (object?)b.Note ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public List<SaveBackupRecord> GetBackups(string gameId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,created_at,folder,file_count,total_bytes,hash,note FROM save_backups WHERE game_id=$g ORDER BY created_at DESC";
        cmd.Parameters.AddWithValue("$g", gameId);
        using var r = cmd.ExecuteReader();
        var list = new List<SaveBackupRecord>();
        while (r.Read())
            list.Add(new SaveBackupRecord
            {
                Id = r.GetInt64(0), GameId = gameId, CreatedAt = FromIso(r.GetString(1)), Folder = r.GetString(2),
                FileCount = r.GetInt32(3), TotalBytes = r.GetInt64(4), Hash = r.GetString(5), Note = r.IsDBNull(6) ? null : r.GetString(6),
            });
        return list;
    }

    public void DeleteBackupRow(long id)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "DELETE FROM save_backups WHERE id=$id", ("$id", id)); }
    }

    public string? GetMeta(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        lock (_writeGate) { using var c = Open(); Exec(c, "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value)); }
    }
}


