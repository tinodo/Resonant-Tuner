using Resonant.Core.Audio;

namespace Resonant.Audio.Tests;

[TestClass]
public sealed class SampleSinkGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class RecordingSink : ISampleSink
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Write(ReadOnlySpan<float> monoSamples) => Interlocked.Increment(ref _calls);
    }

    /// <summary>A sink whose first write stays in progress until the test releases it; later writes return at once.</summary>
    private sealed class BlockingSink : ISampleSink
    {
        private int _entered;
        private int _firstFinished;

        public ManualResetEventSlim FirstEntered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public bool FirstFinished => Volatile.Read(ref _firstFinished) != 0;

        public void Write(ReadOnlySpan<float> monoSamples)
        {
            if (Interlocked.Exchange(ref _entered, 1) != 0)
            {
                return;
            }

            FirstEntered.Set();
            Release.Wait();
            Volatile.Write(ref _firstFinished, 1);
        }
    }

    [TestMethod]
    public void ForwardsWritesUntilItIsClosed()
    {
        var sink = new RecordingSink();
        var gate = new SampleSinkGate(sink);

        Assert.IsTrue(gate.TryWrite(new float[4]));
        Assert.IsTrue(gate.Close(Timeout));
        Assert.IsFalse(gate.TryWrite(new float[4]));

        Assert.AreEqual(1, sink.Calls);
    }

    [TestMethod]
    public async Task CloseWaitsForAWriteThatIsAlreadyRunning()
    {
        var sink = new BlockingSink();
        var gate = new SampleSinkGate(sink);
        var probe = new float[4];
        var write = Task.Run(() => gate.TryWrite(new float[4]));
        try
        {
            Assert.IsTrue(sink.FirstEntered.Wait(Timeout));

            var close = Task.Run(() => gate.Close(Timeout));
            // A probe that gets in before Close has set its flag returns at once; the loop ends when the gate refuses writes.
            Assert.IsTrue(SpinWait.SpinUntil(() => !gate.TryWrite(probe), Timeout), "The gate never refused a write after Close was called.");
            await Task.Delay(100);

            Assert.IsFalse(close.IsCompleted, "Close returned while a write was still running.");
            Assert.IsFalse(sink.FirstFinished);

            sink.Release.Set();

            Assert.IsTrue(await close.WaitAsync(Timeout));
            Assert.IsTrue(await write.WaitAsync(Timeout));
            Assert.IsTrue(sink.FirstFinished);
        }
        finally
        {
            sink.Release.Set();
        }
    }

    [TestMethod]
    public async Task CloseGivesUpWhenAWriteNeverFinishes()
    {
        var sink = new BlockingSink();
        var gate = new SampleSinkGate(sink);
        var write = Task.Run(() => gate.TryWrite(new float[4]));
        try
        {
            Assert.IsTrue(sink.FirstEntered.Wait(Timeout));

            Assert.IsFalse(gate.Close(TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            sink.Release.Set();
        }

        await write.WaitAsync(Timeout);
    }

    [TestMethod]
    public async Task NoWriteReachesTheSinkOnceCloseHasReturned()
    {
        var sink = new RecordingSink();
        var gate = new SampleSinkGate(sink);
        using var stop = new CancellationTokenSource();
        var producers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var samples = new float[64];
            while (!stop.IsCancellationRequested && gate.TryWrite(samples))
            {
            }
        })).ToArray();
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => sink.Calls > 1000, Timeout));

            Assert.IsTrue(gate.Close(Timeout));
            var atClose = sink.Calls;

            await Task.WhenAll(producers).WaitAsync(Timeout);
            Assert.AreEqual(atClose, sink.Calls, "A write reached the sink after Close had returned.");
        }
        finally
        {
            await stop.CancelAsync();
        }
    }
}
