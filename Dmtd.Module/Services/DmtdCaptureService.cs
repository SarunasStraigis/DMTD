using Dmtd.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PhaseLab.UI;
using System.Collections.Concurrent;

namespace Dmtd.Module.Services;

public sealed class DmtdCaptureService : IDisposable
{
    public const int SnapshotFrames = 4096;
    private const int MaxQueuedBlocks = 16;
    private static readonly TimeSpan WorkerShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly Guid MediaSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid MediaSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly StereoRingBuffer _snapshot = new(SnapshotFrames);
    private readonly object _audioBufferLock = new();
    private readonly object _stateLock = new();
    private readonly List<float> _blockLeft = new();
    private readonly List<float> _blockRight = new();

    private MMDevice? _captureDevice;
    private WasapiCapture? _capture;
    private WaveFormat? _activeWaveFormat;
    private volatile bool _capturing;

    private BlockingCollection<(float[] Left, float[] Right)>? _blockQueue;
    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private DmtdProcessor? _processor;
    private DmtdSettings? _settings;
    private DmtdSettings? _effectiveSettings;
    private PhaseHistoryStore? _history;

    private int _blockSize = 192_000;
    private double _refFrequency = 90_000_000;
    private volatile bool _enableHistoryLogging;
    private double _phaseZeroOffsetRad;
    private double? _prevPhaseDiffRadRaw;
    private int _slipCount;
    private DateTimeOffset? _lastSlipTime;

    public event Action<LivePoint>? LivePointAvailable;
    public event Action<string>? ErrorOccurred;

    public bool IsCapturing => _capturing;
    public int SampleRate { get; private set; } = 192_000;

    public StereoRingBuffer Snapshot => _snapshot;

    public void SetHistoryStore(PhaseHistoryStore? history)
    {
        lock (_stateLock)
        {
            _history = history;
            _enableHistoryLogging = history is not null && (_settings?.EnableHistoryLogging ?? false);
        }
    }

    public CaptureStartResult Start(DmtdSettings settings, PhaseHistoryStore? history)
    {
        StopCaptureStream();

        var requestedSampleRate = settings.SampleRate;
        var device = WasapiCaptureFormat.ResolveDevice(settings.DeviceId);
        var mixFormat = device.AudioClient?.MixFormat;
        if (mixFormat is null)
        {
            device.Dispose();
            throw new InvalidOperationException("Audio device is unavailable or has no mix format.");
        }

        if (mixFormat.Channels < 2)
        {
            var friendlyName = device.FriendlyName;
            var ch = mixFormat.Channels;
            device.Dispose();
            throw new InvalidOperationException(
                $"DMTD requires a stereo (2+ channel) audio input device, but '{friendlyName}' reports {ch} channel.");
        }

        _captureDevice = device;
        _capture = new WasapiCapture(device) { ShareMode = AudioClientShareMode.Shared };
        _capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(requestedSampleRate, mixFormat.Channels);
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

        var activeFormat = _capture.WaveFormat;
        SampleRate = activeFormat.SampleRate;
        var effectiveSettings = CreateEffectiveSettings(settings, SampleRate);
        var processor = CreateProcessor(effectiveSettings);
        var queue = new BlockingCollection<(float[] Left, float[] Right)>(MaxQueuedBlocks);
        var cts = new CancellationTokenSource();

        lock (_stateLock)
        {
            _settings = settings;
            _effectiveSettings = effectiveSettings;
            _history = history;
            _refFrequency = settings.RefFrequency;
            _enableHistoryLogging = history is not null && settings.EnableHistoryLogging;
            _phaseZeroOffsetRad = settings.PhaseZeroOffsetRad;
            _prevPhaseDiffRadRaw = null;
            _slipCount = 0;
            _lastSlipTime = null;
            _processor = processor;
        }

        lock (_audioBufferLock)
        {
            _blockLeft.Clear();
            _blockRight.Clear();
            _blockSize = settings.ResolveBlockSize(SampleRate);
            _activeWaveFormat = activeFormat;
            _blockQueue = queue;
            _capturing = true;
        }

        if (requestedSampleRate != SampleRate)
        {
            ErrorOccurred?.Invoke(
                $"Capture opened at {SampleRate} Hz instead of requested {requestedSampleRate} Hz. " +
                "DSP is using the actual capture rate.");
        }

        _workerCts = cts;
        _workerTask = Task.Run(() => WorkerLoop(queue, processor, cts.Token));
        return new CaptureStartResult(requestedSampleRate, SampleRate);
    }

    private static DmtdSettings CreateEffectiveSettings(DmtdSettings source, int actualSampleRate) =>
        new()
        {
            DeviceId = source.DeviceId,
            SampleRate = actualSampleRate,
            BlockDurationMs = source.BlockDurationMs,
            BeatFrequency = source.BeatFrequency,
            FreqEstimator = source.FreqEstimator,
            FreqSource = source.FreqSource,
            IqMinMag = source.IqMinMag,
            IqWindow = source.IqWindow,
            RefFrequency = source.RefFrequency,
            HistoryRetentionDays = source.HistoryRetentionDays,
            EnableHistoryLogging = source.EnableHistoryLogging,
            PhaseContinuousAutoscale = source.PhaseContinuousAutoscale,
            PhaseZeroOffsetRad = source.PhaseZeroOffsetRad,
            PhaseZeroOffsetPs = source.PhaseZeroOffsetPs,
            SavedUnwrapState = source.SavedUnwrapState
        };

    private static DmtdProcessor CreateProcessor(DmtdSettings settings)
    {
        var processor = new DmtdProcessor(settings);
        if (settings.SavedUnwrapState?.Matches(settings) == true)
        {
            processor.RestorePhaseUnwrap(settings.SavedUnwrapState);
        }
        else
        {
            processor.Reset();
        }

        processor.ResetFrequencyTracking();
        return processor;
    }

    public void Stop()
    {
        CaptureUnwrapState();
        StopCaptureStream();
    }

    public void CaptureUnwrapState()
    {
        lock (_stateLock)
        {
            if (_processor is null || _settings is null)
            {
                return;
            }

            _settings.SavedUnwrapState = _processor.ExportUnwrapState(_effectiveSettings ?? _settings);
        }
    }

    private void StopCaptureStream()
    {
        StopAudioCapture();
        StopWorker();
        lock (_audioBufferLock)
        {
            _blockLeft.Clear();
            _blockRight.Clear();
        }
    }

    private void StopAudioCapture()
    {
        lock (_audioBufferLock)
        {
            _capturing = false;
            _activeWaveFormat = null;
        }

        if (_capture is not null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.StopRecording();
            _capture.Dispose();
            _capture = null;
        }

        _captureDevice?.Dispose();
        _captureDevice = null;
    }

    private void StopWorker()
    {
        BlockingCollection<(float[] Left, float[] Right)>? queue;
        lock (_audioBufferLock)
        {
            queue = _blockQueue;
            _blockQueue = null;
        }

        try
        {
            queue?.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        _workerCts?.Cancel();

        var worker = _workerTask;
        var exited = true;
        if (worker is not null)
        {
            try
            {
                exited = worker.Wait(WorkerShutdownTimeout);
            }
            catch (AggregateException)
            {
                // Worker cancelled.
            }
        }

        if (exited)
        {
            queue?.Dispose();
        }

        _workerCts?.Dispose();
        _workerCts = null;
        _workerTask = null;
    }

    private void CleanupFailedStart()
    {
        StopAudioCapture();
        lock (_stateLock)
        {
            _processor = null;
        }

        lock (_audioBufferLock)
        {
            _blockLeft.Clear();
            _blockRight.Clear();
        }
    }

    public void SetPhaseZeroOffset(double offsetRad, double offsetPs)
    {
        lock (_stateLock)
        {
            _phaseZeroOffsetRad = offsetRad;
            if (_settings is not null)
            {
                _settings.PhaseZeroOffsetRad = offsetRad;
                _settings.PhaseZeroOffsetPs = offsetPs;
                if (_processor is not null)
                {
                    _settings.SavedUnwrapState = _processor.ExportUnwrapState(_effectiveSettings ?? _settings);
                }
            }
        }
    }

    public (double Rad, double Ps)? GetLatestRawPhase()
    {
        lock (_stateLock)
        {
            return _prevPhaseDiffRadRaw is null || _refFrequency <= 0
                ? null
                : (_prevPhaseDiffRadRaw.Value, _prevPhaseDiffRadRaw.Value * PhaseMath.PsPerRad(_refFrequency));
        }
    }

    private void WorkerLoop(
        BlockingCollection<(float[] Left, float[] Right)> queue,
        DmtdProcessor processor,
        CancellationToken token)
    {
        try
        {
            foreach (var block in queue.GetConsumingEnumerable(token))
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    ProcessBlock(processor, block.Left, block.Right);
                }
                catch (Exception ex)
                {
                    ErrorOccurred?.Invoke(ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop.
        }
    }

    private void ProcessBlock(DmtdProcessor processor, float[] left, float[] right)
    {
        var result = processor.ProcessBlock(left, right);
        var ts = DateTimeOffset.UtcNow;

        double phaseRad;
        double phasePs;
        var slipK = 0;
        var slipStepRad = 0.0;
        int slipCount;
        DateTimeOffset? lastSlipTime;
        PhaseHistoryStore? history;
        bool logToHistory;

        lock (_stateLock)
        {
            var combinedRad = result.PhaseDiffRad + _phaseZeroOffsetRad;
            phaseRad = PhaseMath.WrapPrincipal(combinedRad);
            phasePs = phaseRad * PhaseMath.PsPerRad(_refFrequency);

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
                        _lastSlipTime = ts;
                    }
                }
            }

            _prevPhaseDiffRadRaw = result.PhaseDiffRad;
            slipCount = _slipCount;
            lastSlipTime = _lastSlipTime;
            history = _history;
            logToHistory = _enableHistoryLogging;
        }

        if (logToHistory)
        {
            history?.Enqueue(ts.ToString("O"), phaseRad, phasePs, result.BeatFreq);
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
            SlipCount = slipCount,
            SlipStepRad = slipStepRad,
            LastSlipTime = lastSlipTime
        });
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || !_capturing)
        {
            return;
        }

        try
        {
            WaveFormat? format;
            lock (_audioBufferLock)
            {
                if (!_capturing || _activeWaveFormat is null)
                {
                    return;
                }

                format = _activeWaveFormat;
            }

            var (left, right) = Deinterleave(e.Buffer, e.BytesRecorded, format);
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
        if (left.Length == 0)
        {
            return;
        }

        var dropped = false;
        lock (_audioBufferLock)
        {
            if (!_capturing || _blockQueue is null)
            {
                return;
            }

            _blockLeft.AddRange(left);
            _blockRight.AddRange(right);

            while (_blockLeft.Count >= _blockSize)
            {
                var blockLeft = _blockLeft.GetRange(0, _blockSize).ToArray();
                var blockRight = _blockRight.GetRange(0, _blockSize).ToArray();
                _blockLeft.RemoveRange(0, _blockSize);
                _blockRight.RemoveRange(0, _blockSize);

                try
                {
                    if (!_blockQueue.TryAdd((blockLeft, blockRight)))
                    {
                        dropped = true;
                    }
                }
                catch (InvalidOperationException)
                {
                    break;
                }
            }
        }

        if (dropped)
        {
            ErrorOccurred?.Invoke("DSP queue full; dropped an audio block.");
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
        lock (_stateLock)
        {
            _processor = null;
        }
    }
}
