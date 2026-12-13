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
