using Dmtd.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhaseLab.UI;
using System.Collections.Concurrent;

namespace Dmtd.Module.Services;

public sealed class DmtdCaptureService : IDisposable
{
    public const int SnapshotFrames = 4096;
    private static readonly TimeSpan WorkerShutdownTimeout = TimeSpan.FromMilliseconds(500);

    private readonly StereoRingBuffer _snapshot = new(SnapshotFrames);
    private readonly ConcurrentQueue<(float[] Left, float[] Right)> _blockQueue = new();
    private WasapiCapture? _capture;
    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private TaskCompletionSource? _workerExited;
    private volatile bool _shutdownFailed;
    private DmtdSettings? _settings;
    private PhaseHistoryStore? _history;

    private readonly List<float> _blockLeft = new();
    private readonly List<float> _blockRight = new();

    private double _phaseZeroOffsetRad;
    private double? _prevPhaseDiffRadRaw;
    private int _slipCount;
    private int _lastSlipK;
    private double _lastSlipStepRad;
    private DateTimeOffset? _lastSlipTime;
    private DmtdProcessor? _processor;
    private ProcessorConfig? _processorConfig;

    public event Action<LivePoint>? LivePointAvailable;
    public event Action<string>? ErrorOccurred;

    public bool IsCapturing => _capture is not null;
    public int SampleRate { get; private set; } = 192_000;

    public StereoRingBuffer Snapshot => _snapshot;

    public void SetHistoryStore(PhaseHistoryStore? history) => _history = history;

    public CaptureStartResult Start(DmtdSettings settings, PhaseHistoryStore? history)
    {
        if (_shutdownFailed)
        {
            throw new InvalidOperationException(
                "Previous capture did not shut down cleanly. Restart PhaseLab before starting again.");
        }

        StopCaptureStream();

        var requestedSampleRate = settings.SampleRate;
        _settings = settings;
        _history = history;
        _phaseZeroOffsetRad = settings.PhaseZeroOffsetRad;
        _prevPhaseDiffRadRaw = null;
        _slipCount = 0;
        _blockLeft.Clear();
        _blockRight.Clear();

        var device = WasapiCaptureFormat.ResolveDevice(settings.DeviceId);
        var mixFormat = device.AudioClient?.MixFormat
            ?? throw new InvalidOperationException("Audio device is unavailable or has no mix format.");
        if (mixFormat.Channels < 2)
        {
            throw new InvalidOperationException(
                $"DMTD requires a stereo (2+ channel) audio input device, but '{device.FriendlyName}' reports {mixFormat.Channels} channel.");
        }

        _capture = new WasapiCapture(device) { ShareMode = AudioClientShareMode.Shared };
        var channelCount = mixFormat.Channels;
        _capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(requestedSampleRate, channelCount);
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        try
        {
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            CleanupFailedStart();
            throw new InvalidOperationException(
                $"Could not open device at {requestedSampleRate} Hz. " +
                $"Set the sample rate in Focusrite Control / Windows Sound, then try again. ({ex.Message})",
                ex);
        }

        if (_capture.WaveFormat.Channels < 2)
        {
            var actualChannels = _capture.WaveFormat.Channels;
            CleanupFailedStart();
            throw new InvalidOperationException(
                $"DMTD requires a stereo (2+ channel) capture stream, but the device opened with {actualChannels} channel.");
        }

        SampleRate = _capture.WaveFormat.SampleRate;
        if (settings.SampleRate != SampleRate)
        {
            settings.SampleRate = SampleRate;
        }

        InitializeProcessorForCaptureStart(settings);

        if (requestedSampleRate != SampleRate)
        {
            ErrorOccurred?.Invoke(
                $"Capture opened at {SampleRate} Hz instead of requested {requestedSampleRate} Hz. " +
                "DSP is using the actual capture rate.");
        }

        _workerExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workerCts = new CancellationTokenSource();
        _workerTask = Task.Run(() => WorkerLoop(_workerCts.Token));
        return new CaptureStartResult(requestedSampleRate, SampleRate);
    }

    /// <summary>Apply configuration changes while capturing (e.g. after Save Configuration).</summary>
    public void ApplySettings(DmtdSettings settings)
    {
        _settings = settings;
        InitializeProcessor(settings, preserveLiveUnwrap: _processor is not null);
    }

    private void InitializeProcessorForCaptureStart(DmtdSettings settings) =>
        InitializeProcessor(settings, preserveLiveUnwrap: false);

    private void InitializeProcessor(DmtdSettings settings, bool preserveLiveUnwrap)
    {
        DspUnwrapState? liveUnwrap = null;
        if (preserveLiveUnwrap && _processor is not null && _settings is not null)
        {
            liveUnwrap = _processor.ExportUnwrapState(_settings);
        }

        _processor = new DmtdProcessor(settings);
        if (liveUnwrap?.Matches(settings) == true)
        {
            _processor.RestorePhaseUnwrap(liveUnwrap);
        }
        else if (settings.SavedUnwrapState?.Matches(settings) == true)
        {
            _processor.RestorePhaseUnwrap(settings.SavedUnwrapState);
        }
        else
        {
            _processor.Reset();
        }

        _processor.ResetFrequencyTracking();
        _processorConfig = ProcessorConfig.From(settings);
    }

    public void Stop()
    {
        CaptureUnwrapState();
        StopCaptureStream();
    }

    public void CaptureUnwrapState()
    {
        if (_processor is null || _settings is null)
        {
            return;
        }

        _settings.SavedUnwrapState = _processor.ExportUnwrapState(_settings);
    }

    private void StopCaptureStream()
    {
        StopAudioCapture();
        DrainBlockQueue();
        StopWorker();
        _blockLeft.Clear();
        _blockRight.Clear();
    }

    private void StopAudioCapture()
    {
        if (_capture is null)
        {
            return;
        }

        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _capture.StopRecording();
        _capture.Dispose();
        _capture = null;
    }

    private void StopWorker()
    {
        _workerCts?.Cancel();

        var worker = _workerTask;
        var exited = _workerExited;
        if (worker is not null && exited is not null)
        {
            try
            {
                if (!exited.Task.Wait(WorkerShutdownTimeout))
                {
                    _shutdownFailed = true;
                }
            }
            catch (AggregateException)
            {
                // Worker cancelled.
            }
        }

        _workerCts?.Dispose();
        _workerCts = null;
        _workerTask = null;
        _workerExited = null;
    }

    private void DrainBlockQueue()
    {
        while (_blockQueue.TryDequeue(out _))
        {
        }
    }

    private void CleanupFailedStart()
    {
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.Dispose();
            _capture = null;
        }

        _processor = null;
        _processorConfig = null;
        DrainBlockQueue();
        _blockLeft.Clear();
        _blockRight.Clear();
    }

    public void SetPhaseZeroOffset(double offsetRad, double offsetPs)
    {
        _phaseZeroOffsetRad = offsetRad;
        if (_settings is not null)
        {
            _settings.PhaseZeroOffsetRad = offsetRad;
            _settings.PhaseZeroOffsetPs = offsetPs;
        }

        CaptureUnwrapState();
    }

    public (double Rad, double Ps)? GetLatestRawPhase()
    {
        return _prevPhaseDiffRadRaw is null || _settings is null
            ? null
            : (_prevPhaseDiffRadRaw.Value, _prevPhaseDiffRadRaw.Value * PhaseMath.PsPerRad(_settings.RefFrequency));
    }

    private void WorkerLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!_blockQueue.TryDequeue(out var block))
                {
                    Thread.Sleep(1);
                    continue;
                }

                try
                {
                    ProcessBlock(block.Left, block.Right);
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke(ex.Message);
                }
            }
        }
        finally
        {
            _workerExited?.TrySetResult();
        }
    }

    private void ProcessBlock(float[] left, float[] right)
    {
        if (_processor is null || _settings is null)
        {
            return;
        }

        var result = _processor.ProcessBlock(left, right);

        var combinedRad = result.PhaseDiffRad + _phaseZeroOffsetRad;
        var phaseRad = PhaseMath.WrapPrincipal(combinedRad);
        var phasePs = phaseRad * PhaseMath.PsPerRad(_settings.RefFrequency);
        var ts = DateTimeOffset.UtcNow;

        var slipK = 0;
        var slipStepRad = 0.0;
        if (_prevPhaseDiffRadRaw is not null)
        {
            var step = result.PhaseDiffRad - _prevPhaseDiffRadRaw.Value;
            var k = (int)Math.Round(step / (2.0 * Math.PI));
            if (k != 0)
            {
                var residual = step - k * 2.0 * Math.PI;
                if (Math.Abs(residual) < 0.35)
                {
                    slipK = k;
                    slipStepRad = step;
                    _slipCount++;
                    _lastSlipK = k;
                    _lastSlipStepRad = step;
                    _lastSlipTime = ts;
                }
            }
        }

        _prevPhaseDiffRadRaw = result.PhaseDiffRad;
        if (_settings.EnableHistoryLogging)
        {
            _history?.Enqueue(ts.ToString("O"), phaseRad, phasePs, result.BeatFreq);
        }

        LivePointAvailable?.Invoke(new LivePoint
        {
            Timestamp = ts,
            PhaseDiffRad = phaseRad,
            PhaseDiffPs = phasePs,
            BeatFreq = result.BeatFreq,
            PhaseAPs = result.PhaseAPs,
            PhaseBPs = result.PhaseBPs,
            PhaseADeg = result.PhaseADeg,
            PhaseBDeg = result.PhaseBDeg,
            RmsA = result.RmsA,
            RmsB = result.RmsB,
            SlipK = slipK,
            SlipCount = _slipCount,
            SlipStepRad = slipStepRad,
            LastSlipTime = _lastSlipTime
        });
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_capture is null || e.BytesRecorded == 0)
        {
            return;
        }

        try
        {
            var (left, right) = Deinterleave(e.Buffer, e.BytesRecorded, _capture.WaveFormat);
            if (left.Length == 0)
            {
                return;
            }

            _snapshot.Write(left, right);
            AppendSamples(left, right);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(ex.Message);
        }
    }

    private void AppendSamples(float[] left, float[] right)
    {
        if (_settings is null || left.Length == 0)
        {
            return;
        }

        _blockLeft.AddRange(left);
        _blockRight.AddRange(right);

        var blockSize = _settings.ResolveBlockSize(SampleRate);
        while (_blockLeft.Count >= blockSize)
        {
            var blockLeft = _blockLeft.GetRange(0, blockSize).ToArray();
            var blockRight = _blockRight.GetRange(0, blockSize).ToArray();
            _blockLeft.RemoveRange(0, blockSize);
            _blockRight.RemoveRange(0, blockSize);
            _blockQueue.Enqueue((blockLeft, blockRight));
        }
    }

    private static (float[] Left, float[] Right) Deinterleave(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        if (format.Channels < 2)
        {
            throw new NotSupportedException(
                $"DMTD requires at least 2 capture channels, but stream format has {format.Channels}.");
        }

        var isFloat = IsIeeeFloat(format);
        var isPcm = IsPcm(format);
        var bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            throw new NotSupportedException($"Unsupported capture bit depth: {format.BitsPerSample}-bit.");
        }

        var frameBytes = bytesPerSample * format.Channels;
        var frameCount = bytesRecorded / frameBytes;
        var left = new float[frameCount];
        var right = new float[frameCount];

        if (isFloat && format.BitsPerSample == 32)
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                var offset = frame * frameBytes;
                left[frame] = BitConverter.ToSingle(buffer, offset);
                right[frame] = BitConverter.ToSingle(buffer, offset + 4);
            }

            return (left, right);
        }

        if (isPcm && format.BitsPerSample == 32)
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                var offset = frame * frameBytes;
                left[frame] = BitConverter.ToInt32(buffer, offset) / 2147483648f;
                right[frame] = BitConverter.ToInt32(buffer, offset + 4) / 2147483648f;
            }

            return (left, right);
        }

        if (isPcm && format.BitsPerSample == 24)
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                var offset = frame * frameBytes;
                left[frame] = ReadPcm24(buffer, offset);
                right[frame] = ReadPcm24(buffer, offset + 3);
            }

            return (left, right);
        }

        if (isPcm && format.BitsPerSample == 16)
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                var offset = frame * frameBytes;
                left[frame] = BitConverter.ToInt16(buffer, offset) / 32768f;
                right[frame] = BitConverter.ToInt16(buffer, offset + 2) / 32768f;
            }

            return (left, right);
        }

        throw new NotSupportedException(
            $"Unsupported capture format: {format.Encoding}, {format.BitsPerSample}-bit.");
    }

    private static readonly Guid MediaSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid MediaSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private static bool IsIeeeFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat ||
        (format is WaveFormatExtensible ext && ext.SubFormat == MediaSubtypeIeeeFloat);

    private static bool IsPcm(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.Pcm ||
        (format is WaveFormatExtensible ext && ext.SubFormat == MediaSubtypePcm);

    private static float ReadPcm24(byte[] buffer, int offset)
    {
        var raw = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
        if ((raw & 0x800000) != 0)
        {
            raw |= unchecked((int)0xFF000000);
        }

        return raw / 8388608f;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            ErrorOccurred?.Invoke(e.Exception.Message);
        }
    }

    public void Dispose()
    {
        CaptureUnwrapState();
        StopCaptureStream();
        _processor = null;
        _processorConfig = null;
    }

    private readonly record struct ProcessorConfig(
        int SampleRate,
        double BeatFrequency,
        double RefFrequency,
        FreqEstimator FreqEstimator,
        FreqSource FreqSource,
        double IqMinMag,
        IqWindow IqWindow)
    {
        public static ProcessorConfig From(DmtdSettings settings) =>
            new(
                settings.SampleRate,
                settings.BeatFrequency,
                settings.RefFrequency,
                settings.FreqEstimator,
                settings.FreqSource,
                settings.IqMinMag,
                settings.IqWindow);
    }
}
