namespace Verso.FSharp.Kernel;

/// <summary>
/// One of a running cell's console streams, collected as text until the kernel puts it in the cell.
/// Used for debugged runs, where the text has to be read while the cell is stopped.
/// </summary>
/// <remarks>
/// The text is normally read once, after the cell has ended. A cell stopped at a breakpoint has not
/// ended, and the threads it started can still be writing, so reading the text then has to wait its
/// turn between two writes. <see cref="ReadWhileRunning"/> does that by asking through the same
/// writer the console holds, which takes calls one at a time.
/// </remarks>
internal sealed class CellConsoleWriter : StringWriter
{
    // Long enough for a write in progress to finish, and short against the time a stop waits for a
    // person.
    private static readonly TimeSpan StopReadPatience = TimeSpan.FromMilliseconds(100);

    private volatile bool _copyWanted;
    private volatile string _copy = "";

    public CellConsoleWriter()
    {
        Shared = Synchronized(this);
    }

    /// <summary>
    /// The writer to hand to the console. Every call made through it runs alone.
    /// </summary>
    public TextWriter Shared { get; }

    /// <summary>
    /// Everything written so far, read while the cell may still be writing.
    /// </summary>
    public string ReadWhileRunning()
    {
        _copyWanted = true;
        Shared.Flush();
        return _copy;
    }

    /// <summary>
    /// Everything written so far, read by a thread that is about to stop at a breakpoint and is
    /// holding every other thread's stop back while it does. Falls back to the text as it was last
    /// read when a write is in progress and does not finish promptly.
    /// </summary>
    /// <remarks>
    /// A write of a value calls the value's <c>ToString</c> with the console held, and a
    /// <c>ToString</c> the cell wrote can reach a breakpoint of its own. That thread then waits for
    /// this one's stop to be over while this one waits for its write to be over, and neither would
    /// ever move. The console's writer takes its calls one at a time by locking itself, so asking
    /// for that lock with a limit is what breaks the tie.
    /// </remarks>
    public string ReadAtAStop()
    {
        if (!Monitor.TryEnter(Shared, StopReadPatience)) return _copy;
        try
        {
            return ReadWhileRunning();
        }
        finally
        {
            Monitor.Exit(Shared);
        }
    }

    /// <summary>
    /// Takes the copy <see cref="ReadWhileRunning"/> asked for. A flush the cell makes itself finds
    /// nothing asked for and does nothing, as flushing text held in memory always has.
    /// </summary>
    public override void Flush()
    {
        if (!_copyWanted) return;
        _copyWanted = false;
        _copy = ToString();
    }
}
