using System.Diagnostics;
using Resonant.Core.Audio;

namespace Resonant.App;

/// <summary>
/// Last line of defence for errors nobody handled. A tuner has nothing to lose by carrying on, so a survivable error is shown
/// in the message bar and the app keeps running. A burst of errors (a fault that repeats every frame) is not hidden: past the
/// limit the process is allowed to fail rather than linger as a frozen window.
/// </summary>
internal static class AppErrors
{
    private const int StormLimit = 8;
    private static readonly TimeSpan StormWindow = TimeSpan.FromSeconds(10);
    private static readonly Queue<DateTime> Recent = new();

    /// <summary>Raised on any thread; subscribers must marshal to the UI themselves.</summary>
    public static event Action<Exception>? Reported;

    public static bool IsRecoverable(Exception exception) => RecoverableErrors.IsRecoverable(exception);

    /// <summary>Records an unexpected error and tells the UI. Never throws.</summary>
    public static void Report(Exception exception)
    {
        Debug.WriteLine(exception);
        try
        {
            Reported?.Invoke(exception);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            Debug.WriteLine(ex);
        }
    }

    /// <summary>For <c>Application.UnhandledException</c>: true when the error is survivable and the app should carry on.</summary>
    public static bool TryHandle(Exception? exception)
    {
        if (exception is null || !IsRecoverable(exception) || IsStorm())
        {
            return false;
        }

        Report(exception);
        return true;
    }

    private static bool IsStorm()
    {
        lock (Recent)
        {
            var now = DateTime.UtcNow;
            while (Recent.Count > 0 && now - Recent.Peek() > StormWindow)
            {
                Recent.Dequeue();
            }

            Recent.Enqueue(now);
            return Recent.Count > StormLimit;
        }
    }
}
