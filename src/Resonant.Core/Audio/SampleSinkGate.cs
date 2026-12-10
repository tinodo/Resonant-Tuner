using System.Diagnostics;

namespace Resonant.Core.Audio;

/// <summary>
/// Lets one capture session write to a sink that later sessions reuse, and lets its owner end that access for good:
/// <see cref="Close"/> returns only after every write that was already admitted has finished, so the sink can then be cleared
/// or handed to the next session without a stale callback still writing. Writers never wait.
/// </summary>
public sealed class SampleSinkGate
{
    private readonly ISampleSink _sink;
    private int _writers;
    private int _closed;

    public SampleSinkGate(ISampleSink sink)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    }

    /// <summary>Forwards the samples unless the gate is closed. Never blocks; returns false when nothing was written.</summary>
    public bool TryWrite(ReadOnlySpan<float> monoSamples)
    {
        // Announce the write first, then look at the flag: with Close doing the opposite (flag, then count), either this
        // writer sees the closed flag or Close sees this writer.
        Interlocked.Increment(ref _writers);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            _sink.Write(monoSamples);
            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _writers);
        }
    }

    /// <summary>
    /// Refuses further writes, then waits for the ones already running. Returns false if they did not finish within the
    /// timeout: a write is a short copy, so that means the writer is stuck and the caller must not wait for it any longer.
    /// </summary>
    public bool Close(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _closed, 1);
        var started = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (Volatile.Read(ref _writers) != 0)
        {
            if (Stopwatch.GetElapsedTime(started) > timeout)
            {
                return false;
            }

            spin.SpinOnce();
        }

        return true;
    }
}
