using Verso.Abstractions;

namespace Verso.Kernels.Debugging;

/// <summary>
/// Puts one of a cell's console streams into the cell. An ordinary run does that once, when it
/// ends. A cell stopped at a breakpoint has not ended, and what it printed on the way there is
/// part of what the user stopped to look at, so a debugged run also shows the text each time
/// the cell stops. It is one block that grows, and the cell ends up holding the same text an
/// ordinary run would have left.
/// </summary>
internal sealed class ConsoleBlock
{
    private readonly object _gate = new();
    private readonly IExecutionContext _context;
    private readonly CellConsoleWriter _writer;
    private readonly string _blockId;
    private readonly Func<string, CellOutput> _toOutput;

    private int _shownLength;
    private bool _shown;
    private bool _closed;

    public ConsoleBlock(
        IExecutionContext context, CellConsoleWriter writer, string blockId, Func<string, CellOutput> toOutput)
    {
        _context = context;
        _writer = writer;
        _blockId = blockId;
        _toOutput = toOutput;
    }

    /// <summary>
    /// Shows what the cell has written so far. Called as the cell stops, on the thread that is
    /// stopping.
    /// </summary>
    public void ShowSoFar()
    {
        lock (_gate)
        {
            if (_closed) return;

            // Text is only ever added, so the same length is the same text.
            var text = _writer.ReadAtAStop();
            if (text.Length == _shownLength) return;

            try
            {
                _context.UpdateOutputAsync(_blockId, _toOutput(text)).GetAwaiter().GetResult();
            }
            catch (NotSupportedException)
            {
                // This host cannot change an output it has already been given. The text
                // arrives when the cell ends, as it does in an ordinary run.
                _closed = true;
                return;
            }

            _shown = true;
            _shownLength = text.Length;
        }
    }

    /// <summary>
    /// Writes the stream's whole text now that the run has ended. Returns the output, or
    /// <c>null</c> when the cell wrote nothing to this stream.
    /// </summary>
    public async Task<CellOutput?> FinishAsync()
    {
        bool shown;
        lock (_gate)
        {
            // A thread the cell left running can still reach a breakpoint. From here on it
            // has nothing to add: the text below is the last word.
            _closed = true;
            shown = _shown;
        }

        var text = _writer.ReadWhileRunning();
        if (text.Length == 0) return null;

        var output = _toOutput(text);
        if (shown)
            await _context.UpdateOutputAsync(_blockId, output).ConfigureAwait(false);
        else
            await _context.WriteOutputAsync(output).ConfigureAwait(false);

        return output;
    }
}
