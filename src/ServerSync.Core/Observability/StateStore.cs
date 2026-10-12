using Microsoft.Data.Sqlite;
using System.Text.Json;
using ServerSync.Core.Models;

namespace ServerSync.Core.Observability;

/// <summary>
/// SQLite 状态库。承载基线快照、活动流、问题流、回收站索引、失败清单、历史。
/// DDL 见《技术实现规格》§6。
/// </summary>
public sealed class StateStore : IDisposable
{
    private const string ContentHashFormatVersion = "text-crlf-normalized-v1";
    private readonly SqliteConnection _conn;

    public StateStore(string dbPath)
    {
        DbPath = dbPath;

        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
        }.ToString());

        _conn.Open();
        Migrate();
    }

    public string DbPath { get; }

    /// <summary>默认位置：%LOCALAPPDATA%\ServerSync\state.db</summary>
    public static string DefaultPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ServerSync",
            "state.db");

    private void Migrate()
    {
        Exec("""
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous  = NORMAL;
        PRAGMA foreign_keys = ON;

        CREATE TABLE IF NOT EXISTS workspaces (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            ssh_host    TEXT NOT NULL,
            local_path  TEXT NOT NULL,
            remote_path TEXT NOT NULL,
            config_json TEXT NOT NULL,
            created_at  INTEGER NOT NULL,
            updated_at  INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS snapshots (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id TEXT    NOT NULL,
            created_at   INTEGER NOT NULL,
            mode         TEXT    NOT NULL,
            direction    TEXT    NOT NULL,
            engine       TEXT    NOT NULL,
            status       TEXT    NOT NULL,
            purpose      TEXT    NOT NULL DEFAULT 'sync',
            file_count   INTEGER NOT NULL,
            total_bytes  INTEGER NOT NULL,
            note         TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_snapshots_ws
            ON snapshots(workspace_id, created_at DESC);

        CREATE TABLE IF NOT EXISTS snapshot_entries (
            snapshot_id INTEGER NOT NULL,
            path        TEXT    NOT NULL,
            is_dir      INTEGER NOT NULL DEFAULT 0,
            size        INTEGER NOT NULL,
            mtime_ms    INTEGER NOT NULL,
            mode        INTEGER,
            is_symlink  INTEGER NOT NULL DEFAULT 0,
            link_target TEXT,
            hash        BLOB,
            PRIMARY KEY (snapshot_id, path)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS endpoint_fingerprints (
            workspace_id TEXT    NOT NULL,
            endpoint     TEXT    NOT NULL,
            path         TEXT    NOT NULL,
            is_dir       INTEGER NOT NULL DEFAULT 0,
            size         INTEGER NOT NULL,
            mtime_ms     INTEGER NOT NULL,
            mode         INTEGER,
            is_symlink   INTEGER NOT NULL DEFAULT 0,
            link_target  TEXT,
            hash         BLOB        NOT NULL,
            verified_at  INTEGER NOT NULL,
            PRIMARY KEY (workspace_id, endpoint, path)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_fingerprints_ws
            ON endpoint_fingerprints(workspace_id, endpoint);

        CREATE TABLE IF NOT EXISTS trash (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id  TEXT    NOT NULL,
            batch         TEXT    NOT NULL,
            side          TEXT    NOT NULL,
            original_path TEXT    NOT NULL,
            trash_path    TEXT    NOT NULL,
            is_dir        INTEGER NOT NULL DEFAULT 0,
            size          INTEGER NOT NULL,
            deleted_at    INTEGER NOT NULL,
            expires_at    INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_trash_expiry ON trash(expires_at);
        CREATE INDEX IF NOT EXISTS idx_trash_batch  ON trash(workspace_id, batch);

        CREATE TABLE IF NOT EXISTS failures (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id  TEXT    NOT NULL,
            sync_id       TEXT    NOT NULL,
            path          TEXT    NOT NULL,
            kind          TEXT    NOT NULL,
            error_code    TEXT    NOT NULL,
            error_message TEXT,
            retry_count   INTEGER NOT NULL DEFAULT 0,
            occurred_at   INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_failures_sync ON failures(sync_id);

        CREATE TABLE IF NOT EXISTS sync_activity (
            id             INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id   TEXT    NOT NULL,
            session_id     TEXT    NOT NULL,
            observed_at    INTEGER NOT NULL,
            cycle_count    INTEGER NOT NULL,
            alpha_files    INTEGER,
            beta_files     INTEGER,
            alpha_bytes    INTEGER,
            beta_bytes     INTEGER,
            current_file   TEXT,
            status         TEXT    NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_activity_ws
            ON sync_activity(workspace_id, observed_at DESC);

        CREATE TABLE IF NOT EXISTS sync_problems (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id TEXT    NOT NULL,
            session_id   TEXT    NOT NULL,
            endpoint     TEXT    NOT NULL,
            kind         TEXT    NOT NULL,
            path         TEXT,
            error        TEXT    NOT NULL,
            observed_at  INTEGER NOT NULL,
            resolved     INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_problems_ws
            ON sync_problems(workspace_id, observed_at DESC);

        CREATE TABLE IF NOT EXISTS history (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_id TEXT,
            action       TEXT    NOT NULL,
            result       TEXT    NOT NULL,
            details      TEXT,
            occurred_at  INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_history_time ON history(occurred_at DESC);

        CREATE TABLE IF NOT EXISTS connection_checks (
            endpoint_key TEXT PRIMARY KEY,
            checked_at   INTEGER NOT NULL,
            health_json  TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS state_metadata (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """);

        EnsureContentHashFormat();
    }

    /// <summary>
    /// 内容哈希策略改变后，旧的原始字节哈希不能继续参与比较。
    /// 只清理缓存，不删除快照文件清单；下一次扫描会按新策略重新建立哈希。
    /// </summary>
    private void EnsureContentHashFormat()
    {
        using var read = _conn.CreateCommand();
        read.CommandText =
            "SELECT value FROM state_metadata WHERE key = 'content_hash_format';";
        var current = read.ExecuteScalar() as string;
        if (string.Equals(current, ContentHashFormatVersion, StringComparison.Ordinal))
        {
            return;
        }

        using var tx = _conn.BeginTransaction();
        using var migrate = _conn.CreateCommand();
        migrate.Transaction = tx;
        migrate.CommandText = """
            UPDATE snapshot_entries SET hash = NULL;
            DELETE FROM endpoint_fingerprints;
            INSERT INTO state_metadata (key, value)
            VALUES ('content_hash_format', $version)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        migrate.Parameters.AddWithValue("$version", ContentHashFormatVersion);
        migrate.ExecuteNonQuery();
        tx.Commit();
    }

    // ---------- 活动流 ----------

    public long AppendActivity(SyncActivityRecord r)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO sync_activity
          (workspace_id, session_id, observed_at, cycle_count,
           alpha_files, beta_files, alpha_bytes, beta_bytes, current_file, status)
        VALUES ($ws, $sid, $at, $cyc, $af, $bf, $ab, $bb, $cf, $st);
        SELECT last_insert_rowid();
        """;

        cmd.Parameters.AddWithValue("$ws", r.WorkspaceId.ToString());
        cmd.Parameters.AddWithValue("$sid", r.SessionId);
        cmd.Parameters.AddWithValue("$at", r.ObservedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$cyc", (long)r.CycleCount);
        cmd.Parameters.AddWithValue("$af", (long)r.AlphaFiles);
        cmd.Parameters.AddWithValue("$bf", (long)r.BetaFiles);
        cmd.Parameters.AddWithValue("$ab", (long)r.AlphaBytes);
        cmd.Parameters.AddWithValue("$bb", (long)r.BetaBytes);
        cmd.Parameters.AddWithValue("$cf", (object?)r.CurrentFile ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$st", r.Status);

        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    public List<SyncActivityRecord> GetRecentActivity(Guid workspaceId, int limit = 100)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT session_id, observed_at, cycle_count,
               alpha_files, beta_files, alpha_bytes, beta_bytes, current_file, status
        FROM sync_activity
        WHERE workspace_id = $ws
        ORDER BY observed_at DESC
        LIMIT $lim;
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<SyncActivityRecord>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            list.Add(new SyncActivityRecord
            {
                WorkspaceId = workspaceId,
                SessionId = rd.GetString(0),
                ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(1)),
                CycleCount = (ulong)rd.GetInt64(2),
                AlphaFiles = (ulong)rd.GetInt64(3),
                BetaFiles = (ulong)rd.GetInt64(4),
                AlphaBytes = (ulong)rd.GetInt64(5),
                BetaBytes = (ulong)rd.GetInt64(6),
                CurrentFile = rd.IsDBNull(7) ? null : rd.GetString(7),
                Status = rd.GetString(8),
            });
        }

        return list;
    }

    /// <summary>取最近一条活动，用于文件数骤降比对。</summary>
    public SyncActivityRecord? GetLastActivity(Guid workspaceId) =>
        GetRecentActivity(workspaceId, 1).FirstOrDefault();

    // ---------- 问题流 ----------

    public void AppendProblems(
        Guid workspaceId,
        string sessionId,
        IEnumerable<(string Endpoint, string Kind, string? Path, string Error)> problems)
    {
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
        INSERT INTO sync_problems
          (workspace_id, session_id, endpoint, kind, path, error, observed_at)
        VALUES ($ws, $sid, $ep, $kind, $path, $err, $at);
        """;

        var pWs = cmd.Parameters.Add("$ws", SqliteType.Text);
        var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
        var pEp = cmd.Parameters.Add("$ep", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
        var pErr = cmd.Parameters.Add("$err", SqliteType.Text);
        var pAt = cmd.Parameters.Add("$at", SqliteType.Integer);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var (endpoint, kind, path, error) in problems)
        {
            pWs.Value = workspaceId.ToString();
            pSid.Value = sessionId;
            pEp.Value = endpoint;
            pKind.Value = kind;
            pPath.Value = (object?)path ?? DBNull.Value;
            pErr.Value = error;
            pAt.Value = now;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public int CountUnresolvedProblems(Guid workspaceId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM sync_problems WHERE workspace_id = $ws AND resolved = 0;";
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    // ---------- 基线快照 ----------

    public long CreateSnapshot(
        Guid workspaceId,
        IReadOnlyCollection<Entry> entries,
        string purpose = "sync",
        string mode = "realtime",
        string direction = "merge",
        string engine = "mutagen",
        string status = "success",
        string? note = null)
    {
        using var tx = _conn.BeginTransaction();

        long snapshotId;
        using (var head = _conn.CreateCommand())
        {
            head.Transaction = tx;
            head.CommandText = """
            INSERT INTO snapshots
              (workspace_id, created_at, mode, direction, engine, status, purpose,
               file_count, total_bytes, note)
            VALUES ($ws, $at, $mode, $dir, $eng, $st, $purpose, $fc, $tb, $note);
            SELECT last_insert_rowid();
            """;
            head.Parameters.AddWithValue("$ws", workspaceId.ToString());
            head.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            head.Parameters.AddWithValue("$mode", mode);
            head.Parameters.AddWithValue("$dir", direction);
            head.Parameters.AddWithValue("$eng", engine);
            head.Parameters.AddWithValue("$st", status);
            head.Parameters.AddWithValue("$purpose", purpose);
            head.Parameters.AddWithValue("$fc", entries.Count(e => !e.IsDir));
            head.Parameters.AddWithValue("$tb", entries.Sum(e => e.Size));
            head.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);

            snapshotId = (long)(head.ExecuteScalar() ?? 0L);
        }

        using (var ins = _conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
            INSERT OR REPLACE INTO snapshot_entries
              (snapshot_id, path, is_dir, size, mtime_ms, mode, is_symlink, link_target, hash)
            VALUES ($sid, $path, $dir, $size, $mtime, $mode, $sym, $target, $hash);
            """;

            var pSid = ins.Parameters.Add("$sid", SqliteType.Integer);
            var pPath = ins.Parameters.Add("$path", SqliteType.Text);
            var pDir = ins.Parameters.Add("$dir", SqliteType.Integer);
            var pSize = ins.Parameters.Add("$size", SqliteType.Integer);
            var pMtime = ins.Parameters.Add("$mtime", SqliteType.Integer);
            var pMode = ins.Parameters.Add("$mode", SqliteType.Integer);
            var pSym = ins.Parameters.Add("$sym", SqliteType.Integer);
            var pTarget = ins.Parameters.Add("$target", SqliteType.Text);
            var pHash = ins.Parameters.Add("$hash", SqliteType.Blob);

            foreach (var e in entries)
            {
                pSid.Value = snapshotId;
                pPath.Value = e.Path;
                pDir.Value = e.IsDir ? 1 : 0;
                pSize.Value = e.Size;
                pMtime.Value = e.MtimeMs;
                pMode.Value = (object?)e.UnixMode ?? DBNull.Value;
                pSym.Value = e.IsSymlink ? 1 : 0;
                pTarget.Value = (object?)e.LinkTarget ?? DBNull.Value;
                pHash.Value = (object?)e.Hash ?? DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return snapshotId;
    }

    public List<Entry> LoadSnapshotEntries(long snapshotId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT path, is_dir, size, mtime_ms, mode, is_symlink, link_target, hash
        FROM snapshot_entries WHERE snapshot_id = $sid;
        """;
        cmd.Parameters.AddWithValue("$sid", snapshotId);

        var list = new List<Entry>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            byte[]? hash = null;
            if (!rd.IsDBNull(7))
            {
                hash = (byte[])rd["hash"];
            }

            list.Add(new Entry(
                Path: rd.GetString(0),
                IsDir: rd.GetInt64(1) != 0,
                Size: rd.GetInt64(2),
                MtimeMs: rd.GetInt64(3),
                UnixMode: rd.IsDBNull(4) ? null : rd.GetInt32(4),
                IsSymlink: rd.GetInt64(5) != 0,
                LinkTarget: rd.IsDBNull(6) ? null : rd.GetString(6),
                Hash: hash));
        }

        return list;
    }

    // ---------- 两端内容指纹缓存 ----------

    /// <summary>
    /// 读取指定工作区、指定端点上次成功读取过的内容哈希。
    /// 缓存只按路径、类型、大小和 mtime 命中；任一元数据变化都会重新校验，
    /// 避免把旧端点的内容误当成新内容。
    /// </summary>
    public Dictionary<string, Entry> LoadEndpointFingerprints(
        Guid workspaceId,
        Endpoint endpoint)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT path, is_dir, size, mtime_ms, mode, is_symlink, link_target, hash
        FROM endpoint_fingerprints
        WHERE workspace_id = $ws AND endpoint = $endpoint;
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$endpoint", EndpointKey(endpoint));

        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            byte[]? hash = rd.IsDBNull(7) ? null : (byte[])rd["hash"];
            result[rd.GetString(0)] = new Entry(
                Path: rd.GetString(0),
                IsDir: rd.GetInt64(1) != 0,
                Size: rd.GetInt64(2),
                MtimeMs: rd.GetInt64(3),
                UnixMode: rd.IsDBNull(4) ? null : rd.GetInt32(4),
                IsSymlink: rd.GetInt64(5) != 0,
                LinkTarget: rd.IsDBNull(6) ? null : rd.GetString(6),
                Hash: hash);
        }

        return result;
    }

    /// <summary>
    /// 保存一次扫描已知的端点内容哈希。
    /// 未重新读取的文件只在元数据完全未变时沿用旧缓存；已消失或元数据变化
    /// 的路径会被移除，防止缓存把残留文件误判为已对齐。
    /// </summary>
    public void SaveEndpointFingerprints(
        Guid workspaceId,
        Endpoint endpoint,
        IReadOnlyDictionary<string, Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var previous = LoadEndpointFingerprints(workspaceId, endpoint);
        var merged = new List<Entry>();
        foreach (var entry in entries.Values)
        {
            if (entry.IsDir || entry.IsSymlink)
            {
                continue;
            }

            var known = entry.Hash is not null
                ? entry
                : previous.TryGetValue(entry.Path, out var old) &&
                  SameFingerprint(entry, old)
                    ? entry with { Hash = old.Hash }
                    : null;

            if (known?.Hash is not null)
            {
                merged.Add(known);
            }
        }

        using var tx = _conn.BeginTransaction();
        using (var delete = _conn.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = """
            DELETE FROM endpoint_fingerprints
            WHERE workspace_id = $ws AND endpoint = $endpoint;
            """;
            delete.Parameters.AddWithValue("$ws", workspaceId.ToString());
            delete.Parameters.AddWithValue("$endpoint", EndpointKey(endpoint));
            delete.ExecuteNonQuery();
        }

        using var insert = _conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
        INSERT INTO endpoint_fingerprints
          (workspace_id, endpoint, path, is_dir, size, mtime_ms, mode,
           is_symlink, link_target, hash, verified_at)
        VALUES ($ws, $endpoint, $path, $dir, $size, $mtime, $mode,
                $sym, $target, $hash, $at);
        """;

        var pWs = insert.Parameters.Add("$ws", SqliteType.Text);
        var pEndpoint = insert.Parameters.Add("$endpoint", SqliteType.Text);
        var pPath = insert.Parameters.Add("$path", SqliteType.Text);
        var pDir = insert.Parameters.Add("$dir", SqliteType.Integer);
        var pSize = insert.Parameters.Add("$size", SqliteType.Integer);
        var pMtime = insert.Parameters.Add("$mtime", SqliteType.Integer);
        var pMode = insert.Parameters.Add("$mode", SqliteType.Integer);
        var pSym = insert.Parameters.Add("$sym", SqliteType.Integer);
        var pTarget = insert.Parameters.Add("$target", SqliteType.Text);
        var pHash = insert.Parameters.Add("$hash", SqliteType.Blob);
        var pAt = insert.Parameters.Add("$at", SqliteType.Integer);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        foreach (var entry in merged)
        {
            pWs.Value = workspaceId.ToString();
            pEndpoint.Value = EndpointKey(endpoint);
            pPath.Value = entry.Path;
            pDir.Value = entry.IsDir ? 1 : 0;
            pSize.Value = entry.Size;
            pMtime.Value = entry.MtimeMs;
            pMode.Value = (object?)entry.UnixMode ?? DBNull.Value;
            pSym.Value = entry.IsSymlink ? 1 : 0;
            pTarget.Value = (object?)entry.LinkTarget ?? DBNull.Value;
            pHash.Value = entry.Hash!;
            pAt.Value = now;
            insert.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>同步路径改变后清除旧端点指纹，避免新目录复用旧目录缓存。</summary>
    public void ClearEndpointFingerprints(Guid workspaceId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText =
            "DELETE FROM endpoint_fingerprints WHERE workspace_id = $ws;";
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.ExecuteNonQuery();
    }

    private static string EndpointKey(Endpoint endpoint) =>
        endpoint.ToString().ToLowerInvariant();

    private static bool SameFingerprint(Entry left, Entry right) =>
        left.IsDir == right.IsDir &&
        left.Size == right.Size &&
        left.MtimeMs == right.MtimeMs &&
        left.IsSymlink == right.IsSymlink &&
        string.Equals(left.LinkTarget, right.LinkTarget, StringComparison.Ordinal);

    public SnapshotInfo? GetLatestSnapshot(Guid workspaceId, string? purpose = null)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = purpose is null
            ? """
              SELECT id, created_at, purpose, status, file_count, total_bytes, note
              FROM snapshots WHERE workspace_id = $ws AND status != 'path-changed'
              ORDER BY created_at DESC LIMIT 1;
              """
            : """
              SELECT id, created_at, purpose, status, file_count, total_bytes, note
              FROM snapshots WHERE workspace_id = $ws AND purpose = $purpose AND status != 'path-changed'
              ORDER BY created_at DESC LIMIT 1;
              """;

        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        if (purpose is not null)
        {
            cmd.Parameters.AddWithValue("$purpose", purpose);
        }

        using var rd = cmd.ExecuteReader();
        if (!rd.Read())
        {
            return null;
        }

        return new SnapshotInfo(
            rd.GetInt64(0),
            DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(1)),
            rd.GetString(2),
            rd.GetString(3),
            rd.GetInt32(4),
            rd.GetInt64(5),
            rd.IsDBNull(6) ? null : rd.GetString(6));
    }

    /// <summary>路径变化后不使用旧项目的快照作为共同基线；历史及回滚条目仍保留。</summary>
    public void InvalidateSnapshotsForPathChange(Guid workspaceId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE snapshots SET status = 'path-changed' WHERE workspace_id = $ws;";
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.ExecuteNonQuery();
    }

    public List<SnapshotInfo> ListSnapshots(Guid workspaceId, int limit = 20)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT id, created_at, purpose, status, file_count, total_bytes, note
        FROM snapshots WHERE workspace_id = $ws
        ORDER BY created_at DESC LIMIT $lim;
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<SnapshotInfo>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            list.Add(new SnapshotInfo(
                rd.GetInt64(0),
                DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(1)),
                rd.GetString(2),
                rd.GetString(3),
                rd.GetInt32(4),
                rd.GetInt64(5),
                rd.IsDBNull(6) ? null : rd.GetString(6)));
        }

        return list;
    }

    /// <summary>
    /// 只保留最近 N 个成功快照，其余删除。
    /// WITHOUT ROWID 表删行不自动收缩文件，故随后跑一次 incremental_vacuum。
    /// </summary>
    public int PruneSnapshots(Guid workspaceId, int keep = 3)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        DELETE FROM snapshot_entries WHERE snapshot_id IN (
            SELECT id FROM snapshots
            WHERE workspace_id = $ws AND status = 'success'
              AND id NOT IN (
                SELECT id FROM snapshots
                WHERE workspace_id = $ws AND status = 'success'
                ORDER BY created_at DESC LIMIT $keep)
        );
        DELETE FROM snapshots
        WHERE workspace_id = $ws AND status = 'success'
          AND id NOT IN (
            SELECT id FROM snapshots
            WHERE workspace_id = $ws AND status = 'success'
            ORDER BY created_at DESC LIMIT $keep);
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$keep", keep);

        var removed = cmd.ExecuteNonQuery();
        Exec("PRAGMA incremental_vacuum;");
        return removed;
    }

    // ---------- 回收站 ----------

    /// <summary>批次名含秒与 syncId 前缀，避免同一分钟两次同步互相覆盖。</summary>
    public static string NewTrashBatch(Guid syncId) =>
        $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{syncId.ToString("N")[..8]}";

    public void RecordTrash(
        Guid workspaceId,
        string batch,
        Endpoint side,
        string originalPath,
        string trashPath,
        bool isDir,
        long size,
        int retentionDays)
    {
        var now = DateTimeOffset.UtcNow;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO trash
          (workspace_id, batch, side, original_path, trash_path, is_dir, size, deleted_at, expires_at)
        VALUES ($ws, $batch, $side, $orig, $trash, $dir, $size, $del, $exp);
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$batch", batch);
        cmd.Parameters.AddWithValue("$side", side.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$orig", originalPath);
        cmd.Parameters.AddWithValue("$trash", trashPath);
        cmd.Parameters.AddWithValue("$dir", isDir ? 1 : 0);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$del", now.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$exp", now.AddDays(retentionDays).ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    public List<TrashItem> ListExpiredTrash(DateTimeOffset? asOf = null)
    {
        var cutoff = (asOf ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT id, workspace_id, batch, side, original_path, trash_path, is_dir, size
        FROM trash WHERE expires_at <= $cutoff;
        """;
        cmd.Parameters.AddWithValue("$cutoff", cutoff);

        var list = new List<TrashItem>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            list.Add(new TrashItem(
                rd.GetInt64(0),
                Guid.Parse(rd.GetString(1)),
                rd.GetString(2),
                rd.GetString(3),
                rd.GetString(4),
                rd.GetString(5),
                rd.GetInt64(6) != 0,
                rd.GetInt64(7)));
        }

        return list;
    }

    public long GetTrashSize(Guid workspaceId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(size), 0) FROM trash WHERE workspace_id = $ws;";
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    public void DeleteTrashRecords(IEnumerable<long> ids)
    {
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM trash WHERE id = $id;";
        var p = cmd.Parameters.Add("$id", SqliteType.Integer);

        foreach (var id in ids)
        {
            p.Value = id;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    // ---------- 失败清单 ----------

    public void RecordFailure(
        Guid workspaceId,
        Guid syncId,
        string path,
        ChangeKind kind,
        string errorCode,
        string? message)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO failures
          (workspace_id, sync_id, path, kind, error_code, error_message, occurred_at)
        VALUES ($ws, $sid, $path, $kind, $code, $msg, $at);
        """;
        cmd.Parameters.AddWithValue("$ws", workspaceId.ToString());
        cmd.Parameters.AddWithValue("$sid", syncId.ToString());
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$kind", kind.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$code", errorCode);
        cmd.Parameters.AddWithValue("$msg", (object?)message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    public int CountFailures(Guid syncId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM failures WHERE sync_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", syncId.ToString());
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    // ---------- 历史 ----------

    public void SaveConnectionCheck(string endpointKey, SavedConnectionCheck check)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT OR REPLACE INTO connection_checks(endpoint_key, checked_at, health_json)
        VALUES ($key, $at, $health);
        """;
        cmd.Parameters.AddWithValue("$key", endpointKey);
        cmd.Parameters.AddWithValue("$at", check.CheckedAt.ToUnixTimeMilliseconds());
        // 登录命令原始输出可能含账号信息，只保存界面所需的摘要和检查项。
        cmd.Parameters.AddWithValue("$health", JsonSerializer.Serialize(check.Health with { AuthOutput = "" }));
        cmd.ExecuteNonQuery();
    }

    public SavedConnectionCheck? GetConnectionCheck(string endpointKey)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT checked_at, health_json FROM connection_checks WHERE endpoint_key = $key;";
        cmd.Parameters.AddWithValue("$key", endpointKey);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var health = JsonSerializer.Deserialize<WorkspaceHealth>(reader.GetString(1));
        return health is null ? null : new SavedConnectionCheck(
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), health);
    }

    public void AppendHistory(Guid? workspaceId, string action, string result, string? details = null)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO history (workspace_id, action, result, details, occurred_at)
        VALUES ($ws, $action, $result, $details, $at);
        """;
        cmd.Parameters.AddWithValue("$ws", (object?)workspaceId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$result", result);
        cmd.Parameters.AddWithValue("$details", (object?)details ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    public List<HistoryEntry> GetHistory(int limit = 200)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        SELECT workspace_id, action, result, details, occurred_at
        FROM history ORDER BY occurred_at DESC LIMIT $lim;
        """;
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<HistoryEntry>();
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            list.Add(new HistoryEntry(
                rd.IsDBNull(0) ? null : Guid.Parse(rd.GetString(0)),
                rd.GetString(1),
                rd.GetString(2),
                rd.IsDBNull(3) ? null : rd.GetString(3),
                DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(4))));
        }

        return list;
    }

    // ---------- 辅助 ----------

    private void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _conn.Dispose();
        SqliteConnection.ClearAllPools();
    }
}

public sealed class SyncActivityRecord
{
    public required Guid WorkspaceId { get; init; }

    public required string SessionId { get; init; }

    public DateTimeOffset ObservedAt { get; init; } = DateTimeOffset.UtcNow;

    public ulong CycleCount { get; init; }

    public ulong AlphaFiles { get; init; }

    public ulong BetaFiles { get; init; }

    public ulong AlphaBytes { get; init; }

    public ulong BetaBytes { get; init; }

    public string? CurrentFile { get; init; }

    public required string Status { get; init; }
}

public sealed record SnapshotInfo(
    long Id,
    DateTimeOffset CreatedAt,
    string Purpose,
    string Status,
    int FileCount,
    long TotalBytes,
    string? Note);

public sealed record TrashItem(
    long Id,
    Guid WorkspaceId,
    string Batch,
    string Side,
    string OriginalPath,
    string TrashPath,
    bool IsDir,
    long Size);

public sealed record HistoryEntry(
    Guid? WorkspaceId,
    string Action,
    string Result,
    string? Details,
    DateTimeOffset OccurredAt);
