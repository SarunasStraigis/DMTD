namespace PhaseLab.Api;

public interface IMeasurementApiModule
{
    string Id { get; }
    string DisplayName { get; }
    Type? SnapshotDataType => null;

    ModuleInfoDto GetInfo();
    ModuleStatusDto GetStatus();
    ModuleSnapshotDto GetSnapshot();
    IReadOnlyList<AudioDeviceDto> ListDevices();
    void RefreshDevices();
    Task StartCaptureAsync(CaptureRequestDto? request, CancellationToken cancellationToken = default);
    void StopCapture();
    ActionResultDto ExecuteAction(string actionId);
}
