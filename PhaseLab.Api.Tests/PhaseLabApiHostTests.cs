using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using PhaseLab.Api;
using PhaseLab.Api.Host;
using Xunit;

namespace PhaseLab.Api.Tests;

public sealed class PhaseLabApiHostTests
{
    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task StartCapture_WithEmptyBodyAndAsyncModule_SucceedsAndUpdatesStatus()
    {
        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData), asyncStartDelayMs: 30);
        var jitter = new FakeModule("jitter", "Jitter", typeof(FakeJitterData));
        var port = GetFreeLoopbackPort();

        await using var host = new PhaseLabApiHost();
        await host.StartAsync(new ModuleApiRegistry([dmtd, jitter]), new PhaseLabApiOptions { Port = port });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // Empty POST body with no Content-Type header (matches curl / stdlib Python clients).
        using var startResponse = await client.PostAsync("/api/modules/dmtd/capture/start", content: null);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);

        var status = await client.GetFromJsonAsync<ModuleStatusDto>("/api/modules/dmtd/status");
        Assert.NotNull(status);
        Assert.True(status.Capturing);
    }

    [Fact]
    public async Task StartCapture_WithJsonBody_ForwardsParameters()
    {
        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData));
        var port = GetFreeLoopbackPort();

        await using var host = new PhaseLabApiHost();
        await host.StartAsync(new ModuleApiRegistry([dmtd]), new PhaseLabApiOptions { Port = port });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var response = await client.PostAsJsonAsync(
            "/api/modules/dmtd/capture/start",
            new CaptureRequestDto { DeviceId = "dev-2", SampleRate = 192_000 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("dev-2", dmtd.LastStartRequest?.DeviceId);
        Assert.Equal(192_000, dmtd.LastStartRequest?.SampleRate);
    }

    [Fact]
    public async Task StartCapture_WhileOtherModuleIsCapturing_Returns409Conflict()
    {
        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData)) { Capturing = true };
        var jitter = new FakeModule("jitter", "Jitter", typeof(FakeJitterData));
        var port = GetFreeLoopbackPort();

        await using var host = new PhaseLabApiHost();
        await host.StartAsync(new ModuleApiRegistry([dmtd, jitter]), new PhaseLabApiOptions { Port = port });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var response = await client.PostAsync("/api/modules/jitter/capture/start", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var detail = doc.RootElement.GetProperty("detail").GetString();
        Assert.Contains("dmtd", detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(jitter.Capturing);
    }

    [Fact]
    public async Task UnknownModuleAndUnhandledException_ReturnStructuredJsonErrors()
    {
        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData))
        {
            ThrowOnAction = new InvalidOperationException("Unexpected hardware failure")
        };
        var port = GetFreeLoopbackPort();

        await using var host = new PhaseLabApiHost();
        await host.StartAsync(new ModuleApiRegistry([dmtd]), new PhaseLabApiOptions { Port = port });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        using var notFound = await client.GetAsync("/api/modules/nonexistent/status");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        using var notFoundDoc = JsonDocument.Parse(await notFound.Content.ReadAsStringAsync());
        Assert.Contains("nonexistent", notFoundDoc.RootElement.GetProperty("detail").GetString());

        using var serverError = await client.PostAsync("/api/modules/dmtd/actions/boom", content: null);
        Assert.Equal(HttpStatusCode.InternalServerError, serverError.StatusCode);
        using var errorDoc = JsonDocument.Parse(await serverError.Content.ReadAsStringAsync());
        Assert.Equal("Unexpected hardware failure", errorDoc.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task OpenApiSpec_DocumentsConcreteSnapshotDataSchemas()
    {
        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData));
        var jitter = new FakeModule("jitter", "Jitter", typeof(FakeJitterData));
        var port = GetFreeLoopbackPort();

        await using var host = new PhaseLabApiHost();
        await host.StartAsync(new ModuleApiRegistry([dmtd, jitter]), new PhaseLabApiOptions { Port = port });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var json = await client.GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);

        var schemas = doc.RootElement.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty(nameof(FakeDmtdData), out _));
        Assert.True(schemas.TryGetProperty(nameof(FakeJitterData), out _));

        var dataProp = schemas
            .GetProperty(nameof(ModuleSnapshotDto))
            .GetProperty("properties")
            .GetProperty("data");
        var oneOf = dataProp.GetProperty("oneOf");
        Assert.Equal(2, oneOf.GetArrayLength());
    }

    [Fact]
    public async Task StartAsync_WhenPortAlreadyBound_ThrowsAndAllowsRetryOnFreePort()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var dmtd = new FakeModule("dmtd", "DMTD", typeof(FakeDmtdData));
        await using var host = new PhaseLabApiHost();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            host.StartAsync(new ModuleApiRegistry([dmtd]), new PhaseLabApiOptions { Port = busyPort }));

        var freePort = GetFreeLoopbackPort();
        await host.StartAsync(new ModuleApiRegistry([dmtd]), new PhaseLabApiOptions { Port = freePort });

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{freePort}") };
        using var ok = await client.GetAsync("/api");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    private sealed class FakeDmtdData
    {
        public double? PhaseDiffPs { get; init; }
        public double RefFrequencyHz { get; init; }
    }

    private sealed class FakeJitterData
    {
        public double? IntegratedFs { get; init; }
    }

    private sealed class FakeModule : IMeasurementApiModule
    {
        private readonly int _asyncStartDelayMs;

        public FakeModule(string id, string displayName, Type snapshotDataType, int asyncStartDelayMs = 0)
        {
            Id = id;
            DisplayName = displayName;
            SnapshotDataType = snapshotDataType;
            _asyncStartDelayMs = asyncStartDelayMs;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public Type? SnapshotDataType { get; }
        public bool Capturing { get; set; }
        public CaptureRequestDto? LastStartRequest { get; private set; }
        public Exception? ThrowOnAction { get; set; }

        public ModuleInfoDto GetInfo() => new()
        {
            Id = Id,
            DisplayName = DisplayName,
            Capabilities = ["capture"],
            Actions = []
        };

        public ModuleStatusDto GetStatus() => new()
        {
            ModuleId = Id,
            Capturing = Capturing,
            StatusText = Capturing ? "Capturing" : "Ready"
        };

        public ModuleSnapshotDto GetSnapshot() => new()
        {
            ModuleId = Id,
            Timestamp = DateTimeOffset.UtcNow,
            Capturing = Capturing,
            StatusText = Capturing ? "Capturing" : "Ready",
            Data = null
        };

        public IReadOnlyList<AudioDeviceDto> ListDevices() =>
            [new AudioDeviceDto { Id = "dev-1", Name = "Fake Device" }];

        public void RefreshDevices()
        {
        }

        public async Task StartCaptureAsync(CaptureRequestDto? request, CancellationToken cancellationToken = default)
        {
            LastStartRequest = request;
            if (_asyncStartDelayMs > 0)
            {
                await Task.Delay(_asyncStartDelayMs, cancellationToken);
            }

            Capturing = true;
        }

        public void StopCapture() => Capturing = false;

        public ActionResultDto ExecuteAction(string actionId)
        {
            if (ThrowOnAction is not null)
            {
                throw ThrowOnAction;
            }

            return new ActionResultDto { Status = "ok" };
        }
    }
}
