using System.Diagnostics;
using Resonant.Core.Audio;
using Resonant.Core.Dsp;
using Windows.Devices.Enumeration;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Devices;
using Windows.Media.MediaProperties;
using Windows.Media.Render;
using WinRT;
using Resonant.Core.Localization;

namespace Resonant.App.Audio;

/// <summary>
/// Reference tone playback through Windows AudioGraph: frame input node to device output node. Output failure is
/// reported through <see cref="PlaybackFailed"/> and never touches the microphone adapter.
/// </summary>
public sealed class AudioGraphTonePlayer : IReferenceTonePlayer
{
    private static readonly TimeSpan ReleaseWait = TimeSpan.FromMilliseconds(80);

    // Never disposed: a waiter or a releaser racing a disposal would fail or hang. Disposal is the _disposed flag, set under the lock.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    private ToneSession? _session;
    private volatile bool _disposed;

    public bool IsPlaying => Volatile.Read(ref _session) is not null;

    public event EventHandler<string>? PlaybackFailed;

    public async Task<IReadOnlyList<AudioDeviceInfo>> GetOutputDevicesAsync(CancellationToken cancellationToken = default)
    {
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());
        var defaultId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
        var list = new List<AudioDeviceInfo>(devices.Count);
        foreach (var device in devices)
        {
            list.Add(new AudioDeviceInfo(device.Id, device.Name, string.Equals(device.Id, defaultId, StringComparison.OrdinalIgnoreCase)));
        }

        return list;
    }

    public async Task<ToneResult> PlayAsync(double frequencyHz, string? outputDeviceId, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        AudioGraph? graph = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCore();

            var settings = new AudioGraphSettings(AudioRenderCategory.Media);
            if (!string.IsNullOrEmpty(outputDeviceId))
            {
                try
                {
                    settings.PrimaryRenderDevice = await DeviceInformation.CreateFromIdAsync(outputDeviceId);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return new ToneResult(false, Text.Get("The selected output device is no longer available."));
                }
            }

            var graphResult = await AudioGraph.CreateAsync(settings);
            if (graphResult.Status != AudioGraphCreationStatus.Success)
            {
                graphResult.Graph?.Dispose();
                return new ToneResult(false, Text.Format("Windows could not start audio output ({0}).", graphResult.Status));
            }

            graph = graphResult.Graph;
            var outputResult = await graph.CreateDeviceOutputNodeAsync();
            if (outputResult.Status != AudioDeviceNodeCreationStatus.Success)
            {
                graph.Dispose();
                return new ToneResult(false, Text.Format("The output device could not be opened ({0}).", outputResult.Status));
            }

            var format = AudioEncodingProperties.CreatePcm(graph.EncodingProperties.SampleRate, graph.EncodingProperties.ChannelCount, 32);
            format.Subtype = MediaEncodingSubtypes.Float;
            var input = graph.CreateFrameInputNode(format);
            input.AddOutgoingConnection(outputResult.DeviceOutputNode);

            var channels = Math.Max(1, (int)format.ChannelCount);
            var sampleRate = (int)format.SampleRate;
            var synth = new ReferenceToneSynth(sampleRate, frequencyHz, volume: 0.20);
            var overtones = new List<ReferenceToneSynth>();
            for (var harmonic = 2; harmonic <= ReferenceSpectrum.HarmonicCount; harmonic++)
            {
                if (frequencyHz * harmonic >= sampleRate / 2.0)
                {
                    break;
                }

                overtones.Add(new ReferenceToneSynth(sampleRate, frequencyHz * harmonic, volume: 0.20 * ReferenceSpectrum.HarmonicWeight(harmonic)));
            }

            var session = new ToneSession(this, graph, input, outputResult.DeviceOutputNode, synth, [.. overtones], channels);
            Volatile.Write(ref _session, session);

            input.QuantumStarted += session.OnQuantumStarted;
            input.AudioFrameCompleted += OnAudioFrameCompleted;
            graph.UnrecoverableErrorOccurred += session.OnUnrecoverableError;
            session.Output.Start();
            input.Start();
            graph.Start();
            _ = VerifyPlaybackAsync(session);
            return new ToneResult(true);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException) && RecoverableErrors.IsRecoverable(ex))
        {
            // Output devices fail in many ways (a bad frequency, a device that vanished, missing media components). Report
            // it as a failed result and release whatever was built so far.
            if (graph is not null && !ReferenceEquals(graph, Volatile.Read(ref _session)?.Graph))
            {
                DisposeQuietly(graph);
            }

            StopCore();
            return new ToneResult(false, Text.Format("Windows could not start audio output ({0}).", ex.Message));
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
            await StopLockedAsync().ConfigureAwait(false);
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

            // Set under the lock: a play that was already waiting for it then fails instead of building a graph nobody stops.
            _disposed = true;
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Fades the tone out, then releases the graph. The caller holds the lifecycle lock.</summary>
    private async Task StopLockedAsync()
    {
        if (Volatile.Read(ref _session) is { } session)
        {
            session.BeginRelease();
            await Task.Delay(ReleaseWait).ConfigureAwait(false);
        }

        StopCore();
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
            session.Input.QuantumStarted -= session.OnQuantumStarted;
            session.Input.AudioFrameCompleted -= OnAudioFrameCompleted;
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

    private bool IsCurrent(ToneSession session) => ReferenceEquals(Volatile.Read(ref _session), session);

    private static void OnAudioFrameCompleted(AudioFrameInputNode sender, AudioFrameCompletedEventArgs args)
    {
        try
        {
            args.Frame.Dispose();
        }
        catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
        {
            // Raised on the audio thread, possibly while the graph is closing.
            Debug.WriteLine(ex);
        }
    }

    private async Task VerifyPlaybackAsync(ToneSession session)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (IsCurrent(session) && session.RenderedSamples == 0)
        {
            ReportPlaybackFailure(session, Text.Get("The output device did not request any audio. Select another output in Sound & display."));
        }
    }

    private void ReportPlaybackFailure(ToneSession session, string message)
    {
        if (_disposed || !IsCurrent(session) || !session.TryMarkFailureReported())
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _lifecycle.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!IsCurrent(session))
                    {
                        return;
                    }

                    StopCore();
                }
                finally
                {
                    _lifecycle.Release();
                }

                PlaybackFailed?.Invoke(this, message);
            }
            catch (Exception ex) when (RecoverableErrors.IsRecoverable(ex))
            {
                // Runs after the fact on a worker thread (possibly after disposal); there is nobody left to report to.
                Debug.WriteLine(ex);
            }
        });
    }

    /// <summary>
    /// Everything one started graph owns, with its own callbacks. A callback acts only while its own session is the current
    /// one, so a callback of a stopped graph that is still in flight can never fail or render into a later session.
    /// </summary>
    private sealed class ToneSession
    {
        private readonly AudioGraphTonePlayer _owner;
        private readonly ReferenceToneSynth _synth;
        private readonly ReferenceToneSynth[] _harmonics;
        private readonly int _channels;
        private float[] _mono = new float[2048];
        private float[] _harmonicSamples = new float[2048];
        private int _renderedSamples;
        private int _failureReported;

        public ToneSession(
            AudioGraphTonePlayer owner,
            AudioGraph graph,
            AudioFrameInputNode input,
            AudioDeviceOutputNode output,
            ReferenceToneSynth synth,
            ReferenceToneSynth[] harmonics,
            int channels)
        {
            _owner = owner;
            Graph = graph;
            Input = input;
            Output = output;
            _synth = synth;
            _harmonics = harmonics;
            _channels = channels;
        }

        public AudioGraph Graph { get; }

        public AudioFrameInputNode Input { get; }

        public AudioDeviceOutputNode Output { get; }

        public int RenderedSamples => Volatile.Read(ref _renderedSamples);

        public bool TryMarkFailureReported() => Interlocked.Exchange(ref _failureReported, 1) == 0;

        public void BeginRelease()
        {
            _synth.BeginRelease();
            foreach (var overtone in _harmonics)
            {
                overtone.BeginRelease();
            }
        }

        public void OnQuantumStarted(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
        {
            if (!_owner.IsCurrent(this))
            {
                return;
            }

            try
            {
                FillInputQuantum(args);
            }
            catch (Exception exception) when (RecoverableErrors.IsRecoverable(exception))
            {
                _owner.ReportPlaybackFailure(this, Text.Format("Audio rendering failed: {0}", exception.Message));
            }
        }

        public void OnUnrecoverableError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args) =>
            _owner.ReportPlaybackFailure(this, Text.Format("The output device stopped responding ({0}).", args.Error));

        private unsafe void FillInputQuantum(FrameInputNodeQuantumStartedEventArgs args)
        {
            var needed = args.RequiredSamples;
            if (needed <= 0)
            {
                return;
            }

            if (_mono.Length < needed)
            {
                _mono = new float[needed];
                _harmonicSamples = new float[needed];
            }

            _synth.Render(_mono.AsSpan(0, needed));
            foreach (var overtone in _harmonics)
            {
                overtone.Render(_harmonicSamples.AsSpan(0, needed));
                for (var sample = 0; sample < needed; sample++)
                {
                    _mono[sample] += _harmonicSamples[sample];
                }
            }

            var channels = _channels;
            var byteCount = (uint)(needed * channels * sizeof(float));
            var frame = new AudioFrame(byteCount);
            try
            {
                using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
                using (var reference = buffer.CreateReference())
                {
                    reference.As<IMemoryBufferByteAccess>().GetBuffer(out var data, out var capacity);
                    if (data == null || capacity < byteCount)
                    {
                        throw new InvalidOperationException(Text.Get("Windows returned an incomplete output buffer."));
                    }

                    var floats = new Span<float>(data, (int)(capacity / sizeof(float)));
                    for (var i = 0; i < needed; i++)
                    {
                        for (var c = 0; c < channels; c++)
                        {
                            floats[(i * channels) + c] = _mono[i];
                        }
                    }

                    buffer.Length = byteCount;
                }

                Input.AddFrame(frame);
                Interlocked.Add(ref _renderedSamples, needed);
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }
    }
}
