using System.Globalization;
using Dmtd.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Dmtd.Core.Tests;

public sealed class PhaseHistoryStoreTests : IDisposable
{
    private readonly string _dbPath;
    private readonly List<string> _cleanupPaths = new();

    public PhaseHistoryStoreTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"dmtd-history-test-{Guid.NewGuid():N}.db");
        _cleanupPaths.Add(_dbPath);
    }

    [Fact]
    public void Count_respects_since_and_until()
    {
        using var store = new PhaseHistoryStore(_dbPath);
        store.Enqueue("2026-06-01T10:00:00.0000000+00:00", 0.1, 100, 1000);
        store.Enqueue("2026-06-02T10:00:00.0000000+00:00", 0.2, 200, 1000);
        store.Enqueue("2026-06-03T10:00:00.0000000+00:00", 0.3, 300, 1000);
        store.WaitForPendingWrites(TimeSpan.FromSeconds(5));

        Assert.Equal(3, store.Count());
        Assert.Equal(2, store.Count(new HistoryQuery("2026-06-02T00:00:00.0000000+00:00")));
        Assert.Equal(1, store.Count(new HistoryQuery(
            "2026-06-02T00:00:00.0000000+00:00",
            "2026-06-02T23:59:59.9999999+00:00")));
    }

    [Fact]
    public async Task Concurrent_enqueue_and_count_does_not_throw()
    {
        using var store = new PhaseHistoryStore(_dbPath);
        var writers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 50; n++)
            {
                store.Enqueue(
                    DateTimeOffset.UtcNow.AddMilliseconds(n).ToString("O"),
                    0.1,
                    100,
                    1000);
            }
        })).ToArray();

        await Task.WhenAll(writers);
        store.WaitForPendingWrites(TimeSpan.FromSeconds(5));

        Assert.True(store.Count() >= 200);
        Assert.True(store.CheckIntegrity());
    }

    [Fact]
    public void Repair_recreates_database_and_preserves_backup()
    {
        using (var store = new PhaseHistoryStore(_dbPath))
        {
            store.Enqueue(DateTimeOffset.UtcNow.ToString("O"), 0.1, 100, 1000);
            store.WaitForPendingWrites(TimeSpan.FromSeconds(5));
        }

        SqliteConnection.ClearAllPools();
        using var repaired = PhaseHistoryStore.Repair(_dbPath);
        _cleanupPaths.Add(repaired.DatabasePath);
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(_dbPath) + ".*"))
        {
            _cleanupPaths.Add(path);
        }

        repaired.WaitForPendingWrites(TimeSpan.FromSeconds(2));
        Assert.Equal(0, repaired.Count());
        Assert.True(repaired.CheckIntegrity());
        Assert.True(File.Exists(_dbPath));
    }

    [Fact]
    public void ExportCsv_and_repair_backup_use_invariant_culture_under_comma_decimal_locale()
    {
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("lt-LT");

            string exported;
            using (var store = new PhaseHistoryStore(_dbPath))
            {
                store.Enqueue("2026-06-01T10:00:00.0000000+00:00", 0.125, 123.45, 1000.5);
                store.WaitForPendingWrites(TimeSpan.FromSeconds(5));
                exported = store.ExportCsv();
            }

            var exportLines = exported.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, exportLines.Length);
            Assert.Equal("2026-06-01T10:00:00.0000000+00:00,0.125,123.45,1000.5", exportLines[1]);

            SqliteConnection.ClearAllPools();
            using var repaired = PhaseHistoryStore.Repair(_dbPath);
            var backupFiles = Directory.GetFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileName(_dbPath) + ".*");
            foreach (var path in backupFiles)
            {
                _cleanupPaths.Add(path);
            }

            var backupCsvPath = Assert.Single(backupFiles, p => p.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
            var backupLines = File.ReadAllLines(backupCsvPath);
            Assert.Equal(2, backupLines.Length);
            Assert.Equal("2026-06-01T10:00:00.0000000+00:00,0.125,123.45,1000.5", backupLines[1]);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Dispose_drains_all_queued_rows_before_closing()
    {
        const int rowCount = 150;
        using (var store = new PhaseHistoryStore(_dbPath))
        {
            for (var i = 0; i < rowCount; i++)
            {
                store.Enqueue($"2026-06-01T10:00:{i / 60:D2}.{i % 60:D3}0000+00:00", 0.01 * i, 10.0 * i, 1000.0);
            }
            // Deliberately do NOT call WaitForPendingWrites; Dispose must drain the queue.
        }

        using var reopened = new PhaseHistoryStore(_dbPath);
        Assert.Equal(rowCount, reopened.Count());
        Assert.True(reopened.CheckIntegrity());
    }

    [Fact]
    public void ExportCsvToFile_streams_rows_in_chronological_order_with_invariant_culture()
    {
        var csvPath = Path.Combine(Path.GetTempPath(), $"dmtd-stream-export-{Guid.NewGuid():N}.csv");
        _cleanupPaths.Add(csvPath);

        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("lt-LT");

            using var store = new PhaseHistoryStore(_dbPath);
            store.Enqueue("2026-06-01T10:00:02.0000000+00:00", 0.25, 250.5, 1000.25);
            store.Enqueue("2026-06-01T10:00:01.0000000+00:00", 0.125, 125.25, 999.75);
            store.WaitForPendingWrites(TimeSpan.FromSeconds(5));

            var exportedCount = store.ExportCsvToFile(default, csvPath);

            Assert.Equal(2, exportedCount);
            var lines = File.ReadAllLines(csvPath);
            Assert.Equal(3, lines.Length);
            Assert.Equal("ts,phase_rad,phase_ps,beat_freq", lines[0]);
            Assert.Equal("2026-06-01T10:00:01.0000000+00:00,0.125,125.25,999.75", lines[1]);
            Assert.Equal("2026-06-01T10:00:02.0000000+00:00,0.25,250.5,1000.25", lines[2]);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    public void Dispose()
    {
        foreach (var path in _cleanupPaths.Distinct())
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Temp cleanup best effort.
            }
        }
    }
}
