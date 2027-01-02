using System.Collections;
using System.Globalization;
using System.Text;
using Verso.Abstractions;

namespace Verso.Kernels.Debugging;

/// <summary>
/// One C# kernel's debugging state: the cells it has compiled to be pausable, the run that is
/// being debugged now, and the step the user last asked for.
/// </summary>
internal sealed class CSharpDebugController
{
    private const int Running = 0;
    private const int SteppingInto = 1;
    private const int SteppingOver = 2;
    private const int SteppingOut = 3;

    // What a stop reports is read in a narrow panel, which shows the start of a value and the
    // whole of it when asked. A value longer than this is cut, and a collection is shown from its
    // first items, so a stop in a cell holding a great deal of data stays quick to describe.
    private const int MaxValueLength = 1000;
    private const int MaxItemsShown = 20;

    /// <summary>
    /// Stands in for the controller of a kernel that has been disposed. It never has a run, so
    /// code still calling into it is never stopped.
    /// </summary>
    internal static readonly CSharpDebugController Inert = new();

    // Set while a stop is being described. Describing a value can run code from the cell (a
    // ToString the cell wrote, say) and that code must not try to stop in turn.
    [ThreadStatic] private static bool t_describing;

    private readonly object _unitsLock = new();
    private readonly List<DebugUnit> _units = new();

    // Every unit this kernel ever created, adopted or not, so all of them can be cut loose.
    private readonly List<DebugUnit> _created = new();

    // Held for as long as a cell is stopped, so a second thread reaching a breakpoint waits here
    // rather than running on past it.
    private readonly object _pauseLock = new();

    private IDebugSession? _session;
    private Action? _beforeStop;
    private CancellationToken _runToken;

    private volatile int _mode;
    private int _stepDepth;

    /// <summary>
    /// Describes a cell that is about to be compiled with probes, and hands back the handle its
    /// code uses to find that description. The handle has to exist before the code that mentions
    /// it can be written, so this comes first and <see cref="Adopt"/> follows once the code is
    /// known to compile.
    /// </summary>
    public DebugUnit CreateUnit(Guid cellId, string source, ProbeInfo[] probes, string[] methods, out int handle)
    {
        var unit = new DebugUnit(this, cellId, source, probes, methods);
        lock (_unitsLock) _created.Add(unit);
        handle = CellProbes.Register(unit);
        return unit;
    }

    /// <summary>
    /// Takes on a cell that is about to run. An earlier compilation of different text stops taking
    /// breakpoints here, since the lines the user sees now belong to the newer text. An earlier
    /// compilation of the same text goes on taking them, as it does in <see cref="Completed"/>.
    /// </summary>
    public void Adopt(DebugUnit unit)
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

        RebindBreakpoints();
    }

    /// <summary>
    /// Called when a cell that ran without checks has finished, and what it declared has replaced
    /// what earlier runs of that cell declared. Earlier compilations of different text stop taking
    /// breakpoints, as they do in <see cref="Adopt"/>. An earlier compilation of the same text goes
    /// on taking them: a function in another cell may still call it, and its lines are the ones on
    /// screen.
    /// </summary>
    /// <param name="cellId">The cell that ran.</param>
    /// <param name="source">The cell's text, in the form its compilations with checks keep it.</param>
    public void Completed(Guid cellId, string source)
    {
        lock (_unitsLock)
        {
            foreach (var earlier in _units)
            {
                if (earlier.CellId == cellId && !earlier.Superseded && earlier.Source != source)
                    earlier.Retire();
            }
        }
    }

    /// <summary>
    /// Called when a run ended early, stopped by the user or thrown out of. Nothing it declared
    /// was kept, so its compilation is not the code in use and takes no more breakpoints.
    /// </summary>
    public void Abandoned(DebugUnit unit)
    {
        lock (_unitsLock) unit.Retire();
    }

    /// <summary>
    /// Starts a debugged run. Breakpoints are read now and again whenever they change.
    /// </summary>
    /// <param name="session">Where stops are reported and breakpoints are read from.</param>
    /// <param name="context">The run's context, whose token ends a stop.</param>
    /// <param name="beforeStop">
    /// Called on the cell's own thread each time it is about to stop, so the kernel can put what
    /// the cell has printed so far in front of the user.
    /// </param>
    public void BeginRun(IDebugSession session, IExecutionContext context, Action? beforeStop = null)
    {
        _runToken = context.CancellationToken;
        _mode = Running;
        _beforeStop = beforeStop;
        _session = session;
        session.BreakpointsChanged += RebindBreakpoints;
        RebindBreakpoints();
    }

    public void EndRun()
    {
        var session = _session;
        _session = null;
        _beforeStop = null;
        _mode = Running;
        if (session is not null)
            session.BreakpointsChanged -= RebindBreakpoints;
    }

    /// <summary>
    /// Called when a cell runs with debugging off, so functions compiled earlier with probes stop
    /// asking to pause.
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
    /// Called when the kernel is disposed. Code compiled earlier can outlive it on a thread of its
    /// own, and from here on it runs straight through.
    /// </summary>
    public void Release()
    {
        EndRun();
        lock (_unitsLock)
        {
            foreach (var unit in _created)
                unit.Detach();
            _created.Clear();
            _units.Clear();
        }
    }

    private void RebindBreakpoints()
    {
        var session = _session;
        if (session is null) return;

        lock (_unitsLock)
        {
            foreach (var unit in _units)
            {
                if (unit.Superseded) continue;
                unit.SetBreaks(DebugUnit.Bind(unit.Probes, session.GetBreakpoints(unit.CellId)));
            }
        }
    }

    /// <summary>
    /// Whether a step in progress ends at this frame's next statement.
    /// </summary>
    internal bool IsSteppingTo(CellFrame frame)
    {
        // Code its cell no longer shows has no line to highlight, so a step carries on through it.
        if (_mode != Running && frame.Unit.Superseded) return false;

        return _mode switch
        {
            Running => false,
            SteppingInto => true,
            SteppingOver => frame.Depth <= _stepDepth,
            _ => frame.Depth < _stepDepth,
        };
    }

    internal void Pause(CellFrame frame, int probe, object[] values)
    {
        if (_session is null || t_describing) return;

        lock (_pauseLock)
        {
            // Read again under the lock: the run may have ended, or another thread's stop may have
            // changed what the user asked for, while this one waited.
            var session = _session;
            if (session is null) return;

            var unit = frame.Unit;
            var breaks = unit.Breaks;
            var stepping = IsSteppingTo(frame);
            if (!stepping && !((uint)probe < (uint)breaks.Length && breaks[probe])) return;
            if ((uint)probe >= (uint)unit.Probes.Length) return;

            _mode = Running;

            DebugStop stop;
            t_describing = true;
            try
            {
                stop = new DebugStop(
                    stepping ? DebugStopReason.Step : DebugStopReason.Breakpoint,
                    DescribeFrames(frame, probe, values));
            }
            finally
            {
                t_describing = false;
            }

            // What the cell printed on its way here is part of what the user is stopping to look at.
            _beforeStop?.Invoke();

            // The cell's own thread waits here. It has nothing else to do until the user decides,
            // and blocking is what keeps the rest of the cell from running.
            var action = session.StopAsync(stop, _runToken).GetAwaiter().GetResult();

            _stepDepth = frame.Depth;
            _mode = action switch
            {
                DebugResumeAction.StepInto => SteppingInto,
                DebugResumeAction.StepOver => SteppingOver,
                DebugResumeAction.StepOut => SteppingOut,
                _ => Running,
            };
        }
    }

    private List<DebugFrame> DescribeFrames(CellFrame frame, int probe, object[] values)
    {
        var frames = new List<DebugFrame>
        {
            new(NameOf(frame), frame.Unit.CellId, frame.Unit.Probes[probe].Line,
                DescribeVariables(frame.Unit.Probes[probe], values)),
        };

        // Callers are known by where they were when they made the call. Their variables are not
        // captured: only the statement that stopped handed its values over.
        for (var caller = frame.Parent; caller is not null; caller = caller.Parent)
        {
            var probes = caller.Unit.Probes;
            var line = (uint)caller.Probe < (uint)probes.Length ? probes[caller.Probe].Line : 0;
            frames.Add(new DebugFrame(NameOf(caller), caller.Unit.CellId, line, Array.Empty<DebugVariable>()));
        }

        return frames;
    }

    private static string NameOf(CellFrame frame)
    {
        var methods = frame.Unit.Methods;
        return (uint)frame.Method < (uint)methods.Length ? methods[frame.Method] : "";
    }

    private static List<DebugVariable> DescribeVariables(ProbeInfo probe, object[] values)
    {
        // The type shown is the declared one, as written or inferred in the cell. It reads the way
        // the code does (int[] rather than Int32[]) and is known even when the value is null.
        var variables = new List<DebugVariable>(probe.Names.Length);
        for (var i = 0; i < probe.Names.Length && i < values.Length; i++)
            variables.Add(new DebugVariable(probe.Names[i], probe.TypeNames[i], DescribeValue(values[i])));
        return variables;
    }

    /// <summary>
    /// A rendering of a value that leaves the value as it found it. A sequence that has not been
    /// run yet is named rather than counted, because counting it would run it, and for a sequence
    /// that can only be read once that would take its contents away from the cell. A collection
    /// that already holds its items is shown from the first of them.
    /// </summary>
    internal static string DescribeValue(object? value)
    {
        if (value is null) return "null";

        try
        {
            var text = Render(value, withItems: true);
            return text.Length > MaxValueLength ? text[..(MaxValueLength - 3)] + "..." : text;
        }
        catch
        {
            return "{" + value.GetType().Name + "}";
        }
    }

    private static string Render(object value, bool withItems)
    {
        return value switch
        {
            string s => "\"" + s + "\"",
            bool b => b ? "true" : "false",
            char c => "'" + c + "'",
            IFormattable formattable => formattable.ToString(null, CultureInfo.CurrentCulture),
            ICollection collection => DescribeCollection(collection, withItems),
            IEnumerable => "{" + value.GetType().Name + "}",
            Delegate => "{" + value.GetType().Name + "}",
            _ => value.ToString() ?? "",
        };
    }

    /// <summary>
    /// A collection's size, followed by its first items when reading them runs none of the cell's
    /// code. An array or a collection from the framework hands its items over as they are. A
    /// collection type the cell or a package wrote may do anything when it is read, so only its
    /// size is shown.
    /// </summary>
    private static string DescribeCollection(ICollection collection, bool withItems)
    {
        var count = collection.Count;
        var size = "Count = " + count.ToString(CultureInfo.CurrentCulture);
        if (!withItems || count == 0 || !HandsItsItemsOver(collection.GetType())) return size;

        var text = new StringBuilder(size).Append(" { ");
        var shown = 0;
        try
        {
            foreach (var item in collection)
            {
                if (shown > 0) text.Append(", ");
                if (shown == MaxItemsShown || text.Length >= MaxValueLength)
                {
                    text.Append("...");
                    break;
                }

                text.Append(DescribeItem(item));
                shown++;
            }
        }
        catch (InvalidOperationException)
        {
            // Another thread of the cell changed the collection while it was being read.
            return size;
        }

        return text.Append(" }").ToString();
    }

    // An item is shown the way a value is, except that a collection inside a collection is only
    // sized. One level is what fits on the few lines a value is given.
    private static string DescribeItem(object? item)
    {
        if (item is null) return "null";

        try
        {
            return Render(item, withItems: false);
        }
        catch
        {
            return "{" + item.GetType().Name + "}";
        }
    }

    private static bool HandsItsItemsOver(Type type)
    {
        if (type.IsArray) return true;

        var assembly = type.Assembly.GetName().Name;
        return assembly is not null
            && (assembly == "System.Private.CoreLib" || assembly.StartsWith("System.", StringComparison.Ordinal));
    }
}
