using Verso.Kernels.Debugging;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// What is known about one statement an F# cell can stop at.
/// </summary>
/// <param name="Line">The line the statement starts on, counting from 1 in the cell's own text.</param>
/// <param name="EndLine">
/// The last line a breakpoint may sit on and still mean this statement: its final line for a
/// statement that is a single action, its first for one that holds other statements.
/// </param>
/// <param name="CompiledLine">
/// The line the check itself is compiled against. It differs from <paramref name="Line"/> only
/// when attributes or a doc comment sit above the statement and the check had to go above them.
/// </param>
/// <param name="Function">Index of the function the statement is in, or -1 outside any function.</param>
/// <param name="Names">The variables in scope at the statement, in the order their values are captured.</param>
/// <param name="TypeNames">The declared type of each variable, as F# writes it.</param>
/// <param name="NullTexts">
/// How each variable reads when its value is null at run time, which F# uses for <c>None</c> and
/// <c>()</c> as well as for a missing object.
/// </param>
internal sealed record FSharpProbeInfo(
    int Line, int EndLine, int CompiledLine, int Function, string[] Names, string[] TypeNames, string[] NullTexts)
    : IDebugStatement;

/// <summary>
/// One function, lambda, or computation-expression body of a cell that a stop can be in.
/// </summary>
/// <param name="Name">The name shown for it in the call stack.</param>
/// <param name="StartLine">The line its own code starts on.</param>
/// <param name="StartColumn">Where on that line, counting from 0.</param>
/// <param name="EndLine">The last line of its body.</param>
/// <param name="EndColumn">Where on that line its body ends.</param>
/// <param name="Builder">
/// The builder whose body this is, such as <c>seq</c>, or <c>null</c> for a function or a lambda.
/// </param>
internal sealed record FSharpFunctionInfo(
    string Name, int StartLine, int StartColumn, int EndLine, int EndColumn, string? Builder = null)
{
    public bool IsSequence => Builder == "seq";

    public bool Holds(int line, int column)
        => (line > StartLine || (line == StartLine && column >= StartColumn))
            && (line < EndLine || (line == EndLine && column < EndColumn));
}

/// <summary>
/// One F# cell compiled so that it can be paused: its statements, its functions, and which
/// statements carry a breakpoint right now.
/// </summary>
internal sealed class FSharpDebugUnit : IDebugUnit
{
    private bool[] _breaks;
    private FSharpDebugController _controller;

    public FSharpDebugUnit(
        FSharpDebugController controller, Guid cellId, string source,
        FSharpProbeInfo[] probes, FSharpFunctionInfo[] functions)
    {
        _controller = controller;
        CellId = cellId;
        Source = source;
        Probes = probes;
        Functions = functions;
        _breaks = new bool[probes.Length];
    }

    public FSharpDebugController Controller => Volatile.Read(ref _controller);

    public Guid CellId { get; }

    public FSharpProbeInfo[] Probes { get; private set; }

    IDebugStatement[] IDebugUnit.Statements => Probes;

    public FSharpFunctionInfo[] Functions { get; private set; }

    /// <summary>
    /// The cell's text as it was compiled, which is what tells a later run of the same cell whether
    /// the lines the user sees are still this unit's lines. Dropped once the unit is retired.
    /// </summary>
    public string? Source { get; private set; }

    /// <summary>
    /// Set once the unit takes no more breakpoints: the cell has been run again and this is no
    /// longer the code its text stands for. The older code can still be running, in a function a
    /// later cell kept hold of, but the breakpoints the user sees belong to the newer text.
    /// </summary>
    public bool Superseded { get; private set; }

    /// <summary>One flag per statement. Replaced whole, never written in place.</summary>
    public bool[] Breaks => Volatile.Read(ref _breaks);

    public void SetBreaks(bool[] breaks) => Volatile.Write(ref _breaks, breaks);

    public void ClearBreaks()
    {
        var breaks = Breaks;
        if (Array.IndexOf(breaks, true) >= 0)
            SetBreaks(new bool[breaks.Length]);
    }

    /// <summary>
    /// Whether the cell should stop before one of this unit's statements.
    /// </summary>
    public bool Hit(int probe, long frame)
    {
        var controller = Controller;
        if (!controller.IsRunning) return false;

        var breaks = Breaks;
        return ((uint)probe < (uint)breaks.Length && breaks[probe]) || controller.IsSteppingTo(this, probe, frame);
    }

    /// <summary>
    /// Stops the unit taking breakpoints, for good.
    /// </summary>
    public void Retire()
    {
        Superseded = true;
        Source = null;
        ClearBreaks();
    }

    /// <summary>
    /// Cuts the unit loose from the kernel that compiled it. The compiled code may still be running
    /// somewhere and still finds this unit by its handle, but from here on it is never asked to stop
    /// and holds on to nothing of the notebook it came from.
    /// </summary>
    public void Detach()
    {
        Volatile.Write(ref _controller, FSharpDebugController.Inert);
        Source = null;
        SetBreaks(Array.Empty<bool>());
        Probes = Array.Empty<FSharpProbeInfo>();
        Functions = Array.Empty<FSharpFunctionInfo>();
    }

    /// <summary>
    /// The function one of this unit's statements is in, or <c>null</c> outside any function.
    /// </summary>
    public FSharpFunctionInfo? FunctionOf(int probe)
    {
        var probes = Probes;
        var functions = Functions;
        if ((uint)probe >= (uint)probes.Length) return null;
        var function = probes[probe].Function;
        return (uint)function < (uint)functions.Length ? functions[function] : null;
    }

    /// <summary>
    /// The name of the innermost function of this unit whose code holds a place in the cell, or
    /// empty when the place is in the cell's own code. The line alone does not say: the line a
    /// lambda starts on is also the line the call it is handed to is made from.
    /// </summary>
    /// <param name="line">The line, counting from 1.</param>
    /// <param name="column">The column, counting from 0.</param>
    public string FunctionAt(int line, int column)
    {
        FSharpFunctionInfo? best = null;
        foreach (var function in Functions)
        {
            // Functions are listed in the order they are met, a function before those inside it,
            // so the last that holds the place is the innermost.
            if (function.Holds(line, column))
                best = function;
        }
        return best?.Name ?? "";
    }
}
