using System.Diagnostics;
using System.Reflection;
using Verso.Abstractions;
using Verso.Kernels.Debugging;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// One F# kernel's debugging state: the cells it has compiled to be pausable, the run that is being
/// debugged now, and the step the user last asked for.
/// </summary>
/// <remarks>
/// <para>
/// A call is known by the number <see cref="FSharpCellProbes.Enter"/> gave it, and a callee always
/// has a larger number than its caller. Stepping over stops at the next statement whose call is no
/// newer than the one stopped in, which is a later statement of the same call or of a caller once
/// it returns. Stepping out stops at the next statement of an older call. Nothing records who
/// called whom, so a sequence advanced by two different callers cannot leave a wrong caller behind.
/// </para>
/// <para>
/// The body of a <c>seq</c> is the exception to the numbering. It takes its number when it is first
/// advanced and keeps it, and whoever advances it later can have been called since. The
/// <see cref="StepOrigin"/> kept with each step is what tells its callers from what they call.
/// </para>
/// <para>
/// The callers shown at a stop are read from the runtime's own stack. Each frame whose code F#
/// Interactive compiled during a debugged run is placed in the cell that run belonged to, at the
/// line the runtime reports, which is the cell's own line because the compiled code carries it.
/// </para>
/// </remarks>
internal sealed class FSharpDebugController
{
    private const int Running = 0;
    private const int SteppingInto = 1;
    private const int SteppingOver = 2;
    private const int SteppingOut = 3;

    // Deep recursion is shown from its innermost calls; the rest adds nothing a reader can use.
    private const int MaxFrames = 100;

    /// <summary>
    /// Stands in for the controller of a kernel that has been disposed. It never has a run, so code
    /// still calling into it is never stopped.
    /// </summary>
    internal static readonly FSharpDebugController Inert = new();

    // Set while a stop is being described. Describing a value can run code from the cell (a
    // ToString the cell wrote, say) and that code must not try to stop in turn.
    [ThreadStatic] private static bool t_describing;

    // The cells compiled so far, and the lock that guards them.
    private readonly DebuggedCells _cells = new();

    // The assemblies F# Interactive emitted while running a prepared cell, and the cell each one
    // holds. Every one of them has the same name, so they are told apart by identity.
    private readonly Dictionary<Assembly, FSharpDebugUnit> _assemblies = new();
    private FSharpDebugUnit? _recording;
    private int _recordingThread;
    private bool _listening;

    // Held for as long as a cell is stopped, so a second thread reaching a breakpoint waits here
    // rather than running on past it.
    private readonly object _pauseLock = new();

    private volatile IDebugSession? _session;
    private Action? _beforeStop;
    private CancellationToken _runToken;
    private int _armed;

    // The thread the cell's own code is running on, or 0 when none is. A cancelled run is ended at
    // the next check that thread makes. A check made by any other thread, such as one an earlier
    // cell started, is somebody else's code and must not have an exception thrown into it.
    private int _runThread;

    private volatile int _mode;
    private long _stepFrame;
    private volatile StepOrigin? _stepOrigin;
    private long _rootFrame;

    /// <summary>Whether a debugged run is in progress on this kernel.</summary>
    public bool IsRunning => _session is not null;

    /// <summary>
    /// Describes a cell that is about to be prepared, and hands back the handle its code uses to
    /// find that description. The handle has to exist before the code that mentions it can be
    /// written, so this comes first and <see cref="Adopt"/> follows once the code is known to compile.
    /// </summary>
    public FSharpDebugUnit CreateUnit(
        Guid cellId, string source, FSharpProbeInfo[] probes, FSharpFunctionInfo[] functions, out int handle)
    {
        var unit = new FSharpDebugUnit(this, cellId, source, probes, functions);
        _cells.Add(unit);
        handle = FSharpCellProbes.Register(unit);
        return unit;
    }

    /// <summary>
    /// Lets go of a unit whose code was never run, because it did not pass the checks made before
    /// running it.
    /// </summary>
    public void Discard(FSharpDebugUnit unit)
    {
        _cells.Remove(unit);
        unit.Detach();
    }

    /// <summary>
    /// Takes on a cell that is about to run, and gives it the breakpoints set in it. See
    /// <see cref="DebuggedCells.Adopt"/> for what becomes of earlier compilations of the cell.
    /// </summary>
    public void Adopt(FSharpDebugUnit unit)
    {
        _cells.Adopt(unit);
        RebindBreakpoints();
    }

    /// <inheritdoc cref="DebuggedCells.Completed"/>
    public void Completed(Guid cellId, FSharpDebugUnit? unit) => _cells.Completed(cellId, unit);

    /// <summary>
    /// Called when a run ended early, stopped by the user or thrown out of. F# Interactive keeps
    /// nothing such a run declared, so its compilation is not the code in use and takes no more
    /// breakpoints.
    /// </summary>
    public void Abandoned(FSharpDebugUnit unit) => _cells.Abandoned(unit);

    /// <summary>
    /// Starts a debugged run. Breakpoints are read now and again whenever they change.
    /// </summary>
    /// <param name="session">Where stops are reported and breakpoints are read from.</param>
    /// <param name="runToken">The run's token. Cancelling it ends a stop, and every check after.</param>
    /// <param name="beforeStop">
    /// Called on the cell's own thread each time it is about to stop, so the kernel can put what
    /// the cell has printed so far in front of the user.
    /// </param>
    public void BeginRun(IDebugSession session, CancellationToken runToken, Action? beforeStop = null)
    {
        _runToken = runToken;
        _rootFrame = FSharpCellProbes.NextFrame();
        _stepFrame = _rootFrame;
        _stepOrigin = null;
        _mode = Running;
        _beforeStop = beforeStop;
        _session = session;
        session.BreakpointsChanged += RebindBreakpoints;
        RebindBreakpoints();

        if (Interlocked.Exchange(ref _armed, 1) == 0)
            FSharpCellProbes.Arm();
    }

    /// <summary>
    /// Ends the debugged run. Safe to call more than once.
    /// </summary>
    public void EndRun()
    {
        var session = _session;
        _session = null;
        _beforeStop = null;
        _mode = Running;
        _stepOrigin = null;
        Volatile.Write(ref _runThread, 0);
        if (session is not null)
            session.BreakpointsChanged -= RebindBreakpoints;

        if (Interlocked.Exchange(ref _armed, 0) == 1)
            FSharpCellProbes.Disarm();
    }

    /// <summary>
    /// Notes that the calling thread is the one about to run the cell's code. Paired with
    /// <see cref="LeaveRunThread"/>, which has to be called on the same thread once the code has run.
    /// </summary>
    public void EnterRunThread() => Volatile.Write(ref _runThread, Environment.CurrentManagedThreadId);

    /// <summary>
    /// Notes that the calling thread has finished running the cell's code. The thread goes back to
    /// the pool, where the next code it runs may have nothing to do with the cell.
    /// </summary>
    public void LeaveRunThread()
        => Interlocked.CompareExchange(ref _runThread, 0, Environment.CurrentManagedThreadId);

    private bool IsOnRunThread => Volatile.Read(ref _runThread) == Environment.CurrentManagedThreadId;

    /// <summary>
    /// Notes, for as long as the returned scope lasts, which cell the code F# Interactive emits on
    /// the calling thread belongs to. That is how a caller further up the stack at a stop is placed
    /// in its cell.
    /// </summary>
    public IDisposable RecordAssemblies(FSharpDebugUnit unit)
    {
        lock (_assemblies)
        {
            if (!_listening)
            {
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                _listening = true;
            }

            _recording = unit;
            _recordingThread = Environment.CurrentManagedThreadId;
        }

        return new RecordingScope(this);
    }

    private void StopRecording()
    {
        lock (_assemblies) _recording = null;
    }

    private void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        lock (_assemblies)
        {
            // Only the thread running the prepared cell is F# Interactive emitting that cell. Any
            // other load at the same moment belongs to somebody else.
            if (_recording is null || Environment.CurrentManagedThreadId != _recordingThread) return;

            // F# Interactive loads each compiled interaction from memory, under one fixed name.
            var loaded = args.LoadedAssembly;
            if (!string.IsNullOrEmpty(loaded.Location)) return;
            if (loaded.GetName().Name?.StartsWith("FSI-ASSEMBLY", StringComparison.Ordinal) != true) return;
            _assemblies[loaded] = _recording;
        }
    }

    /// <summary>
    /// Called when the kernel is disposed. Code compiled earlier can outlive it on a thread of its
    /// own, and from here on it runs straight through.
    /// </summary>
    public void Release()
    {
        EndRun();
        lock (_assemblies)
        {
            if (_listening)
            {
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
                _listening = false;
            }
            _recording = null;
            _assemblies.Clear();
        }

        _cells.Release();
    }

    private void RebindBreakpoints() => _cells.RebindBreakpoints(_session);

    /// <summary>
    /// Whether a step in progress ends at one of a unit's statements, in the given call. Once the
    /// run has been cancelled every statement on the thread running the cell answers yes, so a cell
    /// that caught the cancellation at one stop is ended at its next line. On any other thread none
    /// does: the run is over, and nothing more stops.
    /// </summary>
    internal bool IsSteppingTo(FSharpDebugUnit unit, int probe, long frame)
    {
        var mode = _mode;
        if (_runToken.IsCancellationRequested) return IsOnRunThread;
        if (mode == Running) return false;
        if (mode == SteppingInto) return true;

        if (frame == 0) frame = Volatile.Read(ref _rootFrame);
        var stepFrame = Volatile.Read(ref _stepFrame);
        if (frame != stepFrame && _stepOrigin is { } origin)
        {
            var function = unit.FunctionOf(probe);

            // An older sequence that was not running at the stop is not a caller to go back to. It
            // is being advanced by what the step is running.
            if (frame < stepFrame && function is { IsSequence: true } && !origin.InSequence)
                return origin.Running.Contains(function);

            // Stepping from a sequence, a call newer than it that was already there is the one
            // that advanced it, or one of that call's callers.
            if (frame > stepFrame && origin.InSequence && function?.Builder is null)
                return frame <= origin.LastFrame && origin.Thread == Environment.CurrentManagedThreadId;
        }
        return mode == SteppingOver ? frame <= stepFrame : frame < stepFrame;
    }

    internal void Pause(FSharpDebugUnit unit, int probe, long frame, object[] values)
    {
        if (t_describing || _session is null) return;
        if (EndsHere()) return;

        lock (_pauseLock)
        {
            // Read again under the lock: the run may have ended, or another thread's stop may have
            // changed what the user asked for, while this one waited.
            var session = _session;
            if (session is null) return;
            if (EndsHere()) return;

            var probes = unit.Probes;
            if ((uint)probe >= (uint)probes.Length) return;

            var breaks = unit.Breaks;
            var atBreakpoint = (uint)probe < (uint)breaks.Length && breaks[probe];
            var stepping = IsSteppingTo(unit, probe, frame);
            if (!atBreakpoint && !stepping) return;

            // Read only now that the cell is about to stop: it costs microseconds, and a stop waits
            // for a person.
            var stack = CaptureStack();
            if (IsShowingValues(stack)) return;

            if (frame == 0) frame = Volatile.Read(ref _rootFrame);
            _mode = Running;

            DebugStop stop;
            t_describing = true;
            try
            {
                stop = new DebugStop(
                    atBreakpoint ? DebugStopReason.Breakpoint : DebugStopReason.Step,
                    DescribeFrames(unit, probes[probe], values, stack));
            }
            finally
            {
                t_describing = false;
            }

            // What the cell printed on its way here is part of what the user is stopping to look at.
            // Showing it is a courtesy, and a host that fails at it must not have that failure
            // thrown into the cell's code, which could catch it and carry on as if it were its own.
            try
            {
                _beforeStop?.Invoke();
            }
            catch (Exception)
            {
            }

            // The cell's own thread waits here. It has nothing else to do until the user decides,
            // and blocking is what keeps the rest of the cell from running. A cancelled run throws
            // out of this wait and on up through the cell's code.
            var action = session.StopAsync(stop, _runToken).GetAwaiter().GetResult();

            _stepOrigin = action is DebugResumeAction.StepOver or DebugResumeAction.StepOut
                ? DescribeOrigin(unit, probe, stack)
                : null;
            Volatile.Write(ref _stepFrame, frame);
            _mode = action switch
            {
                DebugResumeAction.StepInto => SteppingInto,
                DebugResumeAction.StepOver => SteppingOver,
                DebugResumeAction.StepOut => SteppingOut,
                _ => Running,
            };
        }
    }

    /// <summary>
    /// Ends a cancelled run at this check when the calling thread is the one running the cell, by
    /// throwing out through the cell's code. On any other thread a cancelled run only means there
    /// is nothing to stop for, and the answer is <c>true</c>: throwing there would put an exception
    /// nobody is waiting for into a thread the cell does not own, and take the process down with it.
    /// </summary>
    private bool EndsHere()
    {
        if (!_runToken.IsCancellationRequested) return false;
        if (IsOnRunThread) throw new OperationCanceledException(_runToken);
        return true;
    }

    private static StackFrame[] CaptureStack()
    {
        try
        {
            return new StackTrace(2, fNeedFileInfo: true).GetFrames();
        }
        catch
        {
            return Array.Empty<StackFrame>();
        }
    }

    /// <summary>
    /// Whether the code that reached a check was called by F# Interactive itself rather than by a
    /// cell. Once a cell's code has run, F# Interactive shows each value the cell bound, and for a
    /// type the cell defined that calls the cell's own <c>ToString</c>. That is not a line of the
    /// cell running, and stopping there would stop after the cell's last line.
    /// </summary>
    /// <remarks>
    /// A cell's code outside any function is compiled into a method named <c>main@</c>, so a stack
    /// that reaches F# Interactive without passing through one is F# Interactive's own work. Code
    /// on a thread the cell started has neither on its stack, and is the cell's.
    /// </remarks>
    private static bool IsShowingValues(StackFrame[] stack)
    {
        foreach (var frame in stack)
        {
            var method = frame.GetMethod();
            if (method is null) continue;

            var assembly = method.Module.Assembly.GetName().Name;
            if (assembly is null) continue;
            if (method.Name == "main@" && assembly.StartsWith("FSI-ASSEMBLY", StringComparison.Ordinal))
                return false;
            if (assembly == "FSharp.Compiler.Service")
                return true;
        }
        return false;
    }

    private List<DebugFrame> DescribeFrames(
        FSharpDebugUnit unit, FSharpProbeInfo probe, object[] values, StackFrame[] stack)
    {
        var name = (uint)probe.Function < (uint)unit.Functions.Length ? unit.Functions[probe.Function].Name : "";
        var frames = new List<DebugFrame>
        {
            new(name, unit.CellId, probe.Line, DescribeVariables(probe, values)),
        };

        AddCallers(frames, unit, probe, stack);
        return frames;
    }

    /// <summary>
    /// Adds the calls that led to the stop, read from the runtime's stack. Only code from cells
    /// this kernel prepared is shown, each frame at the line the runtime reports for it. A call the
    /// runtime made as a tail call, or folded into its caller, is not on the stack to be shown.
    /// </summary>
    private void AddCallers(List<DebugFrame> frames, FSharpDebugUnit unit, FSharpProbeInfo probe, StackFrame[] stack)
    {
        // The methods whose frames make up the entry added last.
        var entry = new HashSet<MethodBase>();
        var skippedOwn = false;
        foreach (var stackFrame in stack)
        {
            if (frames.Count >= MaxFrames) break;

            var method = stackFrame.GetMethod();
            if (method is null) continue;

            FSharpDebugUnit? owner;
            lock (_assemblies)
            {
                if (!_assemblies.TryGetValue(method.Module.Assembly, out owner)) continue;
            }

            var line = stackFrame.GetFileLineNumber();
            if (line <= 0) continue;

            // The innermost frame of the cell's code is the one that stopped, already described.
            if (!skippedOwn)
            {
                skippedOwn = true;
                if (ReferenceEquals(owner, unit) && line == probe.CompiledLine)
                {
                    entry.Add(method);
                    continue;
                }
            }

            // The runtime counts columns from 1.
            var name = owner.FunctionAt(line, stackFrame.GetFileColumnNumber() - 1);
            var caller = new DebugFrame(name, owner.CellId, line, Array.Empty<DebugVariable>());

            // A call and a lambda written on the line it is waiting on are two runtime frames and
            // one entry. Each is a method of its own, so a method already in the entry is the same
            // function called again, as in a recursion, and that is an entry of its own.
            var last = frames[^1];
            if (last.CellId == caller.CellId && last.Line == caller.Line && last.Name == caller.Name
                && entry.Add(method))
                continue;

            entry.Clear();
            entry.Add(method);
            frames.Add(caller);
        }
    }

    /// <summary>
    /// Notes what a step that is about to start needs to know of the stop it starts from.
    /// </summary>
    private StepOrigin DescribeOrigin(FSharpDebugUnit unit, int probe, StackFrame[] stack)
    {
        var running = new HashSet<FSharpFunctionInfo>(ReferenceEqualityComparer.Instance);
        foreach (var stackFrame in stack)
        {
            var assembly = stackFrame.GetMethod()?.Module.Assembly;
            if (assembly is null) continue;

            FSharpDebugUnit? owner;
            lock (_assemblies)
            {
                if (!_assemblies.TryGetValue(assembly, out owner)) continue;
            }

            foreach (var function in owner.Functions)
            {
                if (function.IsSequence
                    && function.Holds(stackFrame.GetFileLineNumber(), stackFrame.GetFileColumnNumber() - 1))
                    running.Add(function);
            }
        }

        return new StepOrigin(
            unit.FunctionOf(probe) is { IsSequence: true }, running, FSharpCellProbes.LastFrame,
            Environment.CurrentManagedThreadId);
    }

    private static List<DebugVariable> DescribeVariables(FSharpProbeInfo probe, object[] values)
    {
        var variables = new List<DebugVariable>(probe.Names.Length);
        for (var i = 0; i < probe.Names.Length && i < values.Length; i++)
        {
            variables.Add(new DebugVariable(
                probe.Names[i], probe.TypeNames[i], FSharpValueDescriber.Describe(values[i], probe.NullTexts[i])));
        }
        return variables;
    }

    /// <summary>
    /// What a step over or out needs to know of the stop it started from, beyond the number of the
    /// call, to place the body of a <c>seq</c>.
    /// </summary>
    /// <param name="InSequence">Whether the stop was in the body of a <c>seq</c>.</param>
    /// <param name="Running">The <c>seq</c> bodies that were on the stack.</param>
    /// <param name="LastFrame">The number of the newest call there was.</param>
    /// <param name="Thread">The thread that stopped.</param>
    private sealed record StepOrigin(
        bool InSequence, HashSet<FSharpFunctionInfo> Running, long LastFrame, int Thread);

    private sealed class RecordingScope : IDisposable
    {
        private FSharpDebugController? _owner;

        public RecordingScope(FSharpDebugController owner) => _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.StopRecording();
        }
    }
}
