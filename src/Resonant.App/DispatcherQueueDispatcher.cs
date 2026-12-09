using Microsoft.UI.Dispatching;
using Resonant.Core.Audio;

namespace Resonant.App;

/// <summary>Posts work to the WinUI dispatcher queue captured on the UI thread.</summary>
public sealed class DispatcherQueueDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue;

    public DispatcherQueueDispatcher(DispatcherQueue queue)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    }

    /// <remarks>
    /// The queue refuses work once the app is shutting down. Callers on audio and analysis threads must not fail because
    /// the window is closing, so a refused post is reported through the return value instead of an exception. An
    /// exception inside the posted work would end the process on the dispatcher, so it is reported instead.
    /// </remarks>
    public bool Post(Action action) => _queue.TryEnqueue(() =>
    {
        try
        {
            action();
        }
        catch (Exception ex) when (AppErrors.IsRecoverable(ex))
        {
            AppErrors.Report(ex);
        }
    });
}
