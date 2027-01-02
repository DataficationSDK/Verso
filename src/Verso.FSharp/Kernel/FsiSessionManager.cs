using FSharp.Compiler.CodeAnalysis;
using Microsoft.FSharp.Core;
using Verso.Abstractions;
using Verso.FSharp.Kernel.Debugging;
using Verso.Kernels.Debugging;
using static FSharp.Compiler.Interactive.Shell;

namespace Verso.FSharp.Kernel;

/// <summary>
/// Wraps <see cref="FsiEvaluationSession"/> and contains all FCS interop.
/// Callers see only .NET types, apart from the parse and check results of
/// <see cref="ParseAndCheckInteraction"/>, which the debugger reads to prepare a cell.
/// </summary>
internal sealed class FsiSessionManager : IDisposable
{
    private FsiEvaluationSession? _session;
    private StringWriter? _fsiOut;
    private StringWriter? _fsiErr;
    private string[]? _resolvedArgs;
    private bool? _debugProbesReachable;
    private bool _disposed;

    /// <summary>
    /// Directories containing NuGet-resolved assemblies, searched by the
    /// <see cref="AppDomain.AssemblyResolve"/> handler so that type providers
    /// (and other compile-time components) can locate their dependencies.
    /// </summary>
    private readonly HashSet<string> _nugetAssemblyDirectories = new(StringComparer.OrdinalIgnoreCase);
    private bool _resolveHandlerRegistered;

    /// <summary>
    /// The resolved compiler arguments (flags + assembly references) used to initialize the session.
    /// Available after <see cref="Initialize"/> has been called.
    /// </summary>
    public string[] ResolvedArgs => _resolvedArgs ?? Array.Empty<string>();

    /// <summary>
    /// Structured result from an FSI evaluation.
    /// </summary>
    internal sealed record EvalResult(
        string? FsiOutput,
        string? FsiError,
        string? ConsoleOutput,
        string? ConsoleError,
        bool HasCompilationErrors,
        string? CompilationErrorText,
        object? ResultValue);

    /// <summary>
    /// Creates and initializes the FSI evaluation session.
    /// </summary>
    public void Initialize(FSharpKernelOptions options)
    {
        if (_session is not null)
            return;

        _fsiOut = new StringWriter();
        _fsiErr = new StringWriter();

        var fsiConfig = FsiEvaluationSession.GetDefaultConfiguration();

        // Build base args: start from custom or default, then append options-driven flags
        var baseArgs = (options.FsiArgs ?? FSharpKernelOptions.DefaultArgs).ToList();

        // Apply WarningLevel and LangVersion from options
        baseArgs.Add($"--warn:{options.WarningLevel}");
        baseArgs.Add($"--langversion:{options.LangVersion}");

        // Build assembly references from TRUSTED_PLATFORM_ASSEMBLIES
        var assemblyNames = new HashSet<string>(
            FSharpKernelOptions.DefaultAssemblyNames,
            StringComparer.OrdinalIgnoreCase);

        if (options.AdditionalAssemblyNames is not null)
        {
            foreach (var name in options.AdditionalAssemblyNames)
                assemblyNames.Add(name);
        }

        var additionalArgs = new List<string>(baseArgs);
        var trustedPlatformAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (trustedPlatformAssemblies is not null)
        {
            var separator = OperatingSystem.IsWindows() ? ';' : ':';
            foreach (var path in trustedPlatformAssemblies.Split(separator))
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (assemblyNames.Contains(fileName))
                {
                    additionalArgs.Add($"-r:{path}");
                }
            }
        }

        _resolvedArgs = additionalArgs.ToArray();

        _session = FsiEvaluationSession.Create(
            fsiConfig,
            _resolvedArgs,
            new StringReader(""),
            _fsiOut,
            _fsiErr,
            FSharpOption<bool>.Some(false),
            null);
    }

    /// <summary>
    /// Registers directories containing NuGet-resolved assemblies so that
    /// the <see cref="AppDomain.AssemblyResolve"/> handler can find them.
    /// This is required for F# type providers, which load dependencies at
    /// compile time outside the normal <c>#r</c> reference path.
    /// </summary>
    public void AddNuGetAssemblyDirectory(string directory)
    {
        if (string.IsNullOrEmpty(directory)) return;
        _nugetAssemblyDirectories.Add(directory);
        EnsureResolveHandler();
    }

    private void EnsureResolveHandler()
    {
        if (_resolveHandlerRegistered) return;
        AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        _resolveHandlerRegistered = true;
    }

    private System.Reflection.Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
    {
        var assemblyName = new System.Reflection.AssemblyName(args.Name);
        var fileName = assemblyName.Name + ".dll";

        foreach (var dir in _nugetAssemblyDirectories)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                try
                {
                    return System.Reflection.Assembly.LoadFrom(candidate);
                }
                catch
                {
                    // Could not load from this path, continue searching
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Evaluates an F# interaction and returns a structured result.
    /// Console.Out and Console.Error are captured during evaluation. When <paramref name="inputContext"/>
    /// is given, Console.In asks that context's host for input.
    /// </summary>
    public EvalResult EvalInteraction(string code, CancellationToken ct, IExecutionContext? inputContext = null)
    {
        var consoleOutWriter = new StringWriter();
        var consoleErrWriter = new StringWriter();
        return EvalInteractionCore(
            code, ct, inputContext,
            consoleOutWriter, consoleOutWriter, consoleErrWriter, consoleErrWriter, GetOutput);
    }

    /// <summary>
    /// Evaluates an F# interaction as <see cref="EvalInteraction(string, CancellationToken, IExecutionContext?)"/>
    /// does, writing the cell's console streams to writers the caller owns, so that what the cell
    /// has printed can be read while it is stopped at a breakpoint.
    /// </summary>
    public EvalResult EvalInteraction(
        string code, CancellationToken ct, IExecutionContext inputContext,
        CellConsoleWriter consoleOut, CellConsoleWriter consoleError)
    {
        return EvalInteractionCore(
            code, ct, inputContext,
            consoleOut, consoleOut.Shared, consoleError, consoleError.Shared,
            writer => NullIfEmpty(((CellConsoleWriter)writer).ReadWhileRunning()));
    }

    private EvalResult EvalInteractionCore(
        string code, CancellationToken ct, IExecutionContext? inputContext,
        StringWriter consoleOutWriter, TextWriter consoleOutTarget,
        StringWriter consoleErrWriter, TextWriter consoleErrTarget,
        Func<StringWriter, string?> readConsole)
    {
        EnsureSession();

        // Reset FSI output buffers
        _fsiOut!.GetStringBuilder().Clear();
        _fsiErr!.GetStringBuilder().Clear();

        // Capture Console.Out and Console.Error
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        var originalIn = Console.In;

        try
        {
            Console.SetOut(consoleOutTarget);
            Console.SetError(consoleErrTarget);

            // Console.ReadLine() asks the front end for a line rather than reading the process's
            // own standard input, which in the VS Code host is the protocol stream.
            if (inputContext is not null)
                Console.SetIn(new HostInputReader(inputContext, consoleOutWriter, originalIn));

            ct.ThrowIfCancellationRequested();

            var result = _session!.EvalInteractionNonThrowing(code, ct);

            // result is (FSharpChoice<FSharpOption<FsiValue>, exn>, FSharpDiagnostic[])
            var choice = result.Item1;
            var diagnostics = result.Item2;

            // Check for errors in diagnostics
            var errors = diagnostics
                .Where(d => d.Severity.IsError)
                .ToArray();

            if (errors.Length > 0)
            {
                var errorText = string.Join(
                    Environment.NewLine,
                    errors.Select(d => d.ToString()));

                return new EvalResult(
                    FsiOutput: GetOutput(_fsiOut),
                    FsiError: GetOutput(_fsiErr),
                    ConsoleOutput: readConsole(consoleOutWriter),
                    ConsoleError: readConsole(consoleErrWriter),
                    HasCompilationErrors: true,
                    CompilationErrorText: errorText,
                    ResultValue: null);
            }

            // Extract value from FSharpChoice (Choice1Of2 = success, Choice2Of2 = exception)
            object? resultValue = null;
            if (choice.IsChoice1Of2)
            {
                // Use reflection to safely extract the FsiValue from the Choice
                var itemProp = choice.GetType().GetProperty("Item");
                var fsiValueOption = itemProp?.GetValue(choice);
                if (fsiValueOption is not null)
                {
                    // fsiValueOption is FSharpOption<FsiValue> — extract .Value.ReflectionValue
                    var valueProp = fsiValueOption.GetType().GetProperty("Value");
                    var fsiValue = valueProp?.GetValue(fsiValueOption);
                    if (fsiValue is not null)
                    {
                        var reflProp = fsiValue.GetType().GetProperty("ReflectionValue");
                        resultValue = reflProp?.GetValue(fsiValue);
                    }
                }
            }
            else if (choice.IsChoice2Of2)
            {
                // Runtime exception during evaluation
                var itemProp = choice.GetType().GetProperty("Item");
                var exception = itemProp?.GetValue(choice) as Exception;
                return new EvalResult(
                    FsiOutput: GetOutput(_fsiOut),
                    FsiError: GetOutput(_fsiErr),
                    ConsoleOutput: readConsole(consoleOutWriter),
                    ConsoleError: readConsole(consoleErrWriter),
                    HasCompilationErrors: false,
                    CompilationErrorText: null,
                    ResultValue: exception);
            }

            return new EvalResult(
                FsiOutput: GetOutput(_fsiOut),
                FsiError: GetOutput(_fsiErr),
                ConsoleOutput: readConsole(consoleOutWriter),
                ConsoleError: readConsole(consoleErrWriter),
                HasCompilationErrors: false,
                CompilationErrorText: null,
                ResultValue: resultValue);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            Console.SetIn(originalIn);
        }
    }

    /// <summary>
    /// Returns all bound values in the current FSI session.
    /// </summary>
    public List<(string Name, object Value, Type Type)> GetBoundValues()
    {
        EnsureSession();

        var results = new List<(string, object, Type)>();
        foreach (var bv in _session!.GetBoundValues())
        {
            var value = bv.Value.ReflectionValue;
            if (value is not null)
            {
                results.Add((bv.Name, value, value.GetType()));
            }
        }
        return results;
    }

    /// <summary>
    /// Returns the names of all bound values in the session, those that hold null (such as
    /// <c>None</c> and <c>()</c>) included.
    /// </summary>
    public List<string> GetBoundValueNames()
    {
        EnsureSession();
        return _session!.GetBoundValues().Select(bv => bv.Name).ToList();
    }

    /// <summary>
    /// Injects a CLR object as a bound value into the FSI session.
    /// </summary>
    public void AddBoundValue(string name, object value)
    {
        EnsureSession();
        _session!.AddBoundValue(name, value);
    }

    /// <summary>
    /// Evaluates F# code silently (no output captured) for injecting helper modules.
    /// </summary>
    public void EvalSilent(string code)
    {
        EnsureSession();

        _fsiOut!.GetStringBuilder().Clear();
        _fsiErr!.GetStringBuilder().Clear();

        _session!.EvalInteractionNonThrowing(code, CancellationToken.None);
    }

    /// <summary>
    /// Parses and type-checks code as the next interaction of this session would be, without
    /// running it. Nothing it is given is kept: no bindings, no change to the session's state.
    /// </summary>
    /// <remarks>
    /// Code containing a <c>#r "nuget:"</c> directive must not be passed here, because checking it
    /// can resolve the package.
    /// </remarks>
    public (FSharpParseFileResults Parse, FSharpCheckFileResults Check) ParseAndCheckInteraction(string code)
    {
        EnsureSession();
        var (parse, check, _) = _session!.ParseAndCheckInteraction(code, null).ToValueTuple();
        return (parse, check);
    }

    /// <summary>
    /// Makes the checks a debugged F# cell calls reachable from the session's code. Done once per
    /// session, the first time a cell is prepared for debugging.
    /// </summary>
    /// <returns>
    /// Whether the code F# Interactive compiles reaches this kernel's own copy of
    /// <see cref="FSharpCellProbes"/>. It does not when a host has loaded the kernel somewhere F#
    /// Interactive cannot see it, and then no cell can be prepared.
    /// </returns>
    public bool EnsureDebugProbes()
    {
        EnsureSession();
        if (_debugProbesReachable is { } known)
            return known;

        var location = typeof(FSharpCellProbes).Assembly.Location;
        var reachable = false;
        if (!string.IsNullOrEmpty(location) && !location.Contains('"'))
        {
            EvalSilent($"#r @\"{location}\"");

            // Bound to a pattern with no name, so the session gains no value and `it` is untouched.
            var token = Guid.NewGuid().ToString("N");
            EvalSilent($"let () = global.Verso.FSharp.Kernel.Debugging.FSharpCellProbes.Acknowledge(\"{token}\")");
            reachable = FSharpCellProbes.WasAcknowledged(token);
        }

        _debugProbesReachable = reachable;
        return reachable;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_resolveHandlerRegistered)
        {
            AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
            _resolveHandlerRegistered = false;
        }

        _nugetAssemblyDirectories.Clear();
        _fsiOut?.Dispose();
        _fsiErr?.Dispose();
        _session = null;
    }

    private void EnsureSession()
    {
        if (_session is null)
            throw new InvalidOperationException("FSI session has not been initialized. Call Initialize first.");
        if (_disposed)
            throw new ObjectDisposedException(nameof(FsiSessionManager));
    }

    private static string? GetOutput(StringWriter writer)
    {
        var text = writer.ToString();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? NullIfEmpty(string text) => string.IsNullOrEmpty(text) ? null : text;
}
