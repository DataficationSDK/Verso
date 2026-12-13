using System.Collections.Concurrent;
using Verso.Abstractions;

namespace Verso.Execution;

/// <summary>
/// Holds failures from work a notebook started but did not wait for, until there is a cell to
/// report them against.
/// <para>
/// One sink belongs to one notebook. Faults are attributed to the notebook that was running when
/// they surfaced, which is not always the one that caused them, so the reported text says where
/// they came from.
/// </para>
/// <para>
/// Nothing here is translated. Every line it writes exists only because something went wrong, and
/// what reaches the reader is mostly the exception's own text, which arrives in English however
/// the interface is set. Wrapping that in a translated sentence would make an issue report harder
/// to match against the code that produced it without making the fault any easier to understand.
/// </para>
/// </summary>
public sealed class BackgroundFaultSink
{
    /// <summary>
    /// How many faults one queue holds before it starts discarding the oldest. A notebook whose
    /// background work fails in a loop would otherwise grow this without limit, and the first few
    /// reports say everything the hundredth would.
    /// </summary>
    private const int MaxHeld = 100;

    private readonly ConcurrentQueue<string> _faults = new();
    private int _executing;
    private int _dropped;

    /// <summary>Whether this notebook is inside a cell right now.</summary>
    public bool IsExecuting => Volatile.Read(ref _executing) > 0;

    /// <summary>
    /// Marks this notebook as running a cell for the lifetime of the returned scope. Counted
    /// rather than flagged, because a cell can run while another is still finishing.
    /// </summary>
    public IDisposable BeginExecution()
    {
        Interlocked.Increment(ref _executing);
        return new ExecutionScope(this);
    }

    /// <summary>Records a fault to be reported with this notebook's next cell result.</summary>
    public void Record(string kind, Exception? exception)
    {
        var detail = exception?.ToString() ?? "No exception detail was available.";
        _faults.Enqueue($"{kind}: {detail}");

        // A queue nobody drains, because the notebook it belongs to has gone idle or closed, must
        // not be able to grow for the life of the process. What is dropped is counted, so the
        // report can say the list is partial instead of quietly presenting the tail as the whole.
        while (_faults.Count > MaxHeld && _faults.TryDequeue(out _))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    /// <summary>
    /// Takes everything recorded so far, leaving the queue empty. Returns an empty list when
    /// nothing has gone wrong, which is the usual case.
    /// </summary>
    public IReadOnlyList<CellOutput> Drain()
    {
        if (_faults.IsEmpty)
            return Array.Empty<CellOutput>();

        var drained = new List<CellOutput>();
        while (_faults.TryDequeue(out var fault))
        {
            drained.Add(new CellOutput(
                "text/plain",
                fault,
                IsError: true,
                ErrorName: "BackgroundFailure"));
        }

        // The oldest go first when the cap is reached, and the oldest is often the one that
        // explains the rest, so say how many are missing rather than let the tail speak for them.
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
        {
            drained.Insert(0, new CellOutput(
                "text/plain",
                $"{dropped} earlier background failure(s) were discarded; the {MaxHeld} most recent are shown.",
                IsError: true,
                ErrorName: "BackgroundFailure"));
        }

        return drained;
    }

    private sealed class ExecutionScope : IDisposable
    {
        private readonly BackgroundFaultSink _sink;
        private bool _ended;

        public ExecutionScope(BackgroundFaultSink sink) => _sink = sink;

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            Interlocked.Decrement(ref _sink._executing);
        }
    }
}

/// <summary>
/// Catches failures that happen on work a cell started but did not wait for, and routes them to
/// the notebook they most likely belong to.
/// <para>
/// Cell code can start a task or a thread and return before it finishes. When that work then
/// throws, the exception has nowhere to go: the cell has already been answered, so no result can
/// carry it. Left alone, .NET discards an unobserved task exception silently, which is how a
/// notebook can look entirely successful while its work failed.
/// </para>
/// <para>
/// The runtime reports such a failure with no indication of which notebook it came from, and by
/// then the work that raised it is gone. So a fault goes to the one notebook that is inside a cell
/// when it surfaces, which is the only case where the answer is knowable, and otherwise to every
/// open notebook. Reporting it in more places than it belongs is the right way to be wrong: a
/// failure nobody is told about is exactly what this exists to prevent.
/// </para>
/// <para>
/// One kind of fault is not reported at all: one that begins and ends inside the web front end's
/// own plumbing. A browser tab that closes or reloads while a call between the page and the server
/// is in flight can leave the framework with a task that fails and that nobody waits for. No
/// notebook started it and no cell can do anything about it, yet it would land on whichever cell
/// ran next and mark that cell as failed. See <see cref="IsFrontEndPlumbing"/>.
/// </para>
/// </summary>
public static class BackgroundFaultMonitor
{
    private static readonly ConcurrentDictionary<BackgroundFaultSink, byte> Sinks = new();

    /// <summary>Holds faults raised while no notebook is open at all.</summary>
    private static readonly BackgroundFaultSink Unattributed = new();

    private static readonly object InstallLock = new();

    private static bool _installed;

    /// <summary>
    /// Starts watching, once per process. Hosts call this during startup; calling it again does
    /// nothing, so every entry point can call it without coordinating.
    /// </summary>
    public static void Install()
    {
        lock (InstallLock)
        {
            if (_installed)
                return;

            _installed = true;

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                // Marking it observed keeps the default behavior (which under some
                // configurations tears the process down) from applying to notebook code.
                e.SetObserved();
                ReportUnobserved(e.Exception);
            };

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                // A raw thread that throws takes the process with it and this cannot prevent
                // that. Recording it still helps: the host writes the queue out as it goes down,
                // which is the difference between a mysterious exit and a stack trace.
                Record("Unhandled exception on a background thread", e.ExceptionObject as Exception);
            };
        }
    }

    /// <summary>
    /// What is done with the failure of a task nobody waited for: reported to the notebooks,
    /// unless it is the web front end's own.
    /// </summary>
    internal static void ReportUnobserved(Exception? exception)
    {
        if (IsFrontEndPlumbing(exception))
            return;

        Record("Unhandled exception in background work", exception);
    }

    // The parts of the web framework that carry a notebook page: the circuit a server-rendered page
    // runs in, the connection under it, and calls between the page and the server.
    private static readonly string[] FrontEndTransport =
    {
        "Microsoft.AspNetCore.Components.Server",
        "Microsoft.AspNetCore.SignalR",
        "Microsoft.AspNetCore.Http.Connections",
        "Microsoft.JSInterop",
    };

    // The client halves of the same libraries are not the front end. A cell can open a connection
    // of its own with them, and a failure on one it did not wait for is the cell's to hear about.
    private static readonly string[] ClientLibraries =
    {
        "Microsoft.AspNetCore.SignalR.Client",
        "Microsoft.AspNetCore.Http.Connections.Client",
    };

    // What may appear beneath such a fault without making it anybody else's: the rest of the web
    // framework and the runtime's own task machinery.
    private static readonly string[] FrameworkOnly =
    {
        "Microsoft.AspNetCore",
        "Microsoft.JSInterop",
        "Microsoft.Extensions",
        "System",
    };

    /// <summary>
    /// Whether a fault belongs to the web front end and to nothing a notebook did: every exception
    /// in it was thrown from the front end's transport, and nothing on its way there was code from
    /// a cell or from Verso.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately narrow. Only a fault thrown from the code that carries the page, with nothing
    /// but framework beneath it and nothing wrapped inside it, is set aside. A frame that cannot be
    /// placed counts as the cell's: a cell compiles to types with no namespace, and code made at
    /// run time has no type at all.
    /// </para>
    /// <para>
    /// The rule goes by namespace, so it has two known limits. A package whose own namespace begins
    /// with <c>System</c> or <c>Microsoft.Extensions</c> reads as framework when it sits beneath
    /// such a fault. And a call from the server to the page that somebody starts and does not wait
    /// for leaves no trace of who started it, so its failure is set aside as well. Nothing in a
    /// notebook can make such a call, and a caller that waits for it is on the stack and is told.
    /// </para>
    /// </remarks>
    internal static bool IsFrontEndPlumbing(Exception? exception)
    {
        if (exception is null)
            return false;

        IReadOnlyList<Exception> faults = exception is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : new[] { exception };
        if (faults.Count == 0)
            return false;

        foreach (var fault in faults)
        {
            if (!ThrownAndCarriedByTheFrontEnd(fault))
                return false;
        }

        return true;
    }

    private static bool ThrownAndCarriedByTheFrontEnd(Exception fault)
    {
        // One that wraps another began somewhere else, and that somewhere is not examined here.
        if (fault.InnerException is not null)
            return false;

        System.Diagnostics.StackFrame[] frames;
        try
        {
            frames = new System.Diagnostics.StackTrace(fault, fNeedFileInfo: false).GetFrames();
        }
        catch
        {
            return false;
        }

        if (frames.Length == 0)
            return false;

        for (var i = 0; i < frames.Length; i++)
        {
            // No namespace is what a cell's own types have, and no type is code made at run time.
            var home = frames[i].GetMethod()?.DeclaringType?.Namespace;
            if (home is null)
                return false;

            if (!IsWithin(home, i == 0 ? FrontEndTransport : FrameworkOnly))
                return false;

            if (IsWithin(home, ClientLibraries))
                return false;
        }

        return true;
    }

    private static bool IsWithin(string home, string[] roots)
    {
        foreach (var root in roots)
        {
            if (home.Length == root.Length
                ? string.Equals(home, root, StringComparison.Ordinal)
                : home.StartsWith(root + ".", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Starts reporting faults to a notebook's sink. Disposing the result stops it, which matters
    /// because a fault raised after a notebook closes must not be held for a queue nobody drains.
    /// </summary>
    public static IDisposable Register(BackgroundFaultSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        Sinks[sink] = 0;
        return new Registration(sink);
    }

    /// <summary>
    /// Records a fault against whichever notebook it most likely belongs to. See the remarks on
    /// this class for how that is decided.
    /// </summary>
    public static void Record(string kind, Exception? exception)
    {
        var sinks = Sinks.Keys;
        if (sinks.Count == 0)
        {
            Unattributed.Record(kind, exception);
            return;
        }

        BackgroundFaultSink? executing = null;
        foreach (var sink in sinks)
        {
            if (!sink.IsExecuting)
                continue;

            if (executing is not null)
            {
                // More than one notebook is running, so there is nothing to choose between them.
                executing = null;
                break;
            }

            executing = sink;
        }

        if (executing is not null)
        {
            executing.Record(kind, exception);
            return;
        }

        foreach (var sink in sinks)
            sink.Record(kind, exception);
    }

    /// <summary>
    /// Takes the faults raised while no notebook was open. A host with no notebook of its own
    /// calls this to report what it collected.
    /// </summary>
    public static IReadOnlyList<CellOutput> Drain() => Unattributed.Drain();

    /// <summary>
    /// Forgets every registered notebook and anything held for the host. For the tests, which run
    /// in one process and would otherwise inherit each other's notebooks.
    /// </summary>
    internal static void ResetForTesting()
    {
        Sinks.Clear();
        Unattributed.Drain();
    }

    private sealed class Registration : IDisposable
    {
        private readonly BackgroundFaultSink _sink;

        public Registration(BackgroundFaultSink sink) => _sink = sink;

        public void Dispose() => Sinks.TryRemove(_sink, out _);
    }
}
