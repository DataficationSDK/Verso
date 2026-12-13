using System.Text.RegularExpressions;
using FSharp.Compiler.CodeAnalysis;
using Verso.Abstractions;
using Verso.FSharp.Kernel.Debugging;
using Verso.FSharp.Resources;

namespace Verso.FSharp.Kernel;

/// <summary>
/// The debugging half of the F# kernel: how a cell is prepared so that it can stop, and how a
/// debugged run differs from an ordinary one.
/// </summary>
public sealed partial class FSharpKernel
{
    // Directives that bring in code or references from outside the cell. F# Interactive compiles a
    // loaded script from disk, under a module name taken from its file, so it cannot be prepared
    // in place, and checking a cell that references a package can resolve the package.
    private static readonly Regex LoadingDirective = new(
        @"^[ \t]*#(r|reference|load|Load|I|include|i)\b[^\n]*", RegexOptions.Multiline);

    /// <summary>
    /// Changes the prepared text before it is checked. Lets a test make the checks fail, which no
    /// real cell is known to do.
    /// </summary>
    internal Func<string, string>? PreparedTextOverride { get; set; }

    /// <summary>
    /// Why the most recent cell that could not be prepared was refused, for tests and diagnosis.
    /// </summary>
    internal string? LastPreparationProblem { get; private set; }

    /// <summary>
    /// The text the most recent prepared cell ran as, for tests and diagnosis.
    /// </summary>
    internal string? LastPreparedText { get; private set; }

    /// <summary>
    /// Runs a cell with a check ahead of each statement, on a thread of its own. When the cell
    /// cannot be given checks it runs as it would with debugging off, and breakpoints in functions
    /// earlier debugged cells defined still apply. The debugged run is left open for the caller to
    /// end once whatever the cell returned has finished running.
    /// </summary>
    private async Task<FsiSessionManager.EvalResult> RunPausableAsync(
        string code, string processedCode, IExecutionContext context, IDebugSession session,
        DebugConsole console, FSharpDebugController debug)
    {
        var ct = context.CancellationToken;
        var fsi = _sessionManager!;
        var cellId = context.CellId;

        // Checking a cell can take a little while, and F# Interactive must not be driven from a
        // thread that has a synchronization context, so the preparation runs off the caller's thread.
        var change = PreparedTextOverride;
        var prepared = await Task.Run(
            () => Prepare(fsi, debug, code, processedCode, cellId, change), ct).ConfigureAwait(false);
        if (prepared.Problem is not null) LastPreparationProblem = prepared.Problem;
        if (prepared.Text is not null) LastPreparedText = prepared.Text;

        if (prepared.Note is not null)
            await context.WriteOutputAsync(new CellOutput("text/plain", prepared.Note)).ConfigureAwait(false);

        debug.BeginRun(session, ct, console.ShowSoFar);

        if (prepared.Unit is null)
            return await RunUnpreparedAsync(fsi, debug, processedCode, context, console).ConfigureAwait(false);

        var unit = prepared.Unit;
        debug.Adopt(unit);

        FsiSessionManager.EvalResult result;
        try
        {
            // A stopped cell holds its thread until the user lets it carry on. The cell is given a
            // thread of its own for that, because the caller's may be the one the user's answer has
            // to arrive on.
            result = await Task.Run(
                () =>
                {
                    debug.EnterRunThread();
                    try
                    {
                        using (debug.RecordAssemblies(unit))
                            return fsi.EvalInteraction(prepared.Text!, ct, context, console.Out, console.Error);
                    }
                    finally
                    {
                        debug.LeaveRunThread();
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch when (ct.IsCancellationRequested)
        {
            debug.Abandoned(unit);
            throw new OperationCanceledException(ct);
        }
        catch
        {
            debug.Abandoned(unit);
            throw;
        }

        if (ct.IsCancellationRequested)
        {
            // Stopped by the user: the stop threw out through the cell's code, and F# Interactive
            // kept nothing the cell declared.
            debug.Abandoned(unit);
            throw new OperationCanceledException(ct);
        }

        if (result.HasCompilationErrors && !string.IsNullOrEmpty(result.CompilationErrorText))
        {
            // The prepared text passed every check made before running it, yet F# Interactive
            // would not compile it. A few errors are only raised as F# Interactive evaluates, such
            // as a last line whose value it cannot give a type to. F# Interactive compiles a group
            // of declarations whole before running any of it, and a cell is prepared only when it
            // is a single group (a directive other than #nowarn would split it, and such a cell is
            // refused), so nothing of the cell has run. It runs as written instead, and the user
            // never sees an error raised in text they did not write.
            debug.Abandoned(unit);
            LastPreparationProblem = "F# Interactive did not compile the prepared text: " + result.CompilationErrorText;
            var asWritten = await RunUnpreparedAsync(fsi, debug, processedCode, context, console).ConfigureAwait(false);

            // When the cell as written fails to compile too, its own error says why it did not run,
            // and the debugger has nothing to add.
            if (!asWritten.HasCompilationErrors)
            {
                await context.WriteOutputAsync(new CellOutput("text/plain", Strings.Debug_FSharp_CellNotPausable))
                    .ConfigureAwait(false);
            }
            return asWritten;
        }

        if (result.HasCompilationErrors || result.ResultValue is Exception)
        {
            // Thrown out of: F# Interactive keeps nothing an interaction declared when it fails,
            // so the functions in use are still the ones the run before it left.
            debug.Abandoned(unit);
            return result;
        }

        debug.Completed(cellId, unit);
        return result;
    }

    /// <summary>
    /// Runs a cell as written while a debugged run is open, so that a function an earlier debugged
    /// cell defined can still stop it. It is given a thread of its own for the same reason a
    /// prepared cell is.
    /// </summary>
    private static async Task<FsiSessionManager.EvalResult> RunUnpreparedAsync(
        FsiSessionManager fsi, FSharpDebugController debug, string processedCode,
        IExecutionContext context, DebugConsole console)
    {
        var ct = context.CancellationToken;
        FsiSessionManager.EvalResult result;
        try
        {
            result = await Task.Run(
                () =>
                {
                    debug.EnterRunThread();
                    try
                    {
                        return fsi.EvalInteraction(processedCode, ct, context, console.Out, console.Error);
                    }
                    finally
                    {
                        debug.LeaveRunThread();
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        ct.ThrowIfCancellationRequested();
        if (!result.HasCompilationErrors && result.ResultValue is not Exception)
            debug.Completed(context.CellId, unit: null);
        return result;
    }

    /// <summary>
    /// Prepares a cell to be run with checks. Returns no unit when the cell does not compile as
    /// written (the ordinary run reports why), has nothing to stop at, or cannot be prepared. Only
    /// the last says so in the cell's output, because only the last is the debugger's shortfall.
    /// </summary>
    /// <param name="fsi">The session the cell will run in, which it is checked against.</param>
    /// <param name="debug">The kernel's debugging state, which the prepared cell is registered with.</param>
    /// <param name="code">The cell's text.</param>
    /// <param name="processedCode">The text an ordinary run would give F# Interactive.</param>
    /// <param name="cellId">The cell.</param>
    /// <param name="change">Changes the prepared text before it is checked; for tests only.</param>
    /// <param name="rules">Which of the rewriter's rules apply; all of them, except in tests.</param>
    internal static Preparation Prepare(
        FsiSessionManager fsi, FSharpDebugController debug, string code, string processedCode, Guid cellId,
        Func<string, string>? change = null, FSharpCellRewriter.RewriteRules? rules = null)
    {
        string? lastProblem = null;
        var accepted = false;
        try
        {
            if (!fsi.EnsureDebugProbes())
                return Preparation.Say(Strings.Debug_FSharp_HostUnsupported);

            if (processedCode != code || LoadingDirective.IsMatch(code))
                return PrepareLoadingCell(fsi, code);

            var (parse, check) = fsi.ParseAndCheckInteraction(code);
            if (parse.Diagnostics.Concat(check.Diagnostics).Any(d => d.Severity.IsError))
                return Preparation.Nothing;

            accepted = true;
            // The kernel's own helpers, such as the variable store, are not values from earlier cells.
            var sessionValues = fsi.GetBoundValueNames().Where(name => !VariableBridge.IsInjectedName(name)).ToList();

            // Reading a variable to show it can be what breaks the build, in a corner the analysis
            // did not foresee. Stopping without variables is still worth having.
            foreach (var captureVariables in new[] { true, false })
            {
                var plan = FSharpCellRewriter.Analyze(code, parse, check, sessionValues, captureVariables, rules);
                if (plan.Refusal is not null)
                {
                    lastProblem = plan.Refusal;
                    break;
                }

                // Opens, types, a function written on one line: declarations and nothing else.
                // There is no line to stop on, and nothing has gone wrong.
                if (plan.Probes.Length == 0)
                    return Preparation.Nothing;

                var unit = debug.CreateUnit(cellId, code, plan.Probes, plan.Functions, out var handle);
                var text = plan.Emit(handle);
                if (change is not null)
                    text = change(text);

                var (preparedParse, preparedCheck) = fsi.ParseAndCheckInteraction(text);
                var problem = FSharpCellRewriter.Verify(plan, parse, check, preparedParse, preparedCheck);

                // A name the rewriter meant as one variable can mean something else where the check
                // reads it: a property an `open` brought into scope, which reading would run, or a
                // value of the same name from an opened module. Those few are left out, and what is
                // left is checked again.
                if (problem is null && captureVariables)
                {
                    var misread = FSharpCellRewriter.FindMisreadCaptures(plan, preparedCheck);
                    if (misread.Count > 0)
                    {
                        debug.Discard(unit);
                        plan = plan.WithoutCaptures(misread);
                        unit = debug.CreateUnit(cellId, code, plan.Probes, plan.Functions, out handle);
                        text = plan.Emit(handle);
                        if (change is not null)
                            text = change(text);

                        (preparedParse, preparedCheck) = fsi.ParseAndCheckInteraction(text);
                        problem = FSharpCellRewriter.Verify(plan, parse, check, preparedParse, preparedCheck);
                        if (problem is null && FSharpCellRewriter.FindMisreadCaptures(plan, preparedCheck).Count > 0)
                            problem = "a variable shown at a stop would read something other than what it names";
                    }
                }

                if (problem is null)
                {
                    return new Preparation(
                        text, unit, captureVariables ? null : Strings.Debug_FSharp_NoVariables, lastProblem);
                }

                debug.Discard(unit);
                lastProblem = problem;

                // Without variables the text would be the same, and would fail the same way.
                if (!plan.Probes.Any(p => p.Names.Length > 0))
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lastProblem = ex.GetType().Name + ": " + ex.Message;
        }

        // An ordinary run accepts the cell and it has statements to stop at, so being unable to
        // prepare it is the debugger's own shortfall and worth saying.
        return accepted
            ? Preparation.Say(Strings.Debug_FSharp_CellNotPausable) with { Problem = lastProblem }
            : Preparation.Nothing;
    }

    /// <summary>
    /// A cell that loads a script or a reference runs as written. It says so when it has code that
    /// could otherwise have been stopped in, and stays quiet when it only loads things.
    /// </summary>
    private static Preparation PrepareLoadingCell(FsiSessionManager fsi, string code)
    {
        // With the directives blanked, checking the rest resolves nothing and keeps every line
        // where it was. Only the shape of the code is read.
        var blanked = LoadingDirective.Replace(code, match => new string(' ', match.Length));
        var (parse, check) = fsi.ParseAndCheckInteraction(blanked);
        var plan = FSharpCellRewriter.Analyze(blanked, parse, check, Array.Empty<string>(), captureVariables: false);
        return plan.Refusal is not null || plan.Probes.Length > 0
            ? Preparation.Say(Strings.Debug_FSharp_CellLoadsCode)
            : Preparation.Nothing;
    }

    /// <summary>
    /// What preparing a cell came to: the text to run and its unit when it could be prepared, and
    /// the line to put in the cell's output, if any.
    /// </summary>
    /// <param name="Text">The prepared text, or <c>null</c> when the cell runs as written.</param>
    /// <param name="Unit">The prepared cell's description, or <c>null</c> when it runs as written.</param>
    /// <param name="Note">A line for the cell's output saying what the debugger could not do.</param>
    /// <param name="Problem">Why the debugger could not do it, for tests and diagnosis.</param>
    internal sealed record Preparation(string? Text, FSharpDebugUnit? Unit, string? Note, string? Problem = null)
    {
        public static readonly Preparation Nothing = new(null, null, null);

        public static Preparation Say(string note) => new(null, null, note);
    }

    /// <summary>
    /// The console streams of a debugged run. An ordinary run puts what the cell printed into the
    /// cell once, when it ends. A cell stopped at a breakpoint has not ended, and what it printed on
    /// the way there is part of what the user stopped to look at, so a debugged run also shows the
    /// text each time the cell stops. Each stream is one block that grows, and the cell ends up
    /// holding the same text an ordinary run would have left.
    /// </summary>
    private sealed class DebugConsole
    {
        private readonly ConsoleBlock _out;
        private readonly ConsoleBlock _error;

        public DebugConsole(IExecutionContext context)
        {
            _out = new ConsoleBlock(context, Out, "fsharp-stdout", text => new CellOutput("text/plain", text));
            _error = new ConsoleBlock(context, Error, "fsharp-stderr", CellOutput.Stderr);
        }

        public CellConsoleWriter Out { get; } = new();

        public CellConsoleWriter Error { get; } = new();

        /// <summary>Shows what the cell has written so far. Called on the thread that is stopping.</summary>
        public void ShowSoFar()
        {
            _out.ShowSoFar();
            _error.ShowSoFar();
        }

        /// <summary>
        /// Writes both streams now that the cell's code has run, standard output first, and adds
        /// what was written to <paramref name="outputs"/>.
        /// </summary>
        public async Task FinishAsync(List<CellOutput> outputs)
        {
            if (await _out.FinishAsync().ConfigureAwait(false) is { } written)
                outputs.Add(written);
            if (await _error.FinishAsync().ConfigureAwait(false) is { } writtenError)
                outputs.Add(writtenError);
        }
    }

    private sealed class ConsoleBlock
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

        public async Task<CellOutput?> FinishAsync()
        {
            bool shown;
            lock (_gate)
            {
                // A thread the cell left running can still reach a breakpoint. From here on it has
                // nothing to add: the text below is the last word.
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
}
