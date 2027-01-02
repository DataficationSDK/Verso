using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Verso.Abstractions;
using Verso.Execution;
using Verso.Kernels;

namespace Verso.Tests.Debugging;

/// <summary>
/// Ending a cell while a thread it started itself is stopped at a breakpoint. Nothing catches an
/// exception that leaves such a thread, so getting this wrong ends the process. Each scenario
/// therefore runs in a process of its own, started from this same assembly, and the test reads
/// its exit code and what it printed.
/// </summary>
[TestClass]
public sealed class StoppedThreadTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private const int BreakpointLine = 4;

    // Each starts Work on a thread of its own and waits for that thread to be done.
    private static readonly Dictionary<string, string> Starts = new()
    {
        ["thread"] = "var t = new System.Threading.Thread(() => Work(1));\nt.Start();\nt.Join();",
        ["pool"] =
            "var done = new System.Threading.ManualResetEventSlim();\n" +
            "System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { Work(1); } finally { done.Set(); } });\n" +
            "done.Wait();",
        ["timer"] =
            "var done = new System.Threading.ManualResetEventSlim();\n" +
            "var timer = new System.Threading.Timer(_ => { try { Work(1); } finally { done.Set(); } }, null, 0, -1);\n" +
            "done.Wait();",

        // The exception that leaves the thread is one the task made, not the one that ended the stop.
        ["thread waiting on a task"] =
            "async System.Threading.Tasks.Task WorkAsync() { await System.Threading.Tasks.Task.Yield(); Work(1); }\n" +
            "var t = new System.Threading.Thread(() => WorkAsync().Wait());\nt.Start();\nt.Join();",
        ["task"] = "await System.Threading.Tasks.Task.Run(() => Work(1));",
    };

    [DataTestMethod]
    [DataRow("thread", "stop")]
    [DataRow("thread", "restart")]
    [DataRow("pool", "stop")]
    [DataRow("pool", "restart")]
    [DataRow("timer", "stop")]
    [DataRow("thread waiting on a task", "stop")]
    [DataRow("task", "stop")]
    [DataRow("task", "restart")]
    public async Task EndingACell_EndsItsStoppedThread_AndNotTheProcess(string start, string end)
    {
        var (exitCode, output, error) = await StartAsync("end", start, end);

        Assert.AreEqual(0, exitCode, error);
        CollectionAssert.AreEqual(
            new[] { "cell: Cancelled", "ran on: nothing", "next cell: Success 2" },
            output);
    }

    [TestMethod]
    public async Task AFailureOfTheCellsOwn_StillEndsTheProcess()
    {
        var (exitCode, output, error) = await StartAsync("fail");

        CollectionAssert.AreEqual(new[] { "cell: Cancelled" }, output);
        Assert.AreNotEqual(0, exitCode);
        StringAssert.Contains(error, "the cell's own failure");
    }

    [TestMethod]
    public async Task AnApplicationsOwnHandler_IsLeftInPlace_AndAskedAboutTheStop()
    {
        var (exitCode, output, error) = await StartAsync("own handler");

        Assert.AreEqual(0, exitCode, error);
        CollectionAssert.AreEqual(
            new[] { "cell: Cancelled", "asked about: OperationCanceledException" },
            output);
    }

    [TestMethod]
    public async Task DebuggingWithoutEndingAStop_LeavesTheHandlerToTheApplication()
    {
        var (exitCode, output, error) = await StartAsync("unused");

        Assert.AreEqual(0, exitCode, error);
        CollectionAssert.AreEqual(new[] { "cell: Success", "handler: free" }, output);
    }

    private static async Task<(int ExitCode, string[] Output, string Error)> StartAsync(params string[] scenario)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(typeof(StoppedThreadTests).Assembly.Location);
        foreach (var argument in scenario)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        using var patience = new CancellationTokenSource(Patience);
        try
        {
            await process.WaitForExitAsync(patience.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"The scenario was still running after {Patience.TotalSeconds:0}s. It printed:\n{await output}");
        }

        return (
            process.ExitCode,
            (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            await error);
    }

    // ------------------------------------------------------------------ in the other process

    internal static Task RunScenarioAsync(string[] scenario) => scenario[0] switch
    {
        "end" => EndAsync(scenario[1], restart: scenario[2] == "restart"),
        "fail" => FailAsync(),
        "own handler" => OwnHandlerAsync(),
        "unused" => UnusedAsync(),
        _ => throw new ArgumentException($"No scenario called {scenario[0]}."),
    };

    private static async Task EndAsync(string start, bool restart)
    {
        await using var scaffold = NewNotebook();
        var ranOn = new List<string>();
        AppDomain.CurrentDomain.SetData("ran on", (Action<string>)ranOn.Add);

        var (running, cancel) = await RunToItsStopAsync(scaffold, start);
        if (restart)
            await scaffold.RestartKernelAsync();
        else
            cancel.Cancel();
        Console.WriteLine($"cell: {(await running).Status}");

        // Long enough for a thread let go by mistake to show itself.
        await Task.Delay(250);
        Console.WriteLine($"ran on: {(ranOn.Count == 0 ? "nothing" : string.Join(", ", ranOn))}");

        var next = scaffold.AddCell(source: "var a = 1;\nvar b = a + 1;\nb");
        scaffold.Debugger.SetBreakpoints(next.Id, new[] { 2 });
        var nextRun = Task.Run(() => scaffold.ExecuteCellAsync(next.Id));
        await StoppedAsync(scaffold, next, nextRun);
        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Console.WriteLine($"next cell: {(await nextRun).Status} {next.Outputs[^1].Content}");
    }

    private static async Task FailAsync()
    {
        await using var scaffold = NewNotebook();
        var (running, cancel) = await RunToItsStopAsync(scaffold, "thread");
        cancel.Cancel();
        Console.WriteLine($"cell: {(await running).Status}");

        var failing = scaffold.AddCell(source:
            "var f = new System.Threading.Thread(() => throw new InvalidOperationException(\"the cell's own failure\"));\n" +
            "f.Start();\nf.Join();");
        await scaffold.ExecuteCellAsync(failing.Id);
        Console.WriteLine("survived");
    }

    private static async Task OwnHandlerAsync()
    {
        Exception? asked = null;
        ExceptionHandling.SetUnhandledExceptionHandler(exception =>
        {
            asked = exception;
            return exception is OperationCanceledException;
        });

        await using var scaffold = NewNotebook();
        var (running, cancel) = await RunToItsStopAsync(scaffold, "thread");
        cancel.Cancel();
        Console.WriteLine($"cell: {(await running).Status}");
        Console.WriteLine($"asked about: {asked?.GetType().Name}");
    }

    private static async Task UnusedAsync()
    {
        await using var scaffold = NewNotebook();
        var (running, _) = await RunToItsStopAsync(scaffold, "thread");
        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Console.WriteLine($"cell: {(await running).Status}");

        ExceptionHandling.SetUnhandledExceptionHandler(_ => false);
        Console.WriteLine("handler: free");
    }

    private static Verso.Scaffold NewNotebook()
    {
        var scaffold = new Verso.Scaffold { DefaultKernelId = "csharp" };
        scaffold.RegisterKernel(new CSharpKernel());
        scaffold.Debugger.Enabled = true;
        return scaffold;
    }

    private static async Task<(Task<ExecutionResult> Running, CancellationTokenSource Cancel)> RunToItsStopAsync(
        Verso.Scaffold scaffold, string start)
    {
        const string note = "((Action<string>)AppDomain.CurrentDomain.GetData(\"ran on\"))?.Invoke";
        var cell = scaffold.AddCell(source:
            $"int Work(int n)\n{{\n    var m = n + 1;\n    {note}(\"thread\");\n    return m;\n}}\n{Starts[start]}\n{note}(\"cell\");");
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { BreakpointLine });

        var cancel = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id, cancel.Token));
        await StoppedAsync(scaffold, cell, running);
        return (running, cancel);
    }

    private static async Task StoppedAsync(Verso.Scaffold scaffold, CellModel cell, Task running)
    {
        while (scaffold.Debugger.CurrentStop?.Frames[^1].CellId != cell.Id)
        {
            if (running.IsCompleted)
                throw new InvalidOperationException(
                    "The cell ended without stopping: " + string.Join("\n", cell.Outputs.Select(o => o.Content)));
            await Task.Delay(10);
        }
    }
}
