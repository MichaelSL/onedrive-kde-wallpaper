// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OneDriveWallpaper.Index;

/// <summary>SQLite-backed index of OneDrive folders, items and deduplicated photos. Thread-safe.</summary>
public sealed class IndexStore : IDisposable
{
    private const string Iso = "O";

    private readonly SqliteConnection _db;
    private readonly object _lock = new();
    private readonly Dictionary<string, SqliteCommand> _cached = [];
    private Batch? _batch;
    private SqliteTransaction? _tx;
    private long _generation;
    private long _candidateScans;

    /// <summary>
    /// Changes whenever the candidate set may have changed (items, paths, exclusions), so callers can cache the
    /// result of <see cref="GetCandidates"/>.
    /// </summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>How many times <see cref="GetCandidates"/> ran (a full scan); for tests and diagnostics.</summary>
    public long CandidateScans => Interlocked.Read(ref _candidateScans);

    private void Bump() => Interlocked.Increment(ref _generation);

    public IndexStore(string dbPath)
    {
        // The index reveals folder and file names: keep it private (SQLite gives -wal/-shm the database file's mode).
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (new FileStream(dbPath, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, UnixCreateMode = privateFile }))
        {
        }
        if (File.GetUnixFileMode(dbPath) != privateFile) File.SetUnixFileMode(dbPath, privateFile);
        _db = Open(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        Exec("PRAGMA journal_mode = WAL");
        Exec("PRAGMA synchronous = NORMAL");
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
        lock (_lock)
        {
            foreach (var c in _cached.Values) c.Dispose();
            _cached.Clear();
            _db.Dispose();
        }
    }

    /// <summary>
    /// Starts a bulk-write batch: takes the store lock until the batch is disposed and wraps all writes in one
    /// transaction. Call <see cref="Batch.Commit"/> to keep the writes; disposing without it rolls back.
    /// A batch must be created, used and disposed on a single thread; other threads block until it ends.
    /// </summary>
    public Batch BeginBatch()
    {
        Monitor.Enter(_lock);
        try
        {
            if (_batch is not null) throw new InvalidOperationException("A batch is already active.");
            _tx = _db.BeginTransaction();
            _batch = new Batch(this, _tx, Environment.CurrentManagedThreadId);
            return _batch;
        }
        catch
        {
            Monitor.Exit(_lock);
            throw;
        }
    }

    public sealed class Batch : IDisposable
    {
        private readonly IndexStore _store;
        private readonly SqliteTransaction _tx;
        private readonly int _ownerThread;

        internal Batch(IndexStore store, SqliteTransaction tx, int ownerThread)
        {
            _store = store;
            _tx = tx;
            _ownerThread = ownerThread;
        }

        internal bool Open { get; private set; } = true;

        private void CheckThread()
        {
            if (Environment.CurrentManagedThreadId != _ownerThread)
                throw new InvalidOperationException("A batch must be used and disposed on the thread that created it.");
        }

        public void Commit()
        {
            CheckThread();
            if (_store._batch != this || !Open) throw new InvalidOperationException("Batch already finished.");
            _tx.Commit();
            Open = false;
            _store._tx = null; // later calls before Dispose run as normal autocommit/own transactions
        }

        public void Dispose()
        {
            CheckThread();
            if (_store._batch != this) return;
            Open = false;
            _tx.Dispose(); // rolls back when not committed
            _store._batch = null;
            _store._tx = null;
            Monitor.Exit(_store._lock);
        }
    }

    private void InTx(Action action)
    {
        lock (_lock)
        {
            if (_batch is { Open: true }) { action(); return; }
            using var tx = _db.BeginTransaction();
            _tx = tx;
            try { action(); tx.Commit(); }
            finally { _tx = null; }
        }
    }

    private int ExecCached(string sql, params (string, object?)[] args)
    {
        if (!_cached.TryGetValue(sql, out var cmd))
        {
            cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, _) in args) cmd.Parameters.Add(new SqliteParameter(n, null));
            cmd.Prepare();
            _cached[sql] = cmd;
        }
        cmd.Transaction = _tx;
        foreach (var (n, v) in args) cmd.Parameters[n].Value = v ?? DBNull.Value;
        return cmd.ExecuteNonQuery();
    }

    private object? ScalarCached(string sql, params (string, object?)[] args)
    {
        if (!_cached.TryGetValue(sql, out var cmd))
        {
            cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, _) in args) cmd.Parameters.Add(new SqliteParameter(n, null));
            cmd.Prepare();
            _cached[sql] = cmd;
        }
        cmd.Transaction = _tx;
        foreach (var (n, v) in args) cmd.Parameters[n].Value = v ?? DBNull.Value;
        var r = cmd.ExecuteScalar();
        return r is DBNull ? null : r;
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
            """);
        // Version 1 is the schema above; later versions are applied as migrations so existing databases upgrade in place.
        // Each migration checks the schema itself rather than trusting user_version, and runs in one transaction with
        // the user_version write, so an interrupted or repeated migration never fails on reopen.
        var version = Convert.ToInt32(Scalar("PRAGMA user_version"), CultureInfo.InvariantCulture);
        if (version >= SchemaVersion) return;
        InTx(() =>
        {
            // An offline (cache-fallback) pick is provisional: the next poll that can fetch replaces it.
            if (Scalar("SELECT 1 FROM pragma_table_info('slots') WHERE name = 'provisional'") is null)
                Exec("ALTER TABLE slots ADD COLUMN provisional INTEGER NOT NULL DEFAULT 0");
            Exec(string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {SchemaVersion}"));
        });
    }

    public const int SchemaVersion = 2;

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Cmd(string sql, (string, object?)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _tx;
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
            ExecCached("""
                INSERT INTO folders(id, name, parent_id, deleted) VALUES($id, $n, $p, 0)
                ON CONFLICT(id) DO UPDATE SET name = $n, parent_id = $p, deleted = 0
                """, ("$id", id), ("$n", name), ("$p", parentId));
    }

    public void UpsertItem(DriveItemRecord item)
    {
        if (string.IsNullOrWhiteSpace(item.Hash))
            throw new ArgumentException("Item hash must not be empty.", nameof(item));
        InTx(() =>
        {
            ExecCached("INSERT OR IGNORE INTO photos(hash) VALUES($h)", ("$h", item.Hash));
            var photoId = (long)ScalarCached("SELECT id FROM photos WHERE hash = $h", ("$h", item.Hash))!;
            ExecCached("""
                INSERT INTO items(id, photo_id, parent_id, name, mime, width, height, exif_taken_date, created_at, has_camera, size, deleted)
                VALUES($id, $ph, $p, $n, $m, $w, $ht, $x, $c, $cam, $s, 0)
                ON CONFLICT(id) DO UPDATE SET photo_id = $ph, parent_id = $p, name = $n, mime = $m, width = $w, height = $ht,
                    exif_taken_date = $x, created_at = $c, has_camera = $cam, size = $s, deleted = 0
                """,
                ("$id", item.Id), ("$ph", photoId), ("$p", item.ParentId), ("$n", item.Name), ("$m", item.MimeType),
                ("$w", item.Width), ("$ht", item.Height), ("$x", item.TakenDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ("$c", item.CreatedAt.ToString(Iso, CultureInfo.InvariantCulture)), ("$cam", item.HasCamera ? 1 : 0), ("$s", item.Size));
        });
        Bump();
    }

    public void MarkDeleted(string id)
    {
        InTx(() =>
        {
            ExecCached("UPDATE items SET deleted = 1 WHERE id = $id", ("$id", id));
            ExecCached("UPDATE folders SET deleted = 1 WHERE id = $id", ("$id", id));
        });
        Bump();
    }

    public void RebuildPaths()
    {
        InTx(() =>
        {
            Exec("DROP TABLE IF EXISTS temp.tree");
            Exec("CREATE TEMP TABLE tree(id TEXT PRIMARY KEY, path TEXT NOT NULL) WITHOUT ROWID");
            Exec("UPDATE items SET rel_path = NULL");
            var root = GetMeta("root");
            if (root is not null)
            {
                Exec("""
                    WITH RECURSIVE t(id, path) AS (
                        SELECT $root, ''
                        UNION ALL
                        SELECT f.id, t.path || f.name || '/' FROM folders f JOIN t ON f.parent_id = t.id WHERE f.deleted = 0)
                    INSERT OR IGNORE INTO tree SELECT id, path FROM t
                    """, ("$root", root));
                Exec("""
                    UPDATE items SET rel_path = tree.path || items.name
                    FROM tree WHERE tree.id = items.parent_id AND items.deleted = 0
                    """);
            }
            // exif date, else a valid YYYY/MM/DD path prefix, else the wall-clock date of created_at.
            Exec("""
                UPDATE items SET taken_date = COALESCE(
                    exif_taken_date,
                    CASE WHEN rel_path GLOB '[0-9][0-9][0-9][0-9]/[0-9][0-9]/[0-9][0-9]/*'
                          AND substr(rel_path, 1, 4) <> '0000'
                          AND date(replace(substr(rel_path, 1, 10), '/', '-')) = replace(substr(rel_path, 1, 10), '/', '-')
                         THEN replace(substr(rel_path, 1, 10), '/', '-') END,
                    substr(created_at, 1, 10))
                """);
            Exec("DROP TABLE temp.tree");
        });
        Bump();
    }

    public void ResetIndex()
    {
        InTx(() =>
        {
            Exec("DELETE FROM items");
            Exec("DELETE FROM folders");
            SetMeta("delta_link", null);
        });
        Bump();
    }

    private const string RepresentativeFilter = """
        i.deleted = 0 AND i.rel_path IS NOT NULL AND i.taken_date IS NOT NULL
        AND i.id = (SELECT MIN(i2.id) FROM items i2 WHERE i2.photo_id = i.photo_id AND i2.deleted = 0 AND i2.rel_path IS NOT NULL)
        """;

    private const string CandidateSelect = $"""
        SELECT i.photo_id, i.id, i.rel_path, i.taken_date, i.width, i.height, i.has_camera FROM items i
        WHERE {RepresentativeFilter} AND i.photo_id NOT IN (SELECT photo_id FROM exclusions)
        """;

    public IReadOnlyList<EligibleCandidate> GetCandidates()
    {
        lock (_lock)
        {
            Interlocked.Increment(ref _candidateScans);
            return ReadCandidates($"{CandidateSelect} ORDER BY i.photo_id");
        }
    }

    /// <summary>The photo's candidate row (as in <see cref="GetCandidates"/>), or null when it is not a candidate.</summary>
    public EligibleCandidate? GetCandidate(long photoId)
    {
        lock (_lock) return ReadCandidates($"{CandidateSelect} AND i.photo_id = $p", ("$p", photoId)).FirstOrDefault();
    }

    private List<EligibleCandidate> ReadCandidates(string sql, params (string, object?)[] args)
    {
        var list = new List<EligibleCandidate>();
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new EligibleCandidate(
                r.GetInt64(0), r.GetString(1), r.GetString(2),
                DateOnly.ParseExact(r.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.GetInt64(6) != 0));
        return list;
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
        Bump();
    }

    public bool PhotoExists(long photoId)
    {
        lock (_lock) return Scalar("SELECT 1 FROM photos WHERE id = $p", ("$p", photoId)) is not null;
    }

    public bool IsExcluded(long photoId)
    {
        lock (_lock) return Scalar("SELECT 1 FROM exclusions WHERE photo_id = $p", ("$p", photoId)) is not null;
    }

    public int ResetExclusions()
    {
        lock (_lock)
        {
            using var cmd = Cmd("DELETE FROM exclusions", []);
            var n = cmd.ExecuteNonQuery();
            Bump();
            return n;
        }
    }

    public string? GetItemIdForPhoto(long photoId)
    {
        lock (_lock)
            return Scalar($"SELECT i.id FROM items i WHERE {RepresentativeFilter} AND i.photo_id = $p", ("$p", photoId)) as string;
    }

    public void UpsertCacheEntry(string file, long photoId, long bytes, DateTimeOffset at)
    {
        lock (_lock)
            ExecCached("""
                INSERT INTO cache_entries(file, photo_id, bytes, last_access) VALUES($f, $p, $b, $a)
                ON CONFLICT(file) DO UPDATE SET photo_id = $p, bytes = $b, last_access = $a
                """,
                ("$f", file), ("$p", photoId), ("$b", bytes), ("$a", at.UtcDateTime.ToString(Iso, CultureInfo.InvariantCulture)));
    }

    /// <summary>Last access of the cache entry, or null when there is no row for the file.</summary>
    public DateTimeOffset? GetCacheEntryAccess(string file)
    {
        lock (_lock)
            return ScalarCached("SELECT last_access FROM cache_entries WHERE file = $f", ("$f", file)) is string s
                ? ParseUtc(s)
                : null;
    }

    public void TouchCacheEntry(string file, DateTimeOffset at)
    {
        lock (_lock)
            ExecCached("UPDATE cache_entries SET last_access = $a WHERE file = $f",
                ("$f", file), ("$a", at.UtcDateTime.ToString(Iso, CultureInfo.InvariantCulture)));
    }

    public void DeleteCacheEntry(string file)
    {
        lock (_lock) ExecCached("DELETE FROM cache_entries WHERE file = $f", ("$f", file));
    }

    public IReadOnlyList<(string File, long PhotoId, long Bytes, DateTimeOffset LastAccess)> GetCacheEntries()
    {
        lock (_lock)
        {
            var list = new List<(string, long, long, DateTimeOffset)>();
            using var cmd = Cmd("SELECT file, photo_id, bytes, last_access FROM cache_entries ORDER BY last_access, file", []);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add((r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt64(1), r.GetInt64(2),
                    DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            return list;
        }
    }

    /// <summary>Width/height of the photo's representative item; nulls when unknown or the photo is absent.</summary>
    public (int? W, int? H) GetPhotoSize(long photoId)
    {
        lock (_lock)
        {
            using var cmd = Cmd($"SELECT i.width, i.height FROM items i WHERE {RepresentativeFilter} AND i.photo_id = $p", [("$p", photoId)]);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (null, null);
            return (r.IsDBNull(0) ? null : r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1));
        }
    }

    private int ReadEpoch() => int.TryParse(GetMeta("bag_epoch"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var e) ? e : 0;

    public int GetEpoch() { lock (_lock) return ReadEpoch(); }

    public void IncrementEpoch()
    {
        lock (_lock) SetMeta("bag_epoch", (ReadEpoch() + 1).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Records a showing in the current epoch. <c>at</c> is stored as UTC round-trip text so lexical comparison is chronological.</summary>
    public void RecordShown(long photoId, string slotId, DateTimeOffset at)
    {
        lock (_lock)
            ExecCached("INSERT INTO shown(photo_id, slot_id, at, epoch) VALUES($p, $s, $a, $e)",
                ("$p", photoId), ("$s", slotId), ("$a", at.UtcDateTime.ToString(Iso, CultureInfo.InvariantCulture)), ("$e", ReadEpoch()));
    }

    public IReadOnlySet<long> GetShownInEpoch()
    {
        lock (_lock)
            return ReadIds("SELECT DISTINCT photo_id FROM shown WHERE epoch = $e", ("$e", ReadEpoch()));
    }

    public IReadOnlySet<long> GetShownSince(DateTimeOffset since)
    {
        lock (_lock)
            return ReadIds("SELECT DISTINCT photo_id FROM shown WHERE at >= $a",
                ("$a", since.UtcDateTime.ToString(Iso, CultureInfo.InvariantCulture)));
    }

    /// <summary>Taken date of the photo from any of its items, live ones first (also works after deletion).</summary>
    public DateOnly? GetTakenDate(long photoId)
    {
        lock (_lock)
            return Scalar("SELECT taken_date FROM items WHERE photo_id = $p AND taken_date IS NOT NULL ORDER BY deleted, id LIMIT 1",
                ("$p", photoId)) is string d
                ? DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;
    }

    private const string SlotColumns =
        "id, interval_min, width, height, current_photo, current_on_this_day, shown_since, next_photo, last_seen, provisional";

    public SlotRow? GetSlot(string id)
    {
        lock (_lock) return ReadSlots($"SELECT {SlotColumns} FROM slots WHERE id = $id", ("$id", id)).FirstOrDefault();
    }

    public IReadOnlyList<SlotRow> GetSlots()
    {
        lock (_lock) return ReadSlots($"SELECT {SlotColumns} FROM slots ORDER BY id");
    }

    public void SaveSlot(SlotRow row)
    {
        lock (_lock)
            ExecCached("""
                INSERT INTO slots(id, interval_min, width, height, current_photo, current_on_this_day, shown_since, next_photo, last_seen, provisional)
                VALUES($id, $i, $w, $h, $c, $o, $s, $n, $l, $pv)
                ON CONFLICT(id) DO UPDATE SET interval_min = $i, width = $w, height = $h, current_photo = $c,
                    current_on_this_day = $o, shown_since = $s, next_photo = $n, last_seen = $l, provisional = $pv
                """,
                ("$id", row.Id), ("$i", row.IntervalMin), ("$w", row.Width), ("$h", row.Height), ("$c", row.CurrentPhoto),
                ("$o", row.CurrentOnThisDay ? 1 : 0), ("$s", row.ShownSince is { } s ? Utc(s) : null), ("$n", row.NextPhoto),
                ("$l", Utc(row.LastSeen)), ("$pv", row.Provisional ? 1 : 0));
    }

    /// <summary>Deletes slots last seen strictly before <paramref name="seenBefore"/>; returns how many.</summary>
    public int PruneSlots(DateTimeOffset seenBefore)
    {
        lock (_lock)
        {
            using var cmd = Cmd("DELETE FROM slots WHERE last_seen IS NULL OR last_seen < $b", [("$b", Utc(seenBefore))]);
            return cmd.ExecuteNonQuery();
        }
    }

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString(Iso, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseUtc(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private List<SlotRow> ReadSlots(string sql, params (string, object?)[] args)
    {
        var list = new List<SlotRow>();
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new SlotRow(
                r.GetString(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.IsDBNull(3) ? 0 : r.GetInt32(3),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5) != 0, r.IsDBNull(6) ? null : ParseUtc(r.GetString(6)),
                r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? DateTimeOffset.MinValue : ParseUtc(r.GetString(8)),
                r.GetInt64(9) != 0));
        return list;
    }

    private HashSet<long> ReadIds(string sql, params (string, object?)[] args)
    {
        var set = new HashSet<long>();
        using var cmd = Cmd(sql, args);
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }
}
