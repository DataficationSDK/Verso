using System.Text;
using System.Text.RegularExpressions;
using Verso.Abstractions;
using Verso.FSharp.Kernel;
using Verso.FSharp.Kernel.Debugging;
using Verso.Kernels.Debugging;
using Verso.Testing.Fakes;
using Verso.Testing.Stubs;

namespace Verso.FSharp.Tests.Kernel.Debugging;

/// <summary>
/// Runs the same cells in two fresh F# Interactive sessions: as written in one, and prepared for
/// debugging in the other, exactly as the kernel prepares them. Then compares everything an
/// ordinary run leaves behind: F# Interactive's own output (the <c>val</c> lines), what the cell
/// printed, its compile errors, its value or exception, and the values bound in the session.
/// </summary>
/// <remarks>
/// The debugged side runs inside a debugging run. By default the session single-steps every
/// statement from the cell's first line, so every check stops and every stop describes its
/// variables: the cell must still do exactly what it does when nothing is debugged.
/// </remarks>
internal sealed class EquivalenceHarness : IDisposable
{
    private static readonly Regex FsiAssemblyName = new(@"FSI_\d+");

    // F# names the classes it generates for closures, object expressions and pattern temporaries
    // after the line they start on, as the text is laid out, with a counter that grows through the
    // session. The prepared text has more lines, so these names differ; so do they between two
    // ordinary runs of the same cell. Nothing a cell does depends on them.
    private static readonly Regex GeneratedName = new(@"@\d+(-\d+)?");
    private static readonly Regex StackLine = new(@"input\.fsx:line (\d+)");

    private readonly FsiSessionManager _plain;
    private readonly FsiSessionManager _debugged;
    private readonly FSharpDebugController _controller = new();

    public EquivalenceHarness(FSharpKernelOptions? options = null)
    {
        _plain = NewSession(options ?? new FSharpKernelOptions());
        _debugged = NewSession(options ?? new FSharpKernelOptions());
    }

    /// <summary>
    /// Which of the rewriter's rules apply to the debugged side. A test turns one off to show that
    /// the cell still ends as a plain run does without it.
    /// </summary>
    public FSharpCellRewriter.RewriteRules Rules { get; init; } = FSharpCellRewriter.RewriteRules.All;

    /// <summary>Whether the debugged side single-steps every statement. On by default.</summary>
    public bool StepEverything { get; init; } = true;

    /// <summary>Cells the debugger did not prepare although they compile, with the reason.</summary>
    public List<string> Refused { get; } = new();

    /// <summary>Every difference found, one line each.</summary>
    public List<string> Differences { get; } = new();

    /// <summary>The cells that ran prepared for debugging: the text each ran as, and its statements.</summary>
    public List<(string Label, string Text, FSharpProbeInfo[] Probes)> Prepared { get; } = new();

    /// <summary>Every line a cell would have put in its output about debugging.</summary>
    public List<string> Notes { get; } = new();

    /// <summary>Every stop made, for tests that check where cells stopped.</summary>
    public List<(Guid Cell, DebugStop Stop)> Stops { get; } = new();

    /// <summary>The text each prepared cell ran as, for reading when a test fails.</summary>
    public StringBuilder Log { get; } = new();

    private static FsiSessionManager NewSession(FSharpKernelOptions options)
    {
        // As the kernel sets up a session: the default opens, and Verso.Abstractions referenced.
        var session = new FsiSessionManager();
        session.Initialize(options);
        foreach (var ns in FSharpKernelOptions.DefaultOpenNamespaces)
            session.EvalSilent($"open {ns}");
        session.EvalSilent($"#r @\"{typeof(IVariableStore).Assembly.Location}\"");

        // And as the kernel's first run of a cell does: `Variables`, `tryGetVar` and `display`.
        new VariableBridge(options).InjectVariables(session, new Verso.Contexts.VariableStore());
        return session;
    }

    /// <summary>Runs cells in order, as one notebook.</summary>
    public void RunAll(string label, IEnumerable<string> cells, IReadOnlyDictionary<int, int[]>? breakpoints = null)
    {
        var index = 0;
        foreach (var cell in cells)
        {
            index++;
            Run($"{label} cell {index}", cell, breakpoints is not null && breakpoints.TryGetValue(index, out var lines) ? lines : null);
        }
    }

    /// <summary>
    /// Runs one cell on both sides and records any difference.
    /// </summary>
    /// <returns>The stops the debugged side made.</returns>
    public List<DebugStop> Run(string label, string code, int[]? breakpoints = null, FakeDebugSession? session = null)
    {
        var plain = _plain.EvalInteraction(code, CancellationToken.None);

        var cellId = Guid.NewGuid();
        var preparation = FSharpKernel.Prepare(_debugged, _controller, code, code, cellId, rules: Rules);
        if (preparation.Unit is null && preparation.Note is not null)
            Refused.Add($"{label}: {preparation.Problem}");
        if (preparation.Note is not null)
            Notes.Add($"{label}: {preparation.Note}");
        if (preparation.Text is not null)
            Prepared.Add((label, preparation.Text, preparation.Unit!.Probes));

        session ??= StepEverything && breakpoints is null
            ? new FakeDebugSession(Enumerable.Repeat(DebugResumeAction.StepInto, 5000).ToArray())
            : new FakeDebugSession();
        // Every line carries a breakpoint, so the first statement that runs stops, and every one
        // after it is reached by stepping into it.
        var everyLine = Enumerable.Range(1, code.Split('\n').Length).ToArray();
        session.SetBreakpoints(cellId, breakpoints ?? (StepEverything ? everyLine : Array.Empty<int>()));

        var context = new StubExecutionContext { CellId = cellId };
        var stdout = new CellConsoleWriter();
        var stderr = new CellConsoleWriter();
        var before = session.Stops.Count;

        _controller.BeginRun(session, CancellationToken.None);
        FsiSessionManager.EvalResult debugged;
        try
        {
            if (preparation.Unit is { } unit)
            {
                _controller.Adopt(unit);
                using (_controller.RecordAssemblies(unit))
                    debugged = _debugged.EvalInteraction(preparation.Text!, CancellationToken.None, context, stdout, stderr);

                if (debugged.HasCompilationErrors || debugged.ResultValue is Exception)
                    _controller.Abandoned(unit);
                else
                    _controller.Completed(cellId, unit);

                Log.AppendLine("---- " + label).AppendLine(preparation.Text);
            }
            else
            {
                debugged = _debugged.EvalInteraction(code, CancellationToken.None, context, stdout, stderr);
            }
        }
        finally
        {
            _controller.EndRun();
        }

        Compare(label, plain, debugged);

        var stops = session.Stops.Skip(before).ToList();
        foreach (var stop in stops)
        {
            Stops.Add((cellId, stop));
            if (stop.Frames.Count == 0 || stop.Frames[0].Line < 1)
                Differences.Add($"{label}: a stop without a place");
        }
        return stops;
    }

    private void Compare(string label, FsiSessionManager.EvalResult plain, FsiSessionManager.EvalResult debugged)
    {
        void Same(string what, string? a, string? b)
        {
            if ((a ?? "") != (b ?? ""))
                Differences.Add($"{label}: {what} differs\n  plain:    {a}\n  debugged: {b}");
        }

        Same("F# Interactive output", Normalize(plain.FsiOutput), Normalize(debugged.FsiOutput));
        Same("console output", plain.ConsoleOutput, debugged.ConsoleOutput);
        Same("console error", plain.ConsoleError, debugged.ConsoleError);
        Same("compile errors", plain.CompilationErrorText, debugged.CompilationErrorText);
        Same("value", DescribeResult(plain.ResultValue), DescribeResult(debugged.ResultValue));

        if (plain.ResultValue is Exception thrown && debugged.ResultValue is Exception debuggedThrown)
        {
            // A prepared function can be too large for the optimizer to fold into its caller, so a
            // debugged run's stack can hold frames an ordinary one folded away. Every line the
            // ordinary run reports has to be there.
            var plainLines = StackLines(thrown);
            var debuggedLines = StackLines(debuggedThrown);
            if (!plainLines.IsSubsetOf(debuggedLines))
                Differences.Add($"{label}: stack lines differ: plain {string.Join(",", plainLines)}, debugged {string.Join(",", debuggedLines)}");
        }

        Same("bound values", Bindings(_plain), Bindings(_debugged));
    }

    private static HashSet<int> StackLines(Exception ex)
        => StackLine.Matches(ex.ToString()).Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();

    private static string Normalize(string? text)
        => GeneratedName.Replace(FsiAssemblyName.Replace(text ?? "", "FSI_N"), "@N").Trim();

    private static string DescribeResult(object? value) => value switch
    {
        null => "null",
        Exception ex => ex.GetType().FullName + ": " + ex.Message,
        _ => Normalize(value.GetType().ToString()) + " " + Normalize(FSharpValueDescriber.Describe(value)),
    };

    private static string Bindings(FsiSessionManager session)
    {
        var text = new StringBuilder();
        text.Append(Normalize(string.Join(",", session.GetBoundValueNames())));
        foreach (var (name, value, type) in session.GetBoundValues())
        {
            text.Append('\n').Append(Normalize(name)).Append(": ").Append(Normalize(type.ToString()));
            if (!IsFunction(type))
                text.Append(" = ").Append(Normalize(FSharpValueDescriber.Describe(value)));
        }
        return text.ToString();
    }

    // A function value is a closure whose class the compiler names; its text says nothing useful.
    private static bool IsFunction(Type type)
    {
        if (typeof(Delegate).IsAssignableFrom(type)) return true;
        for (var t = type; t is not null; t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition().FullName == "Microsoft.FSharp.Core.FSharpFunc`2")
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        _controller.Release();
        _plain.Dispose();
        _debugged.Dispose();
    }
}
