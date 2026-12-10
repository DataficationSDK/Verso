using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Scripting;
using Verso.Abstractions;
using Verso.Kernels.Debugging;
using Verso.MagicCommands;

using VersoDiagnostic = Verso.Abstractions.Diagnostic;
using Verso.Resources;

namespace Verso.Kernels;

/// <summary>
/// Built-in C# language kernel powered by Roslyn. Executes C# code in notebook cells
/// with chained state, code completions, diagnostics, and hover information.
/// </summary>
[VersoExtension]
public sealed class CSharpKernel : ILanguageKernel, ISemanticTokenProvider, IDebuggableKernel
{
    private static readonly Regex NuGetReferenceRegex = new(
        @"^#r\s+""nuget:\s*([^""]+)""",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex NuGetSourceRegex = new(
        @"^#i\s+""nuget:\s*([^""]+)""",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex UsingDirectiveRegex = new(
        @"^\s*using\s+(?!static\b)(?!var\b)(?!var\s)(?!\()([A-Za-z_][\w]*(?:\s*\.\s*[A-Za-z_][\w]*)*)\s*;",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private readonly CSharpKernelOptions _options;
    private SemaphoreSlim _executionLock = new(1, 1);
    private ScriptStateManager? _stateManager;
    private RoslynWorkspaceManager? _workspaceManager;
    private ScriptGlobals? _globals;
    private NuGetPackageResolver? _resolver;
    private CSharpDebugController? _debug;
    private bool _initialized;
    private bool _parametersInjected;
    private bool _disposed;
    private Task _disposal = Task.CompletedTask;

    /// <summary>
    /// How long disposing waits for a run still in progress. A cell that has just been cancelled
    /// unwinds in moments. The wait is bounded because a cell can ignore cancellation, and
    /// restarting the kernel is how the user gets out of one that does.
    /// </summary>
    private static readonly TimeSpan RunUnwindBound = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Tracks variables declared in the Roslyn script state via preamble injection, mapped to the
    /// value they were injected with (their snapshot). The republish step uses the snapshot to tell
    /// whether a cell actually modified an injected variable: if it did not, the variable is not
    /// written back, so a store change made between cells (for example a layout writing an input
    /// variable that a later cell reads) is preserved instead of being clobbered by the stale
    /// injected copy. A <c>null</c> snapshot is a placeholder meaning "injected this cell, not yet
    /// snapshotted"; injected store variables are never themselves null.
    /// </summary>
    private readonly Dictionary<string, object?> _injectedStoreVariables = new(StringComparer.Ordinal);

    /// <summary>
    /// Tracks assembly paths already added as Roslyn references so a path arriving
    /// twice (e.g. once from a <c>#!nuget</c> magic command and once from a later
    /// <c>#r "nuget:"</c> directive) is added at most once.
    /// </summary>
    private readonly HashSet<string> _addedAssemblyPaths = new(StringComparer.OrdinalIgnoreCase);

    public CSharpKernel() : this(new CSharpKernelOptions()) { }

    public CSharpKernel(CSharpKernelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    // --- IExtension ---

    public string ExtensionId => "verso.kernel.csharp";
    public string Name => "C# (Roslyn)";
    public string Version => "1.0.0";
    public string? Author => "Verso Contributors";
    public string? Description => Strings.Kernel_CSharp_Description;

    // --- ILanguageKernel ---

    public string LanguageId => "csharp";
    public string DisplayName => "C# (Roslyn)";
    public IReadOnlyList<string> FileExtensions { get; } = new[] { ".cs", ".csx" };

    public Task OnLoadedAsync(IExtensionHostContext context) => Task.CompletedTask;
    public Task OnUnloadedAsync() => Task.CompletedTask;

    public Task InitializeAsync()
    {
        if (_initialized) return Task.CompletedTask;

        // Support re-initialization after disposal (kernel restart)
        _disposed = false;

        var imports = _options.DefaultImports ?? CSharpKernelOptions.StandardImports;
        var references = BuildDefaultReferences();

        // Add Verso.Abstractions so CellOutput and other types are available
        // in C# cells without requiring #r "nuget: Verso.Abstractions"
        var abstractionsAssembly = typeof(Verso.Abstractions.CellOutput).Assembly.Location;
        if (!string.IsNullOrEmpty(abstractionsAssembly))
            references.Add(MetadataReference.CreateFromFile(abstractionsAssembly));

        var scriptOptions = ScriptOptions.Default
            .AddImports(imports)
            .AddReferences(references);

        _stateManager = new ScriptStateManager(scriptOptions);
        _workspaceManager = new RoslynWorkspaceManager(imports, references.Select(r => (MetadataReference)r));
        _resolver = new NuGetPackageResolver();
        _executionLock = new SemaphoreSlim(1, 1);
        _globals = null;
        _addedAssemblyPaths.Clear();
        _initialized = true;

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CellOutput>> ExecuteAsync(string code, IExecutionContext context)
        => ExecuteCoreAsync(code, context, session: null);

    /// <summary>
    /// Runs a cell so that it stops at breakpoints and can be stepped. The cell is compiled with a
    /// check ahead of each statement, and is otherwise run exactly as <see cref="ExecuteAsync"/>
    /// runs it. A function can be stepped into when the cell that defined it was run this way too.
    /// </summary>
    public Task<IReadOnlyList<CellOutput>> DebugAsync(string code, IExecutionContext context, IDebugSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return ExecuteCoreAsync(code, context, session);
    }

    private async Task<IReadOnlyList<CellOutput>> ExecuteCoreAsync(
        string code, IExecutionContext context, IDebugSession? session)
    {
        ThrowIfDisposed();
        EnsureInitialized();

        if (string.IsNullOrWhiteSpace(code))
            return Array.Empty<CellOutput>();

        // Released below through this local rather than the field. Disposing the kernel can stop
        // waiting for a run that ignores cancellation, and a restart then puts a new lock in the
        // field that this run never took.
        var executionLock = _executionLock;
        await executionLock.WaitAsync(context.CancellationToken).ConfigureAwait(false);
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalIn = Console.In;
        try
        {
            // Pick up assembly paths deposited by #!nuget / #!extension magic
            // commands earlier in this same cell. The store is consumed (removed)
            // so a subsequent cell's kernel does not re-process the same paths and
            // attribute the resulting "Installed Packages" feedback to the wrong
            // cell — see the misattribution bug fixed by removing
            // ResolvedPackagesStoreKey. Tracking via _addedAssemblyPaths keeps
            // duplicate paths (across magic command + #r directive) idempotent.
            var magicCommandPaths = new List<string>();
            if (context.Variables.TryGet<List<string>>(NuGetMagicCommand.AssemblyStoreKey, out var stored)
                && stored is { Count: > 0 })
            {
                foreach (var p in stored)
                {
                    if (_addedAssemblyPaths.Add(p))
                        magicCommandPaths.Add(p);
                }
                context.Variables.Remove(NuGetMagicCommand.AssemblyStoreKey);
            }

            // Process #i "nuget:" source directives and #r "nuget:" package directives
            var (cleanedCode, nugetResults) = await ProcessNuGetReferencesAsync(
                code, context, context.CancellationToken).ConfigureAwait(false);

            // Combine: paths from #r directives plus paths from magic commands.
            var directivePaths = nugetResults
                .SelectMany(r => r.AssemblyPaths)
                .Where(p => _addedAssemblyPaths.Add(p))
                .ToList();
            var newAssemblyPaths = magicCommandPaths.Concat(directivePaths).ToList();

            if (newAssemblyPaths.Count > 0)
            {
                _stateManager!.AddReferences(newAssemblyPaths);
                _workspaceManager!.AddReferences(newAssemblyPaths);
            }

            // Always re-publish the cumulative assembly path list so other extensions
            // (e.g. #!sql-connect provider discovery) can load NuGet-resolved assemblies
            // even after intermediate non-#r C# cells. The store key is consumed and
            // removed at the top of every CSharpKernel.ExecuteAsync; without this
            // unconditional re-publish, a plain `Console.WriteLine(...)` cell between
            // `#r "nuget:..."` and `#!sql-connect` would leave the store empty.
            if (_addedAssemblyPaths.Count > 0)
            {
                context.Variables.Set(
                    NuGetMagicCommand.AssemblyStoreKey,
                    _addedAssemblyPaths.ToList());
            }

            // Write "Installed Packages" feedback
            if (nugetResults.Count > 0)
            {
                var html = FormatInstalledPackagesHtml(nugetResults);
                await context.WriteOutputAsync(new CellOutput("text/html", html)).ConfigureAwait(false);
            }

            var consoleWriter = new CellConsoleWriter();
            var consoleErrWriter = new CellConsoleWriter();
            Console.SetOut(consoleWriter.Shared);
            Console.SetError(consoleErrWriter.Shared);

            var standardOutput = new ConsoleBlock(
                context, consoleWriter, "csharp-stdout", text => new CellOutput("text/plain", text));
            var standardError = new ConsoleBlock(context, consoleErrWriter, "csharp-stderr", CellOutput.Stderr);

            // Console.ReadLine() asks the front end for a line rather than reading the process's
            // own standard input, which in the VS Code host is the protocol stream.
            Console.SetIn(new HostInputReader(context, consoleWriter, originalIn));

            // Create globals on first execution so C# cells can access the shared variable store
            _globals ??= new ScriptGlobals(context.Variables);
            _globals.Context = context;

            // Inject notebook parameters as top-level script variables (once)
            if (!_parametersInjected)
            {
                _parametersInjected = true;
                var preamble = BuildParameterPreamble(context);
                if (preamble is not null)
                {
                    await _stateManager!.RunAsync(preamble.Value.Code, _globals, context.CancellationToken)
                        .ConfigureAwait(false);

                    // Declare the parameters to the IntelliSense workspace as well, or every cell
                    // that reads one is marked with "name does not exist" (CS0103). The workspace
                    // has no script globals to read the store through, so it gets plain typed
                    // declarations rather than the preamble that ran.
                    _workspaceManager!.AppendExecutedCode(preamble.Value.Declarations);
                }
            }

            // Inject shared variables from the store so other kernels' outputs
            // (and widget values like sliders) are accessible by name in C# cells.
            var storePreamble = BuildVariableStorePreamble(context);
            if (storePreamble is not null)
            {
                await _stateManager!.RunAsync(storePreamble, _globals, context.CancellationToken)
                    .ConfigureAwait(false);

                // Make the injected declarations visible to IntelliSense. Without this the
                // Roslyn completion workspace has no record of variables that other kernels
                // pushed into the store, so they never appear in the REPL popup.
                _workspaceManager!.AppendExecutedCode(storePreamble);

                // Snapshot the just-injected values. The republish step compares against these so
                // it can leave an injected variable alone unless the cell actually modified it.
                var injectedState = _stateManager.GetVariables();
                foreach (var name in _injectedStoreVariables.Keys.ToList())
                {
                    if (_injectedStoreVariables[name] is null && injectedState.TryGetValue(name, out var snapshot))
                        _injectedStoreVariables[name] = snapshot;
                }
            }

            ScriptState<object> scriptState;
            if (session is not null)
            {
                scriptState = await RunPausableAsync(
                    code,
                    cleanedCode,
                    context,
                    session,
                    showConsole: () =>
                    {
                        standardOutput.ShowSoFar();
                        standardError.ShowSoFar();
                    }).ConfigureAwait(false);
            }
            else
            {
                // Functions an earlier cell defined while debugging was on still carry their checks.
                _debug?.ClearBreakpoints();
                scriptState = await _stateManager!.RunAsync(cleanedCode, _globals, context.CancellationToken)
                    .ConfigureAwait(false);
            }

            var outputs = new List<CellOutput>();

            // Capture console output (stdout)
            var consoleCell = await standardOutput.FinishAsync().ConfigureAwait(false);
            if (consoleCell is not null)
                outputs.Add(consoleCell);

            // Capture console error output. Writing to Console.Error is not itself a failure, so
            // this records the channel and leaves the verdict to the exception handlers below.
            var errCell = await standardError.FinishAsync().ConfigureAwait(false);
            if (errCell is not null)
                outputs.Add(errCell);

            // Capture return value
            if (scriptState.ReturnValue is not null)
            {
                CellOutput returnOutput;

                if (scriptState.ReturnValue is CellOutput directOutput)
                {
                    returnOutput = directOutput;
                }
                else if (TryExtractCellOutput(scriptState.ReturnValue, out var extracted))
                {
                    // The script may construct a CellOutput from a different assembly load
                    // context, so the `is` check above fails. Fall back to duck-typing.
                    returnOutput = extracted!;
                }
                else
                {
                    returnOutput = await TryFormatAsync(scriptState.ReturnValue, context).ConfigureAwait(false)
                        ?? new CellOutput("text/plain", scriptState.ReturnValue.ToString() ?? "");
                }

                await context.WriteOutputAsync(returnOutput).ConfigureAwait(false);
                outputs.Add(returnOutput);
            }

            // Promote using directives to ScriptOptions so they persist across cells
            var usings = ExtractUsingDirectives(code);
            if (usings.Count > 0)
                _stateManager!.AddImports(usings);

            // Publish variables to the shared variable store. Skip an injected store variable the
            // cell did not modify (its value is still the injected snapshot): writing it back would
            // clobber any change made to the store between cells, e.g. a layout writing an input
            // variable that this cell's logic reads.
            var variables = _stateManager.GetVariables();
            foreach (var kvp in variables)
            {
                if (kvp.Value is null)
                    continue;

                if (_injectedStoreVariables.TryGetValue(kvp.Key, out var snapshot)
                    && ReferenceEquals(snapshot, kvp.Value))
                    continue;

                context.Variables.Set(kvp.Key, kvp.Value);

                // The cell changed an injected variable; track the new value so later cells compare
                // against it rather than the original snapshot.
                if (_injectedStoreVariables.ContainsKey(kvp.Key))
                    _injectedStoreVariables[kvp.Key] = kvp.Value;
            }

            // Append to workspace for future intellisense
            _workspaceManager!.AppendExecutedCode(code);

            return outputs;
        }
        catch (CompilationErrorException ex)
        {
            var message = string.Join(Environment.NewLine, ex.Diagnostics.Select(d => d.ToString()));
            var errorOutput = new CellOutput(
                "text/plain",
                message,
                IsError: true,
                ErrorName: "CompilationError");
            return new[] { errorOutput };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Build a complete error message including inner exceptions so the
            // actual root cause is visible (e.g. TypeLoadException inside UseSqlite).
            var message = $"{ex.GetType().FullName}: {ex.Message}";
            var inner = ex.InnerException;
            while (inner is not null)
            {
                message += $"{Environment.NewLine}  ---> {inner.GetType().FullName}: {inner.Message}";
                inner = inner.InnerException;
            }

            var errorOutput = new CellOutput(
                "text/plain",
                message,
                IsError: true,
                ErrorName: ex.GetType().Name,
                ErrorStackTrace: ex.StackTrace);
            return new[] { errorOutput };
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            Console.SetIn(originalIn);
            if (_globals is not null)
                _globals.Context = null;
            executionLock.Release();
        }
    }

    /// <summary>
    /// Runs a cell with a check ahead of each statement, so it can stop there. When the cell
    /// cannot be given checks it runs as it would with debugging off, and breakpoints in functions
    /// earlier cells defined still apply.
    /// </summary>
    private async Task<ScriptState<object>> RunPausableAsync(
        string code, string cleanedCode, IExecutionContext context, IDebugSession session, Action showConsole)
    {
        var ct = context.CancellationToken;
        if (_debug is null)
        {
            _debug = new CSharpDebugController();

            // The checks call into this assembly, which a cell does not otherwise reference.
            _stateManager!.AddReference(typeof(CellProbes).Assembly);
        }

        // Held for the whole run. Disposing the kernel lets go of the field, and a cell that is
        // still unwinding at that moment has to finish with the controller it started with.
        var debug = _debug;

        // The ordinary path drops package directives from the text, which moves every line below
        // them up. Blanking them keeps each statement on the line the user sees it on.
        var pausableCode = NuGetReferenceRegex.Replace(
            NuGetSourceRegex.Replace(code, BlankKeepingLineBreaks), BlankKeepingLineBreaks);

        var prepared = PreparePausable(debug, pausableCode, context.CellId, ct, out var gaveUp);
        if (gaveUp)
        {
            await context.WriteOutputAsync(new CellOutput("text/plain", Strings.Debug_CSharp_CellNotPausable))
                .ConfigureAwait(false);
        }

        debug.BeginRun(session, context, showConsole);
        try
        {
            if (prepared is null)
            {
                // The cell has no checks of its own, but a function an earlier debugged cell defined
                // can still stop it, so it is given a thread of its own as the run below is. There
                // is no frame for the cell's own code: a function it calls starts a call stack of
                // its own rather than continuing whichever one the caller happened to be in.
                var ran = await Task.Run(
                    () =>
                    {
                        CellProbes.SetCurrent(null);
                        return _stateManager!.RunAsync(cleanedCode, _globals, ct);
                    },
                    ct).ConfigureAwait(false);
                debug.Completed(context.CellId, unit: null);
                return ran;
            }

            var (script, unit) = prepared.Value;
            debug.Adopt(unit);

            ScriptState<object> state;
            try
            {
                // A stopped cell holds its thread until the user lets it carry on. The cell is
                // given a thread of its own for that, because the caller's may be the one the
                // user's answer has to arrive on.
                state = await Task.Run(
                    () =>
                    {
                        // The frame for the cell's own statements is the caller of whatever they
                        // call. Setting it here reaches the cell because the cell runs inside
                        // this call.
                        CellProbes.SetCurrent(unit.Root);
                        return _stateManager!.RunScriptAsync(script, _globals, ct);
                    },
                    ct).ConfigureAwait(false);
            }
            catch
            {
                // Stopped by the user or thrown out of: nothing this run declared was kept, so the
                // functions in use are still the ones the run before it left.
                debug.Abandoned(unit);
                throw;
            }

            debug.Completed(context.CellId, unit);
            return state;
        }
        finally
        {
            debug.EndRun();
        }
    }

    /// <summary>
    /// Compiles a cell with checks added. Returns <c>null</c> when the cell does not compile as
    /// written (the ordinary run reports why), has no statement to stop at, or stops compiling
    /// once the checks are in. Only the last of those is a cell the debugger failed, and
    /// <paramref name="gaveUp"/> is true for it alone.
    /// </summary>
    private (Script<object> Script, DebugUnit Unit)? PreparePausable(
        CSharpDebugController debug, string code, Guid cellId, CancellationToken ct, out bool gaveUp)
    {
        gaveUp = false;
        var accepted = false;
        try
        {
            var original = _stateManager!.CreateScript(code, _globals?.GetType());
            var compilation = original.GetCompilation();
            if (compilation.GetDiagnostics(ct).Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error))
                return null;

            accepted = true;

            // Reading a variable to show it can be what breaks the build, in a corner the analysis
            // did not foresee. Stopping without variables is still worth having.
            foreach (var captureVariables in new[] { true, false })
            {
                var plan = CSharpCellInstrumenter.Analyze(compilation, code, captureVariables, ct);
                if (plan is null)
                    break;

                // Imports, a type, a function written as one expression: declarations and nothing
                // else. There is no line to stop on, and nothing has gone wrong.
                if (plan.Probes.Length == 0)
                    return null;

                var unit = debug.CreateUnit(cellId, code, plan.Probes, plan.Methods, out var handle);
                var script = _stateManager.CreateScript(plan.Emit(handle), _globals?.GetType());
                if (!script.Compile(ct).Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error))
                    return (script, unit);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        // An ordinary run accepts the cell and it has statements to stop at, so being unable to
        // add its checks is the debugger's own shortfall and worth saying.
        gaveUp = accepted;
        return null;
    }

    /// <summary>
    /// Puts one of a cell's console streams into the cell. An ordinary run does that once, when it
    /// ends. A cell stopped at a breakpoint has not ended, and what it printed on the way there is
    /// part of what the user stopped to look at, so a debugged run also shows the text each time
    /// the cell stops. It is one block that grows, and the cell ends up holding the same text an
    /// ordinary run would have left.
    /// </summary>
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
                var text = _writer.ReadWhileRunning();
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

    public async Task<IReadOnlyList<Completion>> GetCompletionsAsync(string code, int cursorPosition)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        return await _workspaceManager!.GetCompletionsAsync(code, cursorPosition).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<VersoDiagnostic>> GetDiagnosticsAsync(string code)
    {
        ThrowIfDisposed();
        EnsureInitialized();

        // #i and #r "nuget:" directives are resolved by this kernel and stripped before the code
        // reaches Roslyn, which reads #i as an unknown preprocessor directive (CS1024). Blank
        // them with spaces so every reported position still lines up with the cell. A directive
        // still being typed has no closing quote yet, so a match can run on to a quote on a later
        // line; its line breaks are kept so the lines after it do not shift.
        code = NuGetSourceRegex.Replace(code, BlankKeepingLineBreaks);
        code = NuGetReferenceRegex.Replace(code, BlankKeepingLineBreaks);

        return await _workspaceManager!.GetDiagnosticsAsync(code).ConfigureAwait(false);
    }

    private static string BlankKeepingLineBreaks(Match match)
    {
        var chars = match.Value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is not '\r' and not '\n')
                chars[i] = ' ';
        }

        return new string(chars);
    }

    public async Task<HoverInfo?> GetHoverInfoAsync(string code, int cursorPosition)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        return await _workspaceManager!.GetHoverInfoAsync(code, cursorPosition).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SemanticToken>?> GetSemanticTokensAsync(string code)
    {
        ThrowIfDisposed();
        EnsureInitialized();

        // Blanked as for diagnostics, so Roslyn does not read the rest of a #i line as a directive.
        code = NuGetSourceRegex.Replace(code, BlankKeepingLineBreaks);
        code = NuGetReferenceRegex.Replace(code, BlankKeepingLineBreaks);

        return await _workspaceManager!.GetSemanticTokensAsync(code).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        // A second call made while the first is still waiting on a run finishes with it, so a
        // restart overlapping another does not initialize the kernel only to have the first
        // disposal tear it down again.
        if (_disposed)
            return _disposal.IsCompleted ? ValueTask.CompletedTask : new ValueTask(_disposal);

        _disposed = true;
        _initialized = false;
        _parametersInjected = false;
        _disposal = DisposeCoreAsync();
        return new ValueTask(_disposal);
    }

    private async Task DisposeCoreAsync()
    {
        // A run in progress, typically one just cancelled and on its way out, finishes with the
        // state it started with rather than having it taken away under its last lines.
        var executionLock = _executionLock;
        var idle = await executionLock.WaitAsync(RunUnwindBound).ConfigureAwait(false);

        _injectedStoreVariables.Clear();

        if (_stateManager is not null)
            await _stateManager.DisposeAsync().ConfigureAwait(false);

        _stateManager = null;
        _workspaceManager?.Dispose();
        _workspaceManager = null;
        _resolver = null;
        _globals = null;
        _debug?.Release();
        _debug = null;

        // A run that outlasted the wait still holds the lock and lets go of it on its way out.
        if (idle)
            executionLock.Dispose();
    }

    private async Task<(string CleanedCode, List<NuGetResolveResult> Results)> ProcessNuGetReferencesAsync(
        string code, IExecutionContext context, CancellationToken ct)
    {
        // Process #i "nuget: ..." source directives first
        var sourceMatches = NuGetSourceRegex.Matches(code);
        if (sourceMatches.Count > 0)
        {
            // Get or create the session-scoped source registry
            if (!context.Variables.TryGet<NuGetSourceRegistry>(NuGetSourceRegistry.StoreKey, out var registry)
                || registry is null)
            {
                registry = new NuGetSourceRegistry();
                context.Variables.Set(NuGetSourceRegistry.StoreKey, registry);
            }

            foreach (Match match in sourceMatches)
            {
                var source = NuGetPackageResolver.ParseSourceDirective(match.Groups[1].Value);
                if (source is not null)
                {
                    _resolver!.AddSource(source);
                    registry.AddSource(source);
                }
            }

            // Strip #i lines from the code
            code = NuGetSourceRegex.Replace(code, "").Trim();
        }

        // Process #r "nuget: ..." package directives
        var matches = NuGetReferenceRegex.Matches(code);
        if (matches.Count == 0)
            return (code, new List<NuGetResolveResult>());

        var results = new List<NuGetResolveResult>();

        foreach (Match match in matches)
        {
            var directive = match.Groups[1].Value;
            var parsed = NuGetPackageResolver.ParseNuGetReference(directive);
            if (parsed is null) continue;

            var result = await _resolver!.ResolvePackageAsync(parsed.Value.PackageId, parsed.Value.Version, ct)
                .ConfigureAwait(false);
            results.Add(result);
        }

        // Remove the #r "nuget:" lines from the code
        var cleanedCode = NuGetReferenceRegex.Replace(code, "").Trim();
        return (cleanedCode, results);
    }

    /// <summary>
    /// Builds a C# code snippet that declares notebook parameters as typed script variables,
    /// reading their values from the IVariableStore, plus the same names as bare typed
    /// declarations for the IntelliSense workspace. Returns null if no parameters exist.
    /// </summary>
    private static (string Code, string Declarations)? BuildParameterPreamble(IExecutionContext context)
    {
        var parameters = context.NotebookMetadata?.Parameters;
        if (parameters is null || parameters.Count == 0)
            return null;

        var sb = new System.Text.StringBuilder();
        var declarations = new System.Text.StringBuilder();
        foreach (var (name, def) in parameters)
        {
            // Skip parameters that aren't valid C# identifiers
            if (!IsValidCSharpIdentifier(name))
                continue;

            // Skip required parameters that have no meaningful value in the variable store.
            // Without a real value, we should not inject a synthetic default (e.g. "" or 0)
            // as that masks missing-value validation.
            if (def.Required)
            {
                var hasValue = context.Variables.TryGet<object>(name, out var val)
                    && val is not null
                    && !IsEmptyValue(val, def.Type);
                if (!hasValue)
                    continue;
            }

            var (clrType, defaultLiteral) = def.Type switch
            {
                "int" => ("long", "0L"),
                "float" => ("double", "0.0"),
                "bool" => ("bool", "false"),
                "date" => ("DateOnly", "default"),
                "datetime" => ("DateTimeOffset", "default"),
                _ => ("string", "\"\"")
            };

            // Declare as typed variable, reading from the variable store
            sb.AppendLine($"var {name} = Variables.TryGet<{clrType}>(\"{name}\", out var __{name}__val) ? __{name}__val : {defaultLiteral};");
            declarations.AppendLine($"{clrType} {name} = {defaultLiteral};");
        }

        return sb.Length > 0 ? (sb.ToString(), declarations.ToString()) : null;
    }

    /// <summary>
    /// Builds a C# preamble that injects shared variables from the <see cref="IVariableStore"/>
    /// as top-level script identifiers. Only injects variables that are not yet present in
    /// the Roslyn script state. Once a variable exists (whether from preamble injection or
    /// user declaration), it is never re-injected to avoid type conflicts (e.g. the user
    /// re-declaring a preamble-injected <c>object</c> variable as <c>string</c>).
    /// </summary>
    private string? BuildVariableStorePreamble(IExecutionContext context)
    {
        var descriptors = context.Variables.GetAll();
        if (descriptors.Count == 0) return null;

        // Variables already in the Roslyn script state should not be re-injected.
        // Re-injecting with Get<object>() would cause CS0266 if the user re-declared
        // the variable with a specific type (e.g. string, long).
        var scriptVars = _stateManager!.GetVariables();

        // Parameters were already injected with typed declarations.
        var parameterNames = context.NotebookMetadata?.Parameters?.Keys;

        var sb = new System.Text.StringBuilder();

        foreach (var desc in descriptors)
        {
            if (desc.Value is null) continue;
            if (!IsValidCSharpIdentifier(desc.Name)) continue;
            if (desc.Name.StartsWith("__verso_", StringComparison.Ordinal)) continue;
            if (parameterNames is not null && parameterNames.Contains(desc.Name)) continue;

            // Skip variables already in the script state to avoid type conflicts.
            if (scriptVars.ContainsKey(desc.Name))
                continue;

            // Skip non-serializable types that can't meaningfully be used in script code
            if (desc.Value is Delegate or CancellationToken or Task or IAsyncDisposable)
                continue;

            sb.AppendLine($"var {desc.Name} = Variables.Get<object>(\"{desc.Name}\");");
            _injectedStoreVariables[desc.Name] = null; // snapshot filled once the preamble has run
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    /// <summary>
    /// Returns true if the value is a CLR default or empty for the given parameter type.
    /// </summary>
    private static bool IsEmptyValue(object value, string typeId) => typeId switch
    {
        "string" => value is string s && string.IsNullOrWhiteSpace(s),
        "date" => value is DateOnly d && d == default,
        "datetime" => value is DateTimeOffset dto && dto == default,
        _ => false
    };

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
        "checked", "class", "const", "continue", "decimal", "default", "delegate", "do",
        "double", "else", "enum", "event", "explicit", "extern", "false", "finally",
        "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int",
        "interface", "internal", "is", "lock", "long", "namespace", "new", "null",
        "object", "operator", "out", "override", "params", "private", "protected",
        "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof",
        "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using",
        "var", "virtual", "void", "volatile", "while"
    };

    private static bool IsValidCSharpIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (CSharpKeywords.Contains(name)) return false;
        if (!char.IsLetter(name[0]) && name[0] != '_') return false;
        for (int i = 1; i < name.Length; i++)
        {
            if (!char.IsLetterOrDigit(name[i]) && name[i] != '_') return false;
        }
        return true;
    }

    private static List<string> ExtractUsingDirectives(string code)
    {
        var namespaces = new List<string>();
        foreach (Match match in UsingDirectiveRegex.Matches(code))
        {
            var ns = match.Groups[1].Value.Replace(" ", "");
            namespaces.Add(ns);
        }
        return namespaces;
    }

    private static string FormatInstalledPackagesHtml(List<NuGetResolveResult> packages)
    {
        // Collect every (id, version) actually resolved across all top-level packages,
        // dedupe by id (keeping the first resolved version), then surface the top-level
        // packages with the rest grouped as transitive dependencies. This makes it
        // possible to diagnose runtime FileNotFound errors by confirming what was
        // actually downloaded (and at which version).
        var topLevelIds = new HashSet<string>(
            packages.Select(p => p.PackageId), StringComparer.OrdinalIgnoreCase);

        var transitive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages)
        {
            foreach (var (id, version) in pkg.ResolvedPackages)
            {
                if (topLevelIds.Contains(id)) continue;
                transitive.TryAdd(id, version);
            }
        }

        var topItems = string.Join("",
            packages.Select(p => $"<li><span>{p.PackageId}, {p.ResolvedVersion}</span></li>"));

        var html = $"<div><b>{Strings.Kernel_InstalledPackages}</b><ul>{topItems}</ul>";

        if (transitive.Count > 0)
        {
            var depItems = string.Join("",
                transitive.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kvp => $"<li><span>{kvp.Key}, {kvp.Value}</span></li>"));
            html += $"<details><summary>Transitive dependencies ({transitive.Count})</summary>" +
                    $"<ul>{depItems}</ul></details>";
        }

        html += "</div>";
        return html;
    }

    private static async Task<CellOutput?> TryFormatAsync(object value, IExecutionContext context)
    {
        var formatters = context.ExtensionHost.GetFormatters();
        if (formatters.Count == 0) return null;

        var fmtContext = new ExecutionFormatterContext(context);

        foreach (var formatter in formatters.OrderByDescending(f => f.Priority))
        {
            if (formatter.SupportedTypes.Any(t => t.IsInstanceOfType(value))
                && formatter.CanFormat(value, fmtContext))
            {
                return await formatter.FormatAsync(value, fmtContext).ConfigureAwait(false);
            }
        }

        return null;
    }

    /// <summary>
    /// Attempts to extract a <see cref="CellOutput"/> from an object that has the same shape
    /// but was loaded in a different assembly context (e.g. via #r in a notebook cell).
    /// </summary>
    private static bool TryExtractCellOutput(object value, out CellOutput? output)
    {
        output = null;
        var type = value.GetType();
        if (type.FullName != "Verso.Abstractions.CellOutput") return false;

        var mimeType = type.GetProperty("MimeType")?.GetValue(value) as string;
        var content = type.GetProperty("Content")?.GetValue(value) as string;
        if (mimeType is null || content is null) return false;

        var isError = type.GetProperty("IsError")?.GetValue(value) is true;
        var errorName = type.GetProperty("ErrorName")?.GetValue(value) as string;
        var errorStackTrace = type.GetProperty("ErrorStackTrace")?.GetValue(value) as string;

        output = new CellOutput(mimeType, content, isError, errorName, errorStackTrace);
        return true;
    }

    /// <summary>
    /// Adapts an <see cref="IExecutionContext"/> to <see cref="IFormatterContext"/> by adding
    /// the three formatting-specific properties.
    /// </summary>
    private sealed class ExecutionFormatterContext : IFormatterContext
    {
        private readonly IExecutionContext _inner;
        public ExecutionFormatterContext(IExecutionContext inner) => _inner = inner;

        public string MimeType => "text/html";
        public double MaxWidth => 800;
        public double MaxHeight => 600;

        public IVariableStore Variables => _inner.Variables;
        public CancellationToken CancellationToken => _inner.CancellationToken;
        public Task WriteOutputAsync(CellOutput output) => _inner.WriteOutputAsync(output);
        public IThemeContext Theme => _inner.Theme;
        public LayoutCapabilities LayoutCapabilities => _inner.LayoutCapabilities;
        public IExtensionHostContext ExtensionHost => _inner.ExtensionHost;
        public INotebookMetadata NotebookMetadata => _inner.NotebookMetadata;
        public INotebookOperations Notebook => _inner.Notebook;
        public string? ActiveLayoutId => _inner.ActiveLayoutId;
        public IReadOnlySet<Guid> CollapsedSections => _inner.CollapsedSections;
        public IOutputChannelHost? OutputChannels => _inner.OutputChannels;
        public System.Globalization.CultureInfo UICulture => _inner.UICulture;
        public Guid? CellId => _inner.CellId;
        public Task RequestFileDownloadAsync(string fileName, string contentType, byte[] data) =>
            _inner.RequestFileDownloadAsync(fileName, contentType, data);
        public Task UpdateOutputAsync(string outputBlockId, CellOutput output) =>
            _inner.UpdateOutputAsync(outputBlockId, output);
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
            throw new InvalidOperationException("Kernel has not been initialized. Call InitializeAsync first.");
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(CSharpKernel));
    }

    private List<PortableExecutableReference> BuildDefaultReferences()
    {
        var references = new List<PortableExecutableReference>();

        // Core runtime assemblies — skip entries from a different Microsoft.NETCore.App
        // version so that multi-targeted hosts don't feed a mismatched System.Runtime
        // (e.g. 10.0.0.0) into Roslyn when the process is running on .NET 8.
        var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (trustedPlatformAssemblies is not null)
        {
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            var separator = OperatingSystem.IsWindows() ? ';' : ':';
            foreach (var path in trustedPlatformAssemblies.Split(separator))
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (fileName.StartsWith("System", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("netstandard", StringComparison.OrdinalIgnoreCase))
                {
                    // Skip assemblies from a different core runtime version
                    var assemblyDir = Path.GetDirectoryName(path);
                    if (assemblyDir is not null &&
                        assemblyDir.Contains("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) &&
                        !assemblyDir.Equals(runtimeDir, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    references.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        // Additional references from options
        if (_options.DefaultReferences is not null)
        {
            foreach (var refPath in _options.DefaultReferences)
            {
                if (File.Exists(refPath))
                {
                    references.Add(MetadataReference.CreateFromFile(refPath));
                }
            }
        }

        return references;
    }
}
