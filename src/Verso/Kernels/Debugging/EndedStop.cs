using System.Runtime.ExceptionServices;

namespace Verso.Kernels.Debugging;

/// <summary>
/// The exception that ends code waiting at a breakpoint when the user stops its cell, and the
/// watch that keeps that exception from ending the process.
/// </summary>
/// <remarks>
/// <para>
/// Throwing is the only way to end a thread without running any more of its code. On the cell's
/// own thread the kernel catches the exception, and a task keeps it for whoever waits on the task.
/// A thread the cell started itself, or work it queued on the thread pool, has nobody above it to
/// catch anything, and .NET ends the process when an exception leaves such a thread.
/// </para>
/// <para>
/// .NET lets one handler per process say that an exception leaving a thread has been dealt with,
/// and refuses a second. That one place belongs to the application, so it is taken only when a
/// stop is about to be ended, and an application that took it first keeps it. Its own handler is
/// then the one asked about the exception, which it sees as an
/// <see cref="OperationCanceledException"/>. Every exception but this one is answered as if there
/// were no handler at all.
/// </para>
/// </remarks>
internal static class EndedStop
{
    // Tells this exception apart from every other cancellation. Nothing else is given this token.
    // The token is used rather than a type of exception because it survives an async method: when
    // one is cancelled, waiting on its task throws a new exception that carries only the token.
    private static readonly CancellationToken Mark = CreateMark();

    // Run once, and a second thread ending a stop waits for it, so neither throws unwatched.
    private static readonly Lazy<bool> Watching = new(Watch);

    /// <summary>
    /// The exception to throw in place of running on. The caller throws it on the thread that was
    /// to stop.
    /// </summary>
    public static OperationCanceledException Create()
    {
        _ = Watching.Value;
        return new OperationCanceledException(Mark);
    }

    /// <summary>
    /// Whether an exception exists only because a stop was ended: it is the one thrown here, or it
    /// wraps that one and nothing else.
    /// </summary>
    public static bool IsCauseOf(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException canceled && canceled.CancellationToken == Mark)
                return true;

            // One failure among several that is not ours is the cell's to answer for.
            if (current is AggregateException several)
                return several.InnerExceptions.Count > 0 && several.InnerExceptions.All(IsCauseOf);
        }

        return false;
    }

    private static bool Watch()
    {
        try
        {
            ExceptionHandling.SetUnhandledExceptionHandler(IsCauseOf);
            return true;
        }
        catch (InvalidOperationException)
        {
            // The application has a handler of its own, and there is no adding to it from here.
            return false;
        }
    }

    private static CancellationToken CreateMark()
    {
        var source = new CancellationTokenSource();
        source.Cancel();
        return source.Token;
    }
}
