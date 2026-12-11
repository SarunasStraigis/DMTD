using System.Text.Json;
using Dmtd.Core;
using Xunit;

namespace Dmtd.Core.Tests;

public sealed class DmtdSettingsStoreTests : IDisposable
{
    private readonly string _tempDir;

    public DmtdSettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dmtd-settings-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SaveToFile_WritesCamelCaseJsonAndRoundTrips()
    {
        var path = Path.Combine(_tempDir, "settings.json");
        var original = new DmtdSettings
        {
            DeviceId = "wasapi-dev-1",
            SampleRate = 96_000,
            BlockDurationMs = 500.0,
            BeatFrequency = 1250.0,
            RefFrequency = 65_000_000.0,
            FreqEstimator = FreqEstimator.FftPeak,
            FreqSource = FreqSource.AvgAb,
            IqWindow = IqWindow.Hann,
            IqMinMag = 2e-4,
            HistoryRetentionDays = 14,
            EnableHistoryLogging = false,
            PhaseZeroOffsetRad = 0.25,
            PhaseZeroOffsetPs = 612.1
        };

        DmtdSettingsStore.SaveToFile(original, path);

        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("refFrequency", out var rf));
        Assert.Equal(65_000_000.0, rf.GetDouble());
        Assert.True(doc.RootElement.TryGetProperty("sampleRate", out var sr));
        Assert.Equal(96_000, sr.GetInt32());
        Assert.Equal("fftPeak", doc.RootElement.GetProperty("freqEstimator").GetString());
        Assert.Equal("avgAb", doc.RootElement.GetProperty("freqSource").GetString());
        Assert.Equal("hann", doc.RootElement.GetProperty("iqWindow").GetString());

        var loaded = DmtdSettingsStore.LoadFromFile(path);
        Assert.Equal(original.DeviceId, loaded.DeviceId);
        Assert.Equal(original.SampleRate, loaded.SampleRate);
        Assert.Equal(original.BlockDurationMs, loaded.BlockDurationMs);
        Assert.Equal(original.BeatFrequency, loaded.BeatFrequency);
        Assert.Equal(original.RefFrequency, loaded.RefFrequency);
        Assert.Equal(original.FreqEstimator, loaded.FreqEstimator);
        Assert.Equal(original.FreqSource, loaded.FreqSource);
        Assert.Equal(original.IqWindow, loaded.IqWindow);
        Assert.Equal(original.IqMinMag, loaded.IqMinMag);
        Assert.Equal(original.HistoryRetentionDays, loaded.HistoryRetentionDays);
        Assert.Equal(original.EnableHistoryLogging, loaded.EnableHistoryLogging);
    }

    [Fact]
    public void LoadFromFile_ReadsLegacyPascalCaseJson()
    {
        var path = Path.Combine(_tempDir, "legacy.json");
        const string legacyJson = """
            {
              "DeviceId": "legacy-dev",
              "SampleRate": 48000,
              "BlockDurationMs": 250,
              "BeatFrequency": 800,
              "RefFrequency": 100000000,
              "FreqEstimator": "Fixed",
              "FreqSource": "AvgAb",
              "IqWindow": "None",
              "EnableHistoryLogging": false
            }
            """;
        File.WriteAllText(path, legacyJson);

        var loaded = DmtdSettingsStore.LoadFromFile(path);

        Assert.Equal("legacy-dev", loaded.DeviceId);
        Assert.Equal(48_000, loaded.SampleRate);
        Assert.Equal(250, loaded.BlockDurationMs);
        Assert.Equal(800, loaded.BeatFrequency);
        Assert.Equal(100_000_000, loaded.RefFrequency);
        Assert.Equal(FreqEstimator.Fixed, loaded.FreqEstimator);
        Assert.Equal(FreqSource.AvgAb, loaded.FreqSource);
        Assert.Equal(IqWindow.None, loaded.IqWindow);
        Assert.False(loaded.EnableHistoryLogging);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
