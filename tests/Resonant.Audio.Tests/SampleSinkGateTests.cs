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

    /// <summary>A sink whose write stays in progress until the test releases it.</summary>
    private sealed class BlockingSink : ISampleSink
    {
        private int _finished;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Finished => Volatile.Read(ref _finished);

        public void Write(ReadOnlySpan<float> monoSamples)
        {
            Entered.Set();
            Release.Wait();
            Interlocked.Increment(ref _finished);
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
        var write = Task.Run(() => gate.TryWrite(new float[4]));
        Assert.IsTrue(sink.Entered.Wait(Timeout));

        var close = Task.Run(() => gate.Close(Timeout));
        await Task.Delay(150);

        Assert.IsFalse(close.IsCompleted, "Close returned while a write was still running.");
        Assert.IsFalse(gate.TryWrite(new float[4]), "A write was admitted after the gate was closed.");
        Assert.AreEqual(0, sink.Finished);

        sink.Release.Set();

        Assert.IsTrue(await close.WaitAsync(Timeout));
        Assert.IsTrue(await write.WaitAsync(Timeout));
        Assert.AreEqual(1, sink.Finished);
    }

    [TestMethod]
    public async Task CloseGivesUpWhenAWriteNeverFinishes()
    {
        var sink = new BlockingSink();
        var gate = new SampleSinkGate(sink);
        var write = Task.Run(() => gate.TryWrite(new float[4]));
        Assert.IsTrue(sink.Entered.Wait(Timeout));

        Assert.IsFalse(gate.Close(TimeSpan.FromMilliseconds(50)));

        sink.Release.Set();
        await write.WaitAsync(Timeout);
    }

    [TestMethod]
    public async Task NoWriteReachesTheSinkOnceCloseHasReturned()
    {
        var sink = new RecordingSink();
        var gate = new SampleSinkGate(sink);
        var producers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var samples = new float[64];
            while (gate.TryWrite(samples))
            {
            }
        })).ToArray();
        Assert.IsTrue(SpinWait.SpinUntil(() => sink.Calls > 1000, Timeout));

        Assert.IsTrue(gate.Close(Timeout));
        var atClose = sink.Calls;

        await Task.WhenAll(producers).WaitAsync(Timeout);
        Assert.AreEqual(atClose, sink.Calls, "A write reached the sink after Close had returned.");
    }
}
