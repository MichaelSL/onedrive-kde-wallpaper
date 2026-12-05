// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OneDriveWallpaper.Index;

/// <summary>SQLite-backed index of OneDrive folders, items and deduplicated photos. Thread-safe.</summary>
public sealed partial class IndexStore : IDisposable
{
    private const string Iso = "O";

    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public IndexStore(string dbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _db = Open(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        Exec("PRAGMA journal_mode = WAL");
        Initialize();
    }

    private IndexStore()
    {
        _db = Open("Data Source=:memory:");
        Initialize();
    }

    public static IndexStore OpenInMemory() => new();

    private static SqliteConnection Open(string connectionString)
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }

    private void Initialize()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS folders(id TEXT PRIMARY KEY, name TEXT NOT NULL, parent_id TEXT, deleted INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_folders_parent ON folders(parent_id);
            CREATE TABLE IF NOT EXISTS photos(id INTEGER PRIMARY KEY, hash TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS items(
                id TEXT PRIMARY KEY, photo_id INTEGER NOT NULL REFERENCES photos(id), parent_id TEXT, name TEXT NOT NULL,
                mime TEXT, width INTEGER, height INTEGER, exif_taken_date TEXT, taken_date TEXT, created_at TEXT NOT NULL,
                has_camera INTEGER NOT NULL DEFAULT 0, size INTEGER NOT NULL DEFAULT 0, rel_path TEXT, deleted INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_items_photo ON items(photo_id);
            CREATE INDEX IF NOT EXISTS ix_items_parent ON items(parent_id);
            CREATE TABLE IF NOT EXISTS exclusions(photo_id INTEGER PRIMARY KEY, at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS shown(photo_id INTEGER NOT NULL, slot_id TEXT NOT NULL, at TEXT NOT NULL, epoch INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_shown_slot ON shown(slot_id);
            CREATE TABLE IF NOT EXISTS slots(
                id TEXT PRIMARY KEY, interval_min INTEGER, width INTEGER, height INTEGER, current_photo INTEGER,
                current_on_this_day INTEGER NOT NULL DEFAULT 0, shown_since TEXT, next_photo INTEGER, last_seen TEXT);
            CREATE TABLE IF NOT EXISTS cache_entries(file TEXT PRIMARY KEY, photo_id INTEGER, bytes INTEGER NOT NULL, last_access TEXT NOT NULL);
            PRAGMA user_version = 1;
            """);
    }

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Cmd(string sql, (string, object?)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private object? Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        var r = cmd.ExecuteScalar();
        return r is DBNull ? null : r;
    }

    private string? GetMeta(string key) => Scalar("SELECT value FROM meta WHERE key = $k", ("$k", key)) as string;

    private void SetMeta(string key, string? value)
    {
        if (value is null) Exec("DELETE FROM meta WHERE key = $k", ("$k", key));
        else Exec("INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v", ("$k", key), ("$v", value));
    }

    public void SetRoot(string rootFolderId) { lock (_lock) SetMeta("root", rootFolderId); }

    public string? GetRoot() { lock (_lock) return GetMeta("root"); }

    public string? GetDeltaLink() { lock (_lock) return GetMeta("delta_link"); }

    public void SetDeltaLink(string? link) { lock (_lock) SetMeta("delta_link", link); }

    public void UpsertFolder(string id, string name, string? parentId)
    {
        lock (_lock)
            Exec("""
                INSERT INTO folders(id, name, parent_id, deleted) VALUES($id, $n, $p, 0)
                ON CONFLICT(id) DO UPDATE SET name = $n, parent_id = $p, deleted = 0
                """, ("$id", id), ("$n", name), ("$p", parentId));
    }

    public void UpsertItem(DriveItemRecord item)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            Exec("INSERT OR IGNORE INTO photos(hash) VALUES($h)", ("$h", item.Hash));
            var photoId = (long)Scalar("SELECT id FROM photos WHERE hash = $h", ("$h", item.Hash))!;
            Exec("""
                INSERT INTO items(id, photo_id, parent_id, name, mime, width, height, exif_taken_date, created_at, has_camera, size, deleted)
                VALUES($id, $ph, $p, $n, $m, $w, $ht, $x, $c, $cam, $s, 0)
                ON CONFLICT(id) DO UPDATE SET photo_id = $ph, parent_id = $p, name = $n, mime = $m, width = $w, height = $ht,
                    exif_taken_date = $x, created_at = $c, has_camera = $cam, size = $s, deleted = 0
                """,
                ("$id", item.Id), ("$ph", photoId), ("$p", item.ParentId), ("$n", item.Name), ("$m", item.MimeType),
                ("$w", item.Width), ("$ht", item.Height), ("$x", item.TakenDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ("$c", item.CreatedAt.ToString(Iso, CultureInfo.InvariantCulture)), ("$cam", item.HasCamera ? 1 : 0), ("$s", item.Size));
            tx.Commit();
        }
    }

    public void MarkDeleted(string id)
    {
        lock (_lock)
        {
            Exec("UPDATE items SET deleted = 1 WHERE id = $id", ("$id", id));
            Exec("UPDATE folders SET deleted = 1 WHERE id = $id", ("$id", id));
        }
    }

    public void RebuildPaths()
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            Exec("UPDATE items SET rel_path = NULL");
            var root = GetMeta("root");
            if (root is not null)
            {
                Exec("""
                    WITH RECURSIVE tree(id, path) AS (
                        SELECT $root, ''
                        UNION ALL
                        SELECT f.id, tree.path || f.name || '/' FROM folders f JOIN tree ON f.parent_id = tree.id WHERE f.deleted = 0)
                    UPDATE items SET rel_path = (SELECT tree.path FROM tree WHERE tree.id = items.parent_id) || items.name
                    WHERE items.deleted = 0 AND items.parent_id IN (SELECT id FROM tree)
                    """, ("$root", root));
            }

            var updates = new List<(string Id, string? Date)>();
            using (var cmd = Cmd("SELECT id, exif_taken_date, rel_path, created_at FROM items", []))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var exif = r.IsDBNull(1) ? null : r.GetString(1);
                    var rel = r.IsDBNull(2) ? null : r.GetString(2);
                    var created = DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    var date = exif ?? DateFromPath(rel)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        ?? DateOnly.FromDateTime(created.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    updates.Add((r.GetString(0), date));
                }
            }
            foreach (var (id, date) in updates)
                Exec("UPDATE items SET taken_date = $d WHERE id = $id", ("$d", date), ("$id", id));
            tx.Commit();
        }
    }

    private static DateOnly? DateFromPath(string? rel)
    {
        if (rel is null) return null;
        var m = DatePrefix().Match(rel);
        return m.Success && DateOnly.TryParseExact(m.Groups[1].Value + "-" + m.Groups[2].Value + "-" + m.Groups[3].Value,
            "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    [GeneratedRegex(@"^(\d{4})/(\d{2})/(\d{2})/")]
    private static partial Regex DatePrefix();

    public void ResetIndex()
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            Exec("DELETE FROM items");
            Exec("DELETE FROM folders");
            SetMeta("delta_link", null);
            tx.Commit();
        }
    }

    private const string RepresentativeFilter = """
        i.deleted = 0 AND i.rel_path IS NOT NULL AND i.taken_date IS NOT NULL
        AND i.id = (SELECT MIN(i2.id) FROM items i2 WHERE i2.photo_id = i.photo_id AND i2.deleted = 0 AND i2.rel_path IS NOT NULL)
        """;

    public IReadOnlyList<EligibleCandidate> GetCandidates()
    {
        lock (_lock)
        {
            var list = new List<EligibleCandidate>();
            using var cmd = Cmd($"""
                SELECT i.photo_id, i.id, i.rel_path, i.taken_date, i.width, i.height, i.has_camera FROM items i
                WHERE {RepresentativeFilter} AND i.photo_id NOT IN (SELECT photo_id FROM exclusions)
                ORDER BY i.photo_id
                """, []);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new EligibleCandidate(
                    r.GetInt64(0), r.GetString(1), r.GetString(2),
                    DateOnly.ParseExact(r.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.GetInt64(6) != 0));
            return list;
        }
    }

    /// <summary>Indexed = distinct photos with a live item under the root (excluded ones included); Excluded = exclusion rows.</summary>
    public (int Indexed, int Excluded) GetCounts()
    {
        lock (_lock)
        {
            var indexed = Convert.ToInt32(Scalar("SELECT COUNT(DISTINCT photo_id) FROM items WHERE deleted = 0 AND rel_path IS NOT NULL"));
            var excluded = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM exclusions"));
            return (indexed, excluded);
        }
    }

    public void Exclude(long photoId)
    {
        lock (_lock)
            Exec("INSERT OR IGNORE INTO exclusions(photo_id, at) VALUES($p, $a)",
                ("$p", photoId), ("$a", DateTimeOffset.UtcNow.ToString(Iso, CultureInfo.InvariantCulture)));
    }

    public int ResetExclusions()
    {
        lock (_lock)
        {
            using var cmd = Cmd("DELETE FROM exclusions", []);
            return cmd.ExecuteNonQuery();
        }
    }

    public string? GetItemIdForPhoto(long photoId)
    {
        lock (_lock)
            return Scalar("SELECT MIN(id) FROM items WHERE photo_id = $p AND deleted = 0 AND rel_path IS NOT NULL", ("$p", photoId)) as string;
    }
}
