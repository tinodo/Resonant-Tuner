using Resonant.Core.Audio;
using Resonant.Core.Dsp;

namespace Resonant.Audio.Tests;

/// <summary>Handwritten capture fake. Fills the sink with a continuous sine so the real analysis worker has data.</summary>
internal sealed class FakeAudioCapture : IAudioCapture
{
    private readonly double _toneHz;

    public FakeAudioCapture(double toneHz = 110.0)
    {
        _toneHz = toneHz;
    }

    public CaptureStatus Status { get; private set; } = new(CaptureState.Stopped);

    public CaptureStartResult NextResult { get; set; } = new(true, new AudioFormat(48000, 1));

    /// <summary>When set, <see cref="StartAsync"/> throws it, as a driver or Windows API can.</summary>
    public Exception? StartException { get; set; }

    /// <summary>When set, <see cref="StopAsync"/> throws it after the capture has stopped.</summary>
    public Exception? StopException { get; set; }

    /// <summary>When set, <see cref="StartAsync"/> waits for it before it returns, as a slow driver does.</summary>
    public Task? StartBarrier { get; set; }

    public int StartCount { get; private set; }

    public int StopCount { get; private set; }

    public CaptureRequest? LastRequest { get; private set; }

    public event EventHandler<CaptureStatus>? StatusChanged;

    public Task<IReadOnlyList<AudioDeviceInfo>> GetInputDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([new AudioDeviceInfo("default", "Default input", true)]);

    public async Task<CaptureStartResult> StartAsync(CaptureRequest request, ISampleSink sink, CancellationToken cancellationToken = default)
    {
        StartCount++;
        LastRequest = request;
        if (StartException is { } startException)
        {
            throw startException;
        }

        if (StartBarrier is { } barrier)
        {
            await barrier.WaitAsync(cancellationToken);
        }

        var result = NextResult;
        if (!result.Success)
        {
            Status = new CaptureStatus(CaptureState.Error, result.Failure, result.Message);
            return result;
        }

        var rate = result.Format!.SampleRate;
        var samples = new float[rate];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * _toneHz * i / rate));
        }

        sink.Write(samples);
        Status = new CaptureStatus(CaptureState.Running);
        return result;
    }

    public Task StopAsync()
    {
        StopCount++;
        Status = new CaptureStatus(CaptureState.Stopped);
        return StopException is { } stopException ? Task.FromException(stopException) : Task.CompletedTask;
    }

    public void SimulateDeviceLost()
    {
        Status = new CaptureStatus(CaptureState.DeviceLost, CaptureFailureKind.DeviceLost, "Microphone unplugged");
        StatusChanged?.Invoke(this, Status);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeTonePlayer : IReferenceTonePlayer
{
    public bool IsPlaying { get; private set; }

    public ToneResult NextResult { get; set; } = new(true);

    /// <summary>When set, <see cref="PlayAsync"/> throws it instead of returning a result.</summary>
    public Exception? PlayException { get; set; }

    /// <summary>When set, <see cref="StopAsync"/> throws it.</summary>
    public Exception? StopException { get; set; }

    public double? LastFrequency { get; private set; }

    public string? LastOutputDeviceId { get; private set; }

    public int PlayCount { get; private set; }

    public Task? PlaybackBarrier { get; set; }

    public event EventHandler<string>? PlaybackFailed;

    public Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([new AudioDeviceInfo("default", "Default output", true)]);

    public async Task<ToneResult> PlayAsync(double frequencyHz, string? outputDeviceId, CancellationToken cancellationToken = default)
    {
        PlayCount++;
        LastFrequency = frequencyHz;
        LastOutputDeviceId = outputDeviceId;
        if (PlayException is { } playException)
        {
            throw playException;
        }

        if (PlaybackBarrier is { } barrier)
        {
            await barrier.WaitAsync(cancellationToken);
        }

        IsPlaying = NextResult.Success;
        return NextResult;
    }

    public Task StopAsync()
    {
        IsPlaying = false;
        return StopException is { } stopException ? Task.FromException(stopException) : Task.CompletedTask;
    }

    public void SimulateOutputFailure(string message)
    {
        IsPlaying = false;
        PlaybackFailed?.Invoke(this, message);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>An estimator with a defect: every call throws, as a bug on unusual input would.</summary>
internal sealed class ThrowingEstimator : IPitchEstimator
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public PitchEstimate Estimate(ReadOnlySpan<float> samples, int sampleRate, PitchSearchRange range)
    {
        Interlocked.Increment(ref _calls);
        throw new InvalidOperationException("Estimator defect.");
    }
}

/// <summary>Works for a number of calls, then develops a defect.</summary>
internal sealed class FailingAfterEstimator : IPitchEstimator
{
    private readonly YinPitchEstimator _inner = new();
    private readonly int _workingCalls;
    private int _calls;

    public FailingAfterEstimator(int workingCalls)
    {
        _workingCalls = workingCalls;
    }

    public PitchEstimate Estimate(ReadOnlySpan<float> samples, int sampleRate, PitchSearchRange range) =>
        Interlocked.Increment(ref _calls) > _workingCalls
            ? throw new InvalidOperationException("Estimator defect.")
            : _inner.Estimate(samples, sampleRate, range);
}
