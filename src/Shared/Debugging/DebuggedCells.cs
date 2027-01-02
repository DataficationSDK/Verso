using Verso.Abstractions;

namespace Verso.Kernels.Debugging;

/// <summary>
/// The cells one kernel has compiled to be pausable: which compilation of each cell takes
/// breakpoints, and which statements those breakpoints land on.
/// </summary>
/// <remarks>
/// Breakpoints change on the user's thread while a cell runs on its own, so everything here is
/// done under one lock, which never leaves this class. The run in progress belongs to the
/// controller, which hands its session over each time breakpoints are to be read.
/// </remarks>
internal sealed class DebuggedCells
{
    private readonly object _unitsLock = new();
    private readonly List<IDebugUnit> _units = new();

    // Every unit the kernel ever created, adopted or not, so all of them can be cut loose.
    private readonly List<IDebugUnit> _created = new();

    /// <summary>
    /// Notes a unit that has been created. It takes no breakpoints until it is adopted.
    /// </summary>
    public void Add(IDebugUnit unit)
    {
        lock (_unitsLock) _created.Add(unit);
    }

    /// <summary>
    /// Forgets a unit that was created and never adopted.
    /// </summary>
    public void Remove(IDebugUnit unit)
    {
        lock (_unitsLock) _created.Remove(unit);
    }

    /// <summary>
    /// Takes on a cell that is about to run. An earlier compilation of different text stops taking
    /// breakpoints here, since the lines the user sees now belong to the newer text. An earlier
    /// compilation of the same text goes on taking them until this run has finished: should the
    /// run be stopped or fail, that earlier one is still the code in use, and its lines are still
    /// the ones on screen.
    /// </summary>
    public void Adopt(IDebugUnit unit)
    {
        lock (_unitsLock)
        {
            foreach (var earlier in _units)
            {
                if (earlier.CellId == unit.CellId && !earlier.Superseded && earlier.Source != unit.Source)
                    earlier.Retire();
            }
            _units.Add(unit);
        }
    }

    /// <summary>
    /// Called when a run of a cell has finished and what it declared has replaced what earlier
    /// runs of that cell declared. Those earlier compilations stop taking breakpoints.
    /// </summary>
    /// <param name="cellId">The cell that ran.</param>
    /// <param name="unit">The compilation that ran, or <c>null</c> when the cell ran without checks.</param>
    public void Completed(Guid cellId, IDebugUnit? unit)
    {
        lock (_unitsLock)
        {
            foreach (var earlier in _units)
            {
                if (earlier.CellId == cellId && !earlier.Superseded && !ReferenceEquals(earlier, unit))
                    earlier.Retire();
            }
        }
    }

    /// <summary>
    /// Called when a run ended early, stopped by the user or thrown out of. Nothing it declared
    /// was kept, so its compilation is not the code in use and takes no more breakpoints.
    /// </summary>
    public void Abandoned(IDebugUnit unit)
    {
        lock (_unitsLock) unit.Retire();
    }

    /// <summary>
    /// Reads the breakpoints of every cell still taking them and marks the statements they land
    /// on. Does nothing when no debugged run is in progress.
    /// </summary>
    public void RebindBreakpoints(IDebugSession? session)
    {
        if (session is null) return;

        lock (_unitsLock)
        {
            foreach (var unit in _units)
            {
                if (unit.Superseded) continue;
                unit.SetBreaks(Bind(unit.Statements, session.GetBreakpoints(unit.CellId)));
            }
        }
    }

    /// <summary>
    /// Takes the breakpoints off every adopted unit, until they are next read.
    /// </summary>
    public void ClearBreakpoints()
    {
        lock (_unitsLock)
        {
            foreach (var unit in _units)
                unit.ClearBreaks();
        }
    }

    /// <summary>
    /// Cuts every unit loose and forgets them all.
    /// </summary>
    public void Release()
    {
        lock (_unitsLock)
        {
            foreach (var unit in _created)
                unit.Detach();
            _created.Clear();
            _units.Clear();
        }
    }

    /// <summary>
    /// Marks the statements a set of breakpoint lines lands on. A line with a statement starting
    /// on it takes that statement. Otherwise a line inside a statement that spans several takes
    /// the innermost such statement, and any other line takes the next statement below it.
    /// </summary>
    private static bool[] Bind(IDebugStatement[] probes, IReadOnlyCollection<int> lines)
    {
        var breaks = new bool[probes.Length];
        foreach (var line in lines)
        {
            var bound = -1;
            var containing = -1;
            var next = -1;

            for (var i = 0; i < probes.Length; i++)
            {
                var probe = probes[i];
                if (probe.Line == line)
                {
                    bound = i;
                    break;
                }

                if (probe.Line < line && line <= probe.EndLine
                    && (containing < 0 || probe.Line >= probes[containing].Line))
                    containing = i;

                if (probe.Line > line && (next < 0 || probe.Line < probes[next].Line))
                    next = i;
            }

            if (bound < 0) bound = containing >= 0 ? containing : next;
            if (bound >= 0) breaks[bound] = true;
        }
        return breaks;
    }
}
