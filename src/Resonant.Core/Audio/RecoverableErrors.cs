namespace Resonant.Core.Audio;

/// <summary>
/// Audio drivers and Windows media APIs report failures as many different exception types, so audio and UI plumbing
/// treats every exception as survivable except the few that mean the process itself is unsound.
/// </summary>
public static class RecoverableErrors
{
    public static bool IsRecoverable(Exception exception) =>
        exception is not (OutOfMemoryException or AccessViolationException or StackOverflowException
            or InvalidProgramException or BadImageFormatException);
}
