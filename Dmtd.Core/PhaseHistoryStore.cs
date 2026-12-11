using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Dmtd.Core;

public sealed class PhaseHistoryStore : IDisposable
{
    private readonly record struct QueueItem(
        string? Ts,
        double PhaseRad,
        double PhasePs,
        double BeatFreq,
        TaskCompletionSource? FlushSignal)
    {
        public bool IsFlush => FlushSignal is not null;
    }

    private readonly string _dbPath;
    private readonly object _dbLock = new();
    private readonly BlockingCollection<QueueItem> _queue = new(1024);
    private readonly Thread _writerThread;
    private readonly SqliteConnection _connection;
    private volatile bool _disposed;
    private string? _lastError;

    public PhaseHistoryStore(string dbPath)
    {
        _dbPath = dbPath;
        var directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = OpenConnection(dbPath);
        InitializeSchema(_connection);

        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "PhaseHistoryWriter" };
        _writerThread.Start();
    }

    public event Action<string>? WriteFailed;

    public string? LastError => _lastError;

    public string DatabasePath => _dbPath;

    public void Enqueue(string ts, double phaseRad, double phasePs, double beatFreq)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (!_queue.TryAdd(new QueueItem(ts, phaseRad, phasePs, beatFreq, null), millisecondsTimeout: 250))
            {
                const string error = "Phase history write queue is full; dropping row.";
                _lastError = error;
                WriteFailed?.Invoke(error);
            }
        }
        catch (InvalidOperationException)
        {
            // Store is shutting down or disposed.
        }
    }

    public void WaitForPendingWrites(TimeSpan timeout)
    {
        if (_disposed)
        {
            return;
        }

        var flushSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!_queue.TryAdd(new QueueItem(null, 0, 0, 0, flushSignal), timeout))
            {
                return;
            }
        }
        catch (InvalidOperationException)
        {
            return;
        }

        flushSignal.Task.Wait(timeout);
    }

    public IReadOnlyList<HistoryRow> Query(HistoryQuery query, int limit = 10_000)
    {
        lock (_dbLock)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT ts, phase_rad, phase_ps, beat_freq FROM phase_log";
            AppendWhereClause(cmd, query);
            cmd.CommandText += " ORDER BY ts DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);

            var rows = new List<HistoryRow>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(new HistoryRow(
                    reader.GetString(0),
                    reader.GetDouble(1),
                    reader.GetDouble(2),
                    reader.GetDouble(3)));
            }

            rows.Reverse();
            return rows;
        }
    }

    public IReadOnlyList<HistoryRow> Query(int limit = 10_000, string? since = null) =>
        Query(new HistoryQuery(since), limit);

    public int Count(HistoryQuery query)
    {
        lock (_dbLock)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM phase_log";
            AppendWhereClause(cmd, query);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public int Count(string? since = null) => Count(new HistoryQuery(since));

    public void PruneOldRows(int retentionDays)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToString("O");
        lock (_dbLock)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM phase_log WHERE ts < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            cmd.ExecuteNonQuery();
        }
    }

    public string ExportCsv(HistoryQuery query)
    {
        var rows = Query(query, limit: 1_000_000);
        using var writer = new StringWriter();
        writer.WriteLine("ts,phase_rad,phase_ps,beat_freq");
        foreach (var row in rows)
        {
            writer.WriteLine(FormattableString.Invariant(
                $"{row.Timestamp},{row.PhaseRad},{row.PhasePs},{row.BeatFreq}"));
        }

        return writer.ToString();
    }

    public string ExportCsv(string? since = null) => ExportCsv(new HistoryQuery(since));

    public int ExportCsvToFile(HistoryQuery query, string filePath, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        lock (_dbLock)
        {
            ThrowIfDisposed();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT ts, phase_rad, phase_ps, beat_freq FROM phase_log";
            AppendWhereClause(cmd, query);
            cmd.CommandText += " ORDER BY ts ASC";

            using var reader = cmd.ExecuteReader();
            using var writer = new StreamWriter(
                filePath,
                append: false,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.WriteLine("ts,phase_rad,phase_ps,beat_freq");

            var count = 0;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteLine(FormattableString.Invariant(
                    $"{reader.GetString(0)},{reader.GetDouble(1)},{reader.GetDouble(2)},{reader.GetDouble(3)}"));
                count++;
            }

            return count;
        }
    }

    public bool CheckIntegrity()
    {
        lock (_dbLock)
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check";
                var result = cmd.ExecuteScalar()?.ToString();
                return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// Backs up readable rows, renames the database file, and returns a new store on a fresh file.
    /// </summary>
    public static PhaseHistoryStore Repair(string dbPath)
    {
        var backupCsv = $"{dbPath}.bak.{DateTime.Now:yyyyMMdd-HHmmss}.csv";
        try
        {
            if (File.Exists(dbPath))
            {
                using var readConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
                readConn.Open();
                using var cmd = readConn.CreateCommand();
                cmd.CommandText = "SELECT ts, phase_rad, phase_ps, beat_freq FROM phase_log ORDER BY ts";
                using var reader = cmd.ExecuteReader();
                using var writer = new StreamWriter(backupCsv);
                writer.WriteLine("ts,phase_rad,phase_ps,beat_freq");
                while (reader.Read())
                {
                    writer.WriteLine(FormattableString.Invariant(
                        $"{reader.GetString(0)},{reader.GetDouble(1)},{reader.GetDouble(2)},{reader.GetDouble(3)}"));
                }
            }
        }
        catch
        {
            // Best-effort backup only.
        }

        if (File.Exists(dbPath))
        {
            var backupDb = $"{dbPath}.bak.{DateTime.Now:yyyyMMdd-HHmmss}";
            SqliteConnection.ClearAllPools();
            MoveDatabaseFiles(dbPath, backupDb);
        }

        return new PhaseHistoryStore(dbPath);
    }

    private static void MoveDatabaseFiles(string dbPath, string backupDbPath)
    {
        File.Move(dbPath, backupDbPath, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = dbPath + suffix;
            if (!File.Exists(sidecar))
            {
                continue;
            }

            File.Move(sidecar, backupDbPath + suffix, overwrite: true);
        }
    }

    private static SqliteConnection OpenConnection(string dbPath)
    {
        var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS phase_log (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                phase_rad REAL NOT NULL,
                phase_ps REAL NOT NULL,
                beat_freq REAL NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_ts ON phase_log (ts);
            """;
        cmd.ExecuteNonQuery();
    }

    private static void AppendWhereClause(SqliteCommand cmd, HistoryQuery query)
    {
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Since))
        {
            clauses.Add("ts >= $since");
            cmd.Parameters.AddWithValue("$since", query.Since);
        }

        if (!string.IsNullOrWhiteSpace(query.Until))
        {
            clauses.Add("ts <= $until");
            cmd.Parameters.AddWithValue("$until", query.Until);
        }

        if (clauses.Count > 0)
        {
            cmd.CommandText += " WHERE " + string.Join(" AND ", clauses);
        }
    }

    private void WriterLoop()
    {
        var rows = new List<QueueItem>(64);
        var flushes = new List<TaskCompletionSource>(4);

        foreach (var first in _queue.GetConsumingEnumerable())
        {
            rows.Clear();
            flushes.Clear();

            AddToBatch(first, rows, flushes);
            while (rows.Count < 64 && _queue.TryTake(out var extra))
            {
                AddToBatch(extra, rows, flushes);
            }

            try
            {
                if (rows.Count > 0)
                {
                    lock (_dbLock)
                    {
                        using var tx = _connection.BeginTransaction();
                        using var cmd = _connection.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT INTO phase_log (ts, phase_rad, phase_ps, beat_freq) VALUES ($ts, $rad, $ps, $bf)";
                        var pTs = cmd.Parameters.Add("$ts", SqliteType.Text);
                        var pRad = cmd.Parameters.Add("$rad", SqliteType.Real);
                        var pPs = cmd.Parameters.Add("$ps", SqliteType.Real);
                        var pBf = cmd.Parameters.Add("$bf", SqliteType.Real);

                        foreach (var item in rows)
                        {
                            pTs.Value = item.Ts!;
                            pRad.Value = item.PhaseRad;
                            pPs.Value = item.PhasePs;
                            pBf.Value = item.BeatFreq;
                            cmd.ExecuteNonQuery();
                        }

                        tx.Commit();
                    }

                    _lastError = null;
                }
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                WriteFailed?.Invoke(ex.Message);
            }
            finally
            {
                foreach (var signal in flushes)
                {
                    signal.TrySetResult();
                }
            }
        }
    }

    private static void AddToBatch(QueueItem item, List<QueueItem> rows, List<TaskCompletionSource> flushes)
    {
        if (item.IsFlush)
        {
            flushes.Add(item.FlushSignal!);
        }
        else
        {
            rows.Add(item);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();
        if (_writerThread.Join(TimeSpan.FromSeconds(5)))
        {
            _queue.Dispose();
        }

        lock (_dbLock)
        {
            _connection.Dispose();
        }
    }
}

public readonly record struct HistoryRow(string Timestamp, double PhaseRad, double PhasePs, double BeatFreq);
