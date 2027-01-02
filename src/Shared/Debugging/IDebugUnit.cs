namespace Verso.Kernels.Debugging;

/// <summary>
/// One compiled cell that can be paused, as far as tracking it goes. Each kernel describes a cell
/// with a type of its own, which also holds what only that kernel needs at a stop.
/// </summary>
internal interface IDebugUnit
{
    Guid CellId { get; }

    /// <summary>The cell's text as it was compiled, or <c>null</c> once the unit is retired.</summary>
    string? Source { get; }

    /// <summary>Whether the unit has been retired.</summary>
    bool Superseded { get; }

    /// <summary>The statements the cell can stop at, in the order its break flags are kept.</summary>
    IDebugStatement[] Statements { get; }

    /// <summary>Replaces the break flags, one for each statement.</summary>
    void SetBreaks(bool[] breaks);

    /// <summary>Takes every breakpoint off the unit, which may be given others later.</summary>
    void ClearBreaks();

    /// <summary>Stops the unit taking breakpoints, for good.</summary>
    void Retire();

    /// <summary>Cuts the unit loose from the kernel that compiled it.</summary>
    void Detach();
}

/// <summary>
/// The lines of one statement a cell can stop at, which is all that placing a breakpoint needs.
/// </summary>
internal interface IDebugStatement
{
    /// <summary>The line the statement starts on, counting from 1.</summary>
    int Line { get; }

    /// <summary>The last line a breakpoint may sit on and still mean this statement.</summary>
    int EndLine { get; }
}
