using NAudio.CoreAudioApi;

namespace PhaseLab.UI;

public sealed class AudioDeviceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    public override string ToString() => Name;
}

public static class AudioDeviceEnumerator
{
    public static IReadOnlyList<AudioDeviceInfo> GetInputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<AudioDeviceInfo>();
        foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (endpoint)
            {
                devices.Add(new AudioDeviceInfo
                {
                    Id = endpoint.ID,
                    Name = endpoint.FriendlyName
                });
            }
        }

        return devices;
    }
}

public static class AudioCaptureSampleRates
{
    public static readonly IReadOnlyList<int> Standard = [44_100, 48_000, 88_200, 96_000, 176_400, 192_000];
}
