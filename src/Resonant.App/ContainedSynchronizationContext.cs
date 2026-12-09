namespace Resonant.App;

/// <summary>
/// Wraps the UI thread's synchronization context. An exception escaping an <c>async void</c> method is rethrown on the
/// context it started on, which on the WinUI dispatcher ends the process with a stowed exception (0xC000027B in
/// CoreMessagingXP.dll) before <c>Application.UnhandledException</c> can intervene. Catching it here reports it instead.
/// </summary>
internal sealed class ContainedSynchronizationContext : SynchronizationContext
{
    private readonly SynchronizationContext _inner;

    public ContainedSynchronizationContext(SynchronizationContext inner)
    {
        _inner = inner;
    }

    /// <summary>Wraps the context of the calling thread once; later calls are no-ops.</summary>
    public static void InstallOnCurrentThread()
    {
        if (Current is { } current and not ContainedSynchronizationContext)
        {
            SetSynchronizationContext(new ContainedSynchronizationContext(current));
        }
    }

    public override void Post(SendOrPostCallback d, object? state) => _inner.Post(s => Run(d, s), state);

    public override void Send(SendOrPostCallback d, object? state) => _inner.Send(s => Run(d, s), state);

    public override void OperationStarted() => _inner.OperationStarted();

    public override void OperationCompleted() => _inner.OperationCompleted();

    public override SynchronizationContext CreateCopy() => new ContainedSynchronizationContext(_inner.CreateCopy());

    private static void Run(SendOrPostCallback callback, object? state)
    {
        try
        {
            callback(state);
        }
        catch (Exception ex) when (AppErrors.IsRecoverable(ex))
        {
            AppErrors.Report(ex);
        }
    }
}
