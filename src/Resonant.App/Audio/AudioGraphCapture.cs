using System.Diagnostics;
using Resonant.Core.Audio;
using Windows.Devices.Enumeration;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Capture;
using Windows.Media.Devices;
using Windows.Media.Render;
using WinRT;
using Resonant.Core.Localization;

namespace Resonant.App.Audio;

/// <summary>
/// Microphone capture through Windows AudioGraph: device input node to frame output node. The input is never
/// routed to an output device (no monitoring). The quantum callback only copies one channel to the sink and returns.
/// </summary>
public sealed class AudioGraphCapture : IAudioCapture
{
    private const int MinSampleRate = 32000;

    // A sample write is a short copy; this only bounds the wait when a callback is stuck.
    private static readonly TimeSpan SinkDrainTimeout = TimeSpan.FromMilliseconds(500);

    // Never disposed: a waiter or a releaser racing a disposal would fail or hang. Disposal is the _disposed flag, set under the lock.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _statusSync = new();

    private CaptureSession? _session;
    private bool _disposed;
    private CaptureStatus _status = new(CaptureState.Stopped);

    public CaptureStatus Status
    {
        get
        {
            lock (_statusSync)
            {
                return _status;
            }
        }
    }

    public event EventHandler<CaptureStatus>? StatusChanged;

    public async Task<IReadOnlyList<AudioDeviceInfo>> GetInputDevicesAsync(CancellationToken cancellationToken = default)
    {
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioCaptureSelector());
        var defaultId = MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Default);
        var list = new List<AudioDeviceInfo>(devices.Count);
        foreach (var device in devices)
        {
            list.Add(new AudioDeviceInfo(device.Id, device.Name, string.Equals(device.Id, defaultId, StringComparison.OrdinalIgnoreCase)));
        }

        return list;
    }

    public async Task<CaptureStartResult> StartAsync(CaptureRequest request, ISampleSink sink, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(sink);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        AudioGraph? graph = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCore();
            SetStatus(new CaptureStatus(CaptureState.RequestingPermission));

            DeviceInformation? device = null;
            if (!string.IsNullOrEmpty(request.DeviceId))
            {
                try
                {
                    device = await DeviceInformation.CreateFromIdAsync(request.DeviceId);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return Fail(CaptureFailureKind.DeviceUnavailable, Text.Get("The selected microphone is no longer available. Choose another input and retry."));
                }
            }
            else
            {
                var all = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioCaptureSelector());
                if (all.Count == 0)
                {
                    return Fail(CaptureFailureKind.NoInputDevice, Text.Get("No microphone was found. Connect an input device, then retry."));
                }
            }

            SetStatus(new CaptureStatus(CaptureState.Starting));

            var settings = new AudioGraphSettings(AudioRenderCategory.Other)
            {
                QuantumSizeSelectionMode = QuantumSizeSelectionMode.LowestLatency,
            };

            var graphResult = await AudioGraph.CreateAsync(settings);
            if (graphResult.Status != AudioGraphCreationStatus.Success)
            {
                graphResult.Graph?.Dispose();
                return Fail(
                    graphResult.Status == AudioGraphCreationStatus.FormatNotSupported
                        ? CaptureFailureKind.UnsupportedFormat
                        : CaptureFailureKind.DeviceUnavailable,
                    Text.Format("Windows could not start the audio engine ({0}).", graphResult.Status));
            }

            graph = graphResult.Graph;
            var format = graph.EncodingProperties;
            if (format.SampleRate < MinSampleRate)
            {
                graph.Dispose();
                return Fail(CaptureFailureKind.UnsupportedFormat, Text.Format("The audio engine runs at {0} Hz; this tuner needs at least {1} Hz.", format.SampleRate, MinSampleRate));
            }

            var inputResult = device is null
                ? await graph.CreateDeviceInputNodeAsync(MediaCategory.Other)
                : await graph.CreateDeviceInputNodeAsync(MediaCategory.Other, format, device);
            if (inputResult.Status != AudioDeviceNodeCreationStatus.Success)
            {
                graph.Dispose();
                return inputResult.Status switch
                {
                    AudioDeviceNodeCreationStatus.AccessDenied => Fail(CaptureFailureKind.PermissionDenied, Text.Get("Microphone access is off. Enable access in Windows Settings, then retry.")),
                    AudioDeviceNodeCreationStatus.FormatNotSupported => Fail(CaptureFailureKind.UnsupportedFormat, Text.Get("This microphone's audio format is not supported.")),
                    AudioDeviceNodeCreationStatus.DeviceNotAvailable => Fail(CaptureFailureKind.DeviceUnavailable, Text.Get("The microphone is unavailable or in use. Close other apps using it, then retry.")),
                    _ => Fail(CaptureFailureKind.Unknown, Text.Format("The microphone could not be opened ({0}).", inputResult.Status)),
                };
            }

            var input = inputResult.DeviceInputNode;
            var output = graph.CreateFrameOutputNode(format);
            input.AddOutgoingConnection(output);

            var channels = Math.Max(1, (int)format.ChannelCount);
            var channelIndex = request.ChannelIndex >= 0 && request.ChannelIndex < channels ? request.ChannelIndex : 0;
            var usingDefaultDevice = device is null;
            var session = new CaptureSession(this, graph, output, sink, channels, channelIndex, usingDefaultDevice);
            Volatile.Write(ref _session, session);

            graph.QuantumStarted += session.OnQuantumStarted;
            graph.UnrecoverableErrorOccurred += session.OnUnrecoverableError;
            if (usingDefaultDevice)
            {
                MediaDevice.DefaultAudioCaptureDeviceChanged += session.OnDefaultCaptureDeviceChanged;
            }

            graph.Start();
            SetStatus(new CaptureStatus(CaptureState.Running));

            // Whether Windows applied raw (unprocessed) capture cannot be confirmed here, so it is reported as unknown.
            return new CaptureStartResult(true, new AudioFormat((int)format.SampleRate, channels));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException) && RecoverableErrors.IsRecoverable(ex))
        {
            // Drivers and Windows report failures as many exception types (access denied, not implemented, missing media
            // components, ...). Starting is reported as a failed result, and a half-built graph is released here.
            if (graph is not null && !ReferenceEquals(graph, Volatile.Read(ref _session)?.Graph))
            {
                DisposeQuietly(graph);
            }

            StopCore();
            return Fail(CaptureFailureKind.Unknown, Text.Format("The microphone could not be started: {0}", ex.Message));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            StopCore();
            SetStatus(new CaptureStatus(CaptureState.Stopped));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            // Set under the lock: a start that was already waiting for it then fails instead of building a graph nobody stops.
            _disposed = true;
            StopCore();
            SetStatus(new CaptureStatus(CaptureState.Stopped));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private CaptureStartResult Fail(CaptureFailureKind failure, string message)
    {
        SetStatus(new CaptureStatus(CaptureState.Error, failure, message));
        return CaptureStartResult.Failed(failure, message);
    }

    private void StopCore()
    {
        // Callbacks that are still in flight, or queued, belong to a session that is no longer current and are ignored.
        var session = Interlocked.Exchange(ref _session, null);
        if (session is null)
        {
            return;
        }

        var graph = session.Graph;
        try
        {
            MediaDevice.DefaultAudioCaptureDeviceChanged -= session.OnDefaultCaptureDeviceChanged;
            graph.QuantumStarted -= session.OnQuantumStarted;
            graph.UnrecoverableErrorOccurred -= session.OnUnrecoverableError;
            graph.Stop();
        }
        catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
        {
            // A graph whose device has vanished can refuse to stop; it still has to be released.
            Debug.WriteLine(ex);
        }
        finally
        {
            // A sample write that is already running must finish before the caller clears or reuses the shared sink.
            session.CloseSink();
            DisposeQuietly(graph);
        }
    }

    private static void DisposeQuietly(AudioGraph graph)
    {
        try
        {
            graph.Dispose();
        }
        catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
        {
            Debug.WriteLine(ex);
        }
    }

    private void SetStatus(CaptureStatus status)
    {
        lock (_statusSync)
        {
            _status = status;
        }

        if (StatusChanged is not { } handlers)
        {
            return;
        }

        // Also raised from audio and driver threads: one failing subscriber must not end the process.
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<CaptureStatus>)handler)(this, status);
            }
            catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
            {
                Debug.WriteLine(ex);
            }
        }
    }

    private bool IsCurrent(CaptureSession session) => ReferenceEquals(Volatile.Read(ref _session), session);

    /// <summary>
    /// A status change that ends the capture makes the controller stop and dispose this very graph. That must not happen
    /// inside the audio engine's own callback (the engine could end up waiting on itself), so it is raised from a worker once
    /// the callback has returned. The session check and the publication happen under the lifecycle lock that serializes
    /// session replacement, so a report of a replaced session can never become the status of its successor.
    /// </summary>
    private void ReportFromCallback(CaptureSession session, CaptureStatus status) =>
        _ = Task.Run(async () =>
        {
            try
            {
                await _lifecycle.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (IsCurrent(session))
                    {
                        SetStatus(status);
                    }
                }
                finally
                {
                    _lifecycle.Release();
                }
            }
            catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
            {
                Debug.WriteLine(ex);
            }
        });

    /// <summary>
    /// Everything one started graph owns, with its own callbacks. A callback acts only while its own session is the current
    /// one, so a callback of a stopped graph that is still in flight can never feed, fail or stop a later session.
    /// </summary>
    private sealed class CaptureSession
    {
        private readonly AudioGraphCapture _owner;
        private readonly SampleSinkGate _sink;
        private float[] _mono = new float[4096];
        private int _failed;

        public CaptureSession(AudioGraphCapture owner, AudioGraph graph, AudioFrameOutputNode output, ISampleSink sink, int channels, int channelIndex, bool usingDefaultDevice)
        {
            _owner = owner;
            _sink = new SampleSinkGate(sink);
            Graph = graph;
            Output = output;
            Channels = channels;
            ChannelIndex = channelIndex;
            UsingDefaultDevice = usingDefaultDevice;
        }

        public AudioGraph Graph { get; }

        public bool UsingDefaultDevice { get; }

        private AudioFrameOutputNode Output { get; }

        private int Channels { get; }

        private int ChannelIndex { get; }

        /// <summary>Ends this session's access to the shared sink and waits for a write that is already running.</summary>
        public void CloseSink()
        {
            if (!_sink.Close(SinkDrainTimeout))
            {
                Debug.WriteLine("A capture callback did not finish its sample write in time.");
            }
        }

        // Owned by the session rather than the capture: a notification that was queued for an earlier subscription
        // can only ever report that earlier session, which the lifecycle check then discards.
        public void OnDefaultCaptureDeviceChanged(object sender, DefaultAudioCaptureDeviceChangedEventArgs args)
        {
            if (UsingDefaultDevice && args.Role == AudioDeviceRole.Default)
            {
                _owner.ReportFromCallback(this, new CaptureStatus(
                    CaptureState.DeviceLost,
                    CaptureFailureKind.DeviceLost,
                    Text.Get("The default microphone changed. Press Start to listen on the new device.")));
            }
        }

        public void OnQuantumStarted(AudioGraph sender, object args)
        {
            if (!_owner.IsCurrent(this))
            {
                return;
            }

            try
            {
                using var frame = Output.GetFrame();
                CopyFrame(frame);
            }
            catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
            {
                // This runs on the audio engine's own thread, where an escaping exception would end the process. A callback that
                // races with Stop belongs to a session that is no longer current and is expected; any other failure is reported once.
                if (_owner.IsCurrent(this) && Interlocked.Exchange(ref _failed, 1) == 0)
                {
                    Debug.WriteLine(ex);
                    _owner.ReportFromCallback(this, new CaptureStatus(
                        CaptureState.Error,
                        CaptureFailureKind.Unknown,
                        Text.Get("The audio input stopped unexpectedly.")));
                }
            }
        }

        public void OnUnrecoverableError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) =>
            _owner.ReportFromCallback(this, new CaptureStatus(
                CaptureState.DeviceLost,
                CaptureFailureKind.DeviceLost,
                Text.Get("The microphone stopped responding. Reconnect it, then press Start.")));

        private unsafe void CopyFrame(AudioFrame frame)
        {
            using var buffer = frame.LockBuffer(AudioBufferAccessMode.Read);
            using var reference = buffer.CreateReference();
            reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out var capacity);

            var byteCount = (int)Math.Min(buffer.Length, capacity);
            var floatCount = byteCount / sizeof(float);
            var channels = Channels;
            var frames = floatCount / channels;
            if (frames <= 0)
            {
                return;
            }

            if (_mono.Length < frames)
            {
                _mono = new float[frames];
            }

            var interleaved = new ReadOnlySpan<float>(data, floatCount);
            var channel = ChannelIndex;
            var mono = _mono;
            for (var i = 0; i < frames; i++)
            {
                mono[i] = interleaved[(i * channels) + channel];
            }

            // The gate refuses the samples once the session was closed; the closer waits for a write that is already running.
            _sink.TryWrite(mono.AsSpan(0, frames));
        }
    }
}
