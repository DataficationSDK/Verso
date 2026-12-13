using Verso.Contexts;
using Verso.Debugging;
using Verso.Execution;
using Verso.Kernels;
using Verso.Testing.Fakes;

namespace Verso.Tests.Debugging;

[TestClass]
public sealed class NotebookDebuggerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [TestMethod]
    public void SetBreakpoints_KeepsThemSorted_AndIgnoresLinesBelowOne()
    {
        var debugger = new NotebookDebugger();
        var cell = Guid.NewGuid();

        debugger.SetBreakpoints(cell, new[] { 7, 0, 3, -2, 7 });

        CollectionAssert.AreEqual(new[] { 3, 7 }, debugger.GetBreakpoints(cell).ToArray());
        CollectionAssert.AreEqual(new[] { cell }, debugger.GetAllBreakpoints().Keys.ToArray());
    }

    [TestMethod]
    public void SetBreakpoints_AnnouncesOnlyARealChange()
    {
        var debugger = new NotebookDebugger();
        var cell = Guid.NewGuid();
        var changes = 0;
        debugger.Changed += () => changes++;

        debugger.SetBreakpoints(cell, new[] { 2 });
        debugger.SetBreakpoints(cell, new[] { 2 });
        debugger.SetBreakpoints(Guid.NewGuid(), Array.Empty<int>());
        Assert.AreEqual(1, changes);

        debugger.SetBreakpoints(cell, Array.Empty<int>());
        Assert.AreEqual(2, changes);
        Assert.AreEqual(0, debugger.GetAllBreakpoints().Count);
    }

    [TestMethod]
    public void AKernelSeesNoBreakpoints_WhileDebuggingIsOff()
    {
        var debugger = new NotebookDebugger();
        var cell = Guid.NewGuid();
        debugger.SetBreakpoints(cell, new[] { 4 });

        using var session = debugger.BeginRun(cell, lineOffset: 0, CancellationToken.None);
        var heard = 0;
        session.BreakpointsChanged += () => heard++;

        Assert.AreEqual(0, session.GetBreakpoints(cell).Count);

        debugger.Enabled = true;
        Assert.AreEqual(1, heard, "Turning debugging on changes what a kernel should stop at.");
        CollectionAssert.AreEqual(new[] { 4 }, session.GetBreakpoints(cell).ToArray());
    }

    [TestMethod]
    public void AKernelSeesBreakpoints_InTheLinesOfTheCodeItWasGiven()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        debugger.SetBreakpoints(cell, new[] { 1, 2, 3, 5 });

        // Two lines of the cell were consumed before the kernel saw the rest.
        using var session = debugger.BeginRun(cell, lineOffset: 2, CancellationToken.None);

        CollectionAssert.AreEquivalent(new[] { 1, 3 }, session.GetBreakpoints(cell).ToArray());
    }

    [TestMethod]
    public async Task AStop_IsShownInTheCellsOwnLines_UntilTheUserResumes()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        using var session = debugger.BeginRun(cell, lineOffset: 2, CancellationToken.None);

        var stopped = WaitForChange(debugger, d => d.CurrentStop is not null);
        var waiting = session.StopAsync(Stop(cell, line: 3));
        await stopped.WaitAsync(Patience);

        var shown = debugger.CurrentStop!;
        Assert.AreEqual(DebugStopReason.Breakpoint, shown.Reason);
        Assert.AreEqual(5, shown.Frames[0].Line);
        Assert.IsFalse(waiting.IsCompleted);

        Assert.IsTrue(debugger.Resume(DebugResumeAction.StepOver));
        Assert.AreEqual(DebugResumeAction.StepOver, await waiting.WaitAsync(Patience));
        Assert.IsNull(debugger.CurrentStop);
        Assert.IsFalse(debugger.Resume(DebugResumeAction.Continue), "Nothing is stopped any more.");
    }

    [TestMethod]
    public async Task AFrameInAnotherCell_IsTranslatedByThatCellsOwnOffset()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var earlier = Guid.NewGuid();
        var running = Guid.NewGuid();
        debugger.BeginRun(earlier, lineOffset: 1, CancellationToken.None).Dispose();
        using var session = debugger.BeginRun(running, lineOffset: 0, CancellationToken.None);

        var stop = new DebugStop(DebugStopReason.Step, new[]
        {
            new DebugFrame("Model", earlier, 3, Array.Empty<DebugVariable>()),
            new DebugFrame("", running, 2, Array.Empty<DebugVariable>()),
            new DebugFrame("library", null, 40, Array.Empty<DebugVariable>()),
        });

        var waiting = session.StopAsync(stop);
        await WaitUntil(() => debugger.CurrentStop is not null);

        CollectionAssert.AreEqual(new[] { 4, 2, 40 }, debugger.CurrentStop!.Frames.Select(f => f.Line).ToArray());
        debugger.Resume(DebugResumeAction.Continue);
        await waiting.WaitAsync(Patience);
    }

    [TestMethod]
    public async Task TurningDebuggingOff_LetsAStoppedCellRunOn()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        using var session = debugger.BeginRun(cell, lineOffset: 0, CancellationToken.None);

        var waiting = session.StopAsync(Stop(cell, line: 1));
        await WaitUntil(() => debugger.CurrentStop is not null);

        debugger.Enabled = false;

        Assert.AreEqual(DebugResumeAction.Continue, await waiting.WaitAsync(Patience));
        Assert.IsNull(debugger.CurrentStop);

        // And a kernel that reaches another stop before it hears is waved straight through.
        Assert.AreEqual(DebugResumeAction.Continue, await session.StopAsync(Stop(cell, line: 2)).WaitAsync(Patience));
    }

    [TestMethod]
    public async Task CancellingTheRun_EndsItsStop()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        using var cts = new CancellationTokenSource();
        using var session = debugger.BeginRun(cell, lineOffset: 0, cts.Token);

        var waiting = session.StopAsync(Stop(cell, line: 1));
        await WaitUntil(() => debugger.CurrentStop is not null);

        cts.Cancel();

        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => waiting.WaitAsync(Patience));
        Assert.IsNull(debugger.CurrentStop);
    }

    [TestMethod]
    public async Task ASecondStop_WaitsForTheFirstToBeAnswered()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        using var session = debugger.BeginRun(cell, lineOffset: 0, CancellationToken.None);

        var first = session.StopAsync(Stop(cell, line: 1));
        await WaitUntil(() => debugger.CurrentStop is not null);
        var second = session.StopAsync(Stop(cell, line: 9));

        Assert.AreEqual(1, debugger.CurrentStop!.Frames[0].Line);

        debugger.Resume(DebugResumeAction.Continue);
        await first.WaitAsync(Patience);
        await WaitUntil(() => debugger.CurrentStop?.Frames[0].Line == 9);

        debugger.Resume(DebugResumeAction.Continue);
        await second.WaitAsync(Patience);
    }

    [TestMethod]
    public void ForgettingACell_DropsItsBreakpoints()
    {
        var debugger = new NotebookDebugger();
        var cell = Guid.NewGuid();
        debugger.SetBreakpoints(cell, new[] { 1 });

        debugger.ForgetCell(cell);

        Assert.AreEqual(0, debugger.GetBreakpoints(cell).Count);
    }

    [TestMethod]
    public void LinesBefore_CountsWhatWasConsumedFromTheTopOfTheCell()
    {
        Assert.AreEqual(0, ExecutionPipeline.LinesBefore("var a = 1;", "var a = 1;"));
        Assert.AreEqual(1, ExecutionPipeline.LinesBefore("#!time\nvar a = 1;", "var a = 1;"));
        Assert.AreEqual(2, ExecutionPipeline.LinesBefore("#!time\r\n\r\nvar a = 1;", "var a = 1;"));
        Assert.AreEqual(0, ExecutionPipeline.LinesBefore("something else", "var a = 1;"));
        Assert.AreEqual(0, ExecutionPipeline.LinesBefore(null, "var a = 1;"));
    }

    // ------------------------------------------------------------------ through a notebook

    [TestMethod]
    public async Task ADebuggedCSharpCell_StopsAtItsBreakpoint_AndRunsOnWhenResumed()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());

        var cell = scaffold.AddCell(source: "var a = 1;\nvar b = a + 41;\nb");
        Assert.IsTrue(scaffold.CanDebugCell(cell.Id));

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        var stop = scaffold.Debugger.CurrentStop!;
        Assert.AreEqual(cell.Id, stop.Frames[0].CellId);
        Assert.AreEqual(2, stop.Frames[0].Line);
        Assert.AreEqual("1", stop.Frames[0].Variables.Single(v => v.Name == "a").Value);
        Assert.IsFalse(running.IsCompleted, "The cell holds still while it is stopped.");

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        var result = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, result.Status);
        Assert.AreEqual("42", cell.Outputs[^1].Content);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
    }

    [TestMethod]
    public async Task CancellingAStoppedCell_ReportsItCancelled()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "var a = 1;\nConsole.WriteLine(\"ran on\");");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        using var cts = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id, cts.Token));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        cts.Cancel();
        var result = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, result.Status);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
        Assert.IsFalse(cell.Outputs.Any(o => o.Content.Contains("ran on")));
    }

    [TestMethod]
    public async Task RestartingTheKernel_EndsACellThatSwallowsTheCancel_AndLeavesNoStopBehind()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());

        // The cell catches whatever ends its stop and goes round again, to the same breakpoint.
        var cell = scaffold.AddCell(source:
            "for (var i = 0; i < 3; i++)\n{\n    try\n    {\n        var x = i;\n    }\n    catch (Exception) { }\n}");
        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 5 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        await scaffold.RestartKernelAsync().WaitAsync(Patience);
        await running.WaitAsync(Patience);

        // Ending the one stop would leave the cell stopped at the next, holding the notebook's
        // only stop with no kernel behind it.
        Assert.IsNull(scaffold.Debugger.CurrentStop);

        // And a cell run on the kernel that came back can stop and be seen to.
        var next = scaffold.AddCell(source: "var a = 1;\nvar b = a + 1;\nb");
        scaffold.Debugger.SetBreakpoints(next.Id, new[] { 2 });
        var nextRun = Task.Run(() => scaffold.ExecuteCellAsync(next.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);
        Assert.AreEqual(next.Id, scaffold.Debugger.CurrentStop!.Frames[0].CellId);

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await nextRun.WaitAsync(Patience)).Status);
        Assert.AreEqual("2", next.Outputs[^1].Content);
    }

    [TestMethod]
    public async Task RestartingAnotherKernel_LeavesAStoppedCellStopped()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        scaffold.RegisterKernel(new StoppingKernel(lineInCode: 1));
        var cell = scaffold.AddCell(source: "var a = 1;\nvar b = a + 1;\nb");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        await scaffold.RestartKernelAsync("stopping").WaitAsync(Patience);

        // The C# cell's kernel was not the one restarted, so it is neither ended nor let go.
        Assert.IsNotNull(scaffold.Debugger.CurrentStop);
        Assert.IsFalse(running.IsCompleted);

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
        Assert.AreEqual("2", cell.Outputs[^1].Content);
    }

    [TestMethod]
    public async Task RestartingTheKernel_CancelsACellThatIsRunningOnIt()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());

        // The cell waits on a prompt nobody answers, which ends only when its run is cancelled.
        var waiting = false;
        scaffold.InputRequester = async (_, _, _, token) =>
        {
            waiting = true;
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        var cell = scaffold.AddCell(source: "await GetInputAsync(\"wait\")");

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => waiting);

        await scaffold.RestartKernelAsync().WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, (await running.WaitAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task ACellThatRestartsItsOwnKernel_IsNotEndedByTheRestart()
    {
        // A cell can restart the kernel it is running on, as the restart magic command does.
        // That run asked for the restart and is not one of those it ends.
        bool? cancelledAfterwards = null;
        var kernel = new Verso.Testing.Fakes.FakeLanguageKernel("restarting", executeFunc: async (_, context) =>
        {
            await context.Notebook.RestartKernelAsync();
            cancelledAfterwards = context.CancellationToken.IsCancellationRequested;
            return Array.Empty<CellOutput>();
        });

        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = kernel.LanguageId;
        scaffold.RegisterKernel(kernel);
        var cell = scaffold.AddCell(source: "restart");

        var result = await scaffold.ExecuteCellAsync(cell.Id).WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, result.Status);
        Assert.AreEqual(false, cancelledAfterwards);
    }

    [TestMethod]
    public async Task RestartingTheKernel_EndsAStoppedCell_WithoutRunningTheRestOfIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"verso-restart-{Guid.NewGuid():N}.txt");
        try
        {
            await using var scaffold = new Verso.Scaffold();
            scaffold.DefaultKernelId = "csharp";
            scaffold.RegisterKernel(new CSharpKernel());
            var cell = scaffold.AddCell(source: $"var a = 1;\nSystem.IO.File.WriteAllText(@\"{path}\", \"ran\");");

            scaffold.Debugger.Enabled = true;
            scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

            var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
            await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

            await scaffold.RestartKernelAsync().WaitAsync(Patience);
            var result = await running.WaitAsync(Patience);

            Assert.IsFalse(File.Exists(path), "The line below the stop ran.");
            Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, result.Status);
            Assert.IsFalse(cell.Outputs.Any(o => o.IsError), cell.Outputs.FirstOrDefault(o => o.IsError)?.Content);
            Assert.IsNull(scaffold.Debugger.CurrentStop);

            // And the kernel that came back runs cells.
            var next = scaffold.AddCell(source: "1 + 1");
            Assert.AreEqual(
                ExecutionResult.ExecutionStatus.Success,
                (await scaffold.ExecuteCellAsync(next.Id).WaitAsync(Patience)).Status);
            Assert.AreEqual("2", next.Outputs[^1].Content);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task WhatACSharpCellPrinted_IsInItsOutputWhileItIsStopped_AndOnceAtTheEnd()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "Console.Write(\"loaded;\");\nvar b = 2;\nConsole.Write(\"done\");");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        CollectionAssert.AreEqual(new[] { "loaded;" }, cell.Outputs.Select(o => o.Content).ToArray());

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        var result = await running.WaitAsync(Patience);

        // The block that was showing has grown, and nothing was added beside it.
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, result.Status);
        CollectionAssert.AreEqual(new[] { "loaded;done" }, cell.Outputs.Select(o => o.Content).ToArray());
    }

    [TestMethod]
    public async Task StoppingACSharpCell_LeavesWhatItPrintedInItsOutput()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "Console.Write(\"loaded\");\nvar b = 2;\nConsole.Write(\"never\");");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        using var cts = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id, cts.Token));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        cts.Cancel();
        var result = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, result.Status);
        CollectionAssert.AreEqual(new[] { "loaded" }, cell.Outputs.Select(o => o.Content).ToArray());
    }

    [TestMethod]
    public async Task AKernelThatCannotPause_RunsAsUsualWithDebuggingOn()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "fake";
        scaffold.RegisterKernel(new FakeLanguageKernel("fake"));
        var cell = scaffold.AddCell(source: "hello");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 1 });

        Assert.IsFalse(scaffold.CanDebugCell(cell.Id));
        var result = await scaffold.ExecuteCellAsync(cell.Id).WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, result.Status);
        Assert.AreEqual("Executed: hello", cell.Outputs[0].Content);
    }

    [TestMethod]
    public async Task ThePipeline_TellsTheKernelsSessionHowFarDownTheCellItsCodeStarts()
    {
        var kernel = new StoppingKernel(lineInCode: 2);
        var debugger = new NotebookDebugger { Enabled = true };
        var magic = new PassThroughMagicCommand();

        var pipeline = new ExecutionPipeline(
            new VariableStore(),
            new Verso.Stubs.StubThemeContext(),
            LayoutCapabilities.CellExecute,
            new Verso.Stubs.StubExtensionHostContext(() => new ILanguageKernel[] { kernel }),
            new NotebookMetadataContext(new NotebookModel()),
            new Verso.Stubs.StubNotebookOperations(),
            _ => kernel,
            _ => Task.CompletedTask,
            _ => kernel.LanguageId,
            _ => 1,
            name => name == magic.Name ? magic : null,
            debugger: debugger);

        var cell = new CellModel { Type = "code", Language = "stopping", Source = "#!passthrough\n\nfirst\nsecond" };
        debugger.SetBreakpoints(cell.Id, new[] { 4 });

        var running = Task.Run(() => pipeline.ExecuteAsync(cell, CancellationToken.None));
        await WaitUntil(() => debugger.CurrentStop is not null);

        // The kernel was given the two lines below the magic command and reported its line 2.
        Assert.AreEqual("\nfirst\nsecond", kernel.CodeSeen);
        CollectionAssert.AreEqual(new[] { 3 }, kernel.BreakpointsSeen);
        Assert.AreEqual(3, debugger.CurrentStop!.Frames[0].Line);

        debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task ACellRunWithDebuggingOff_StillHasItsBreakpointsMovedPastItsMagicLines()
    {
        var kernel = new DefiningKernel();
        var debugger = new NotebookDebugger();
        var pipeline = BuildPipeline(kernel, debugger);

        var defining = new CellModel { Type = "code", Language = kernel.LanguageId, Source = "#!passthrough\ndef f(x):\n    y = x * 2\n    return y" };
        var calling = new CellModel { Type = "code", Language = kernel.LanguageId, Source = "f(21)" };
        await pipeline.ExecuteAsync(defining, CancellationToken.None).WaitAsync(Patience);

        debugger.Enabled = true;
        debugger.SetBreakpoints(defining.Id, new[] { 3 });

        // The calling cell runs into the function the first cell defined and stops at line 2 of
        // the code that cell gave the kernel, the line below "def f(x):".
        kernel.StopAt = (defining.Id, 2);
        var running = Task.Run(() => pipeline.ExecuteAsync(calling, CancellationToken.None));
        await WaitUntil(() => debugger.CurrentStop is not null);

        CollectionAssert.AreEqual(new[] { 2 }, kernel.BreakpointsSeen);
        Assert.AreEqual(defining.Id, debugger.CurrentStop!.Frames[0].CellId);
        Assert.AreEqual(3, debugger.CurrentStop!.Frames[0].Line);

        debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task ACellRerunWithDebuggingOff_ReplacesTheOffsetOfItsLastDebuggedRun()
    {
        var kernel = new DefiningKernel();
        var debugger = new NotebookDebugger { Enabled = true };
        var pipeline = BuildPipeline(kernel, debugger);

        var defining = new CellModel { Type = "code", Language = kernel.LanguageId, Source = "def f(x):\n    y = x * 2\n    return y" };
        var calling = new CellModel { Type = "code", Language = kernel.LanguageId, Source = "f(21)" };
        await pipeline.ExecuteAsync(defining, CancellationToken.None).WaitAsync(Patience);

        // A magic line goes in above the code and the cell is run again, this time not debugged.
        debugger.Enabled = false;
        defining.Source = "#!passthrough\n" + defining.Source;
        await pipeline.ExecuteAsync(defining, CancellationToken.None).WaitAsync(Patience);

        debugger.Enabled = true;
        debugger.SetBreakpoints(defining.Id, new[] { 3 });

        kernel.StopAt = (defining.Id, 2);
        var running = Task.Run(() => pipeline.ExecuteAsync(calling, CancellationToken.None));
        await WaitUntil(() => debugger.CurrentStop is not null);

        CollectionAssert.AreEqual(new[] { 2 }, kernel.BreakpointsSeen);
        Assert.AreEqual(3, debugger.CurrentStop!.Frames[0].Line);

        debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
    }

    [TestMethod]
    public void ARunUnderWay_HearsWhenAnotherCellsBreakpointsMoveInTheKernelsLines()
    {
        var debugger = new NotebookDebugger { Enabled = true };
        var cell = Guid.NewGuid();
        debugger.SetBreakpoints(cell, new[] { 3 });

        using var session = debugger.BeginRun(Guid.NewGuid(), lineOffset: 0, CancellationToken.None);
        var heard = 0;
        session.BreakpointsChanged += () => heard++;

        debugger.RecordRun(cell, lineOffset: 1);
        Assert.AreEqual(1, heard);
        CollectionAssert.AreEqual(new[] { 2 }, session.GetBreakpoints(cell).ToArray());

        // Run again from the same place, nothing has moved.
        debugger.RecordRun(cell, lineOffset: 1);
        Assert.AreEqual(1, heard);
    }

    [TestMethod]
    public async Task CodeRunOnTheNotebooksBehalf_IsNeverStopped()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "int Twice(int n)\n{\n    var doubled = n * 2;\n    return doubled;\n}");

        scaffold.Debugger.Enabled = true;
        await scaffold.ExecuteCellAsync(cell.Id).WaitAsync(Patience);
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 3 });

        // Not a cell the user ran, so there is nowhere on screen to show a stop.
        var outputs = await scaffold.ExecuteCodeCaptureOutputsAsync("Twice(21)", "csharp").WaitAsync(Patience);

        Assert.AreEqual("42", outputs[^1].Content);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
    }

    [TestMethod]
    public async Task ACellRunThroughNotebookOperations_IsNeverStopped_ThoughTheUserRunningItIs()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "var a = 1;\nvar b = a + 41;\nb");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });
        var everStopped = false;
        scaffold.Debugger.Changed += () => everStopped |= scaffold.Debugger.CurrentStop is not null;

        // A dashboard tile's Run button, or an extension, has no token that Stop could cancel.
        await scaffold.NotebookOps.ExecuteCellAsync(cell.Id).WaitAsync(Patience);

        Assert.IsFalse(everStopped);
        Assert.AreEqual("42", cell.Outputs[^1].Content);

        // The same cell, run the way a front end runs it for the user, still stops.
        using var cts = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id, cts.Token));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);
        Assert.AreEqual(2, scaffold.Debugger.CurrentStop!.Frames[0].Line);

        cts.Cancel();
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, (await running.WaitAsync(Patience)).Status);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
    }

    [TestMethod]
    public async Task RunAllAndRunFrom_ThroughNotebookOperations_AreNeverStopped()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var first = scaffold.AddCell(source: "var a = 1;\nvar b = a + 41;");
        var second = scaffold.AddCell(source: "var c = b;\nc");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(first.Id, new[] { 2 });
        scaffold.Debugger.SetBreakpoints(second.Id, new[] { 2 });
        var everStopped = false;
        scaffold.Debugger.Changed += () => everStopped |= scaffold.Debugger.CurrentStop is not null;

        await scaffold.NotebookOps.ExecuteAllAsync().WaitAsync(Patience);
        Assert.AreEqual("42", second.Outputs[^1].Content);

        second.Outputs.Clear();
        await scaffold.NotebookOps.ExecuteFromAsync(first.Id).WaitAsync(Patience);
        Assert.AreEqual("42", second.Outputs[^1].Content);

        Assert.IsFalse(everStopped);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
    }

    [TestMethod]
    public async Task ACellRunThroughNotebookOperations_StillHasItsBreakpointsMovedPastItsMagicLines()
    {
        await using var host = new Verso.Extensions.ExtensionHost();
        await host.LoadBuiltInExtensionsAsync();
        await using var scaffold = new Verso.Scaffold(new NotebookModel(), host);
        scaffold.InitializeSubsystems();
        var kernel = new DefiningKernel();
        scaffold.DefaultKernelId = kernel.LanguageId;
        scaffold.RegisterKernel(kernel);

        // The magic command takes the first line, so the kernel is given the function from "def".
        var defining = scaffold.AddCell(source: "#!time\ndef f(x):\n    y = x * 2\n    return y");
        var calling = scaffold.AddCell(source: "f(21)");
        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(defining.Id, new[] { 3 });

        // A dashboard tile's Run button runs the defining cell. That run may not stop, but the
        // kernel now knows the cell's code, and where in the cell that code starts has to be
        // known as well for the breakpoint to be found later.
        kernel.StopAt = (defining.Id, 2);
        await scaffold.NotebookOps.ExecuteCellAsync(defining.Id).WaitAsync(Patience);
        Assert.IsNull(scaffold.Debugger.CurrentStop);

        var running = Task.Run(() => scaffold.ExecuteCellAsync(calling.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        CollectionAssert.AreEqual(new[] { 2 }, kernel.BreakpointsSeen);
        Assert.AreEqual(defining.Id, scaffold.Debugger.CurrentStop!.Frames[0].CellId);
        Assert.AreEqual(3, scaffold.Debugger.CurrentStop!.Frames[0].Line);

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task AFunctionDefinedThroughNotebookOperations_CanStillBeStoppedInByTheUsersRun()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var defining = scaffold.AddCell(source: "int F(int x)\n{\n    var y = x * 2;\n    return y;\n}");
        var calling = scaffold.AddCell(source: "F(21)");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(defining.Id, new[] { 3 });

        // A dashboard tile's Run button runs the defining cell. The run may not stop, but the C#
        // kernel prepares a cell for stopping as it runs it, so it has to do that here as well.
        await scaffold.NotebookOps.ExecuteCellAsync(defining.Id).WaitAsync(Patience);
        Assert.IsNull(scaffold.Debugger.CurrentStop);

        using var cts = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteCellAsync(calling.Id, cts.Token));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        Assert.AreEqual(defining.Id, scaffold.Debugger.CurrentStop!.Frames[0].CellId);
        Assert.AreEqual(3, scaffold.Debugger.CurrentStop!.Frames[0].Line);

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await running.WaitAsync(Patience)).Status);
        Assert.AreEqual("42", calling.Outputs[^1].Content);
    }

    [TestMethod]
    public async Task ACellCallingAFunctionWithABreakpoint_ThroughNotebookOperations_IsNotStoppedInIt()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var defining = scaffold.AddCell(source: "int F(int x)\n{\n    var y = x * 2;\n    return y;\n}");
        var calling = scaffold.AddCell(source: "F(21)");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(defining.Id, new[] { 3 });
        var everStopped = false;
        scaffold.Debugger.Changed += () => everStopped |= scaffold.Debugger.CurrentStop is not null;

        // The function carries its checks and has a breakpoint, and the run that calls it is one
        // nobody could end.
        Assert.AreEqual(
            ExecutionResult.ExecutionStatus.Success,
            (await scaffold.ExecuteCellAsync(defining.Id).WaitAsync(Patience)).Status);
        await scaffold.NotebookOps.ExecuteCellAsync(calling.Id).WaitAsync(Patience);

        Assert.IsFalse(everStopped);
        Assert.AreEqual("42", calling.Outputs[^1].Content);
    }

    [TestMethod]
    public async Task RunAllStartedByTheUser_StopsAtABreakpoint_AndCancellingEndsIt()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "var a = 1;\nConsole.WriteLine(\"ran on\");");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        using var cts = new CancellationTokenSource();
        var running = Task.Run(() => scaffold.ExecuteAllAsync(cts.Token));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);
        Assert.AreEqual(cell.Id, scaffold.Debugger.CurrentStop!.Frames[0].CellId);

        cts.Cancel();
        var results = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, results.Single().Status);
        Assert.IsNull(scaffold.Debugger.CurrentStop);
        Assert.IsFalse(cell.Outputs.Any(o => o.Content.Contains("ran on")));
    }

    [TestMethod]
    public async Task DisposingTheNotebook_LetsAStoppedCellGo()
    {
        var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "csharp";
        scaffold.RegisterKernel(new CSharpKernel());
        var cell = scaffold.AddCell(source: "var a = 1;\nvar b = 2;");

        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });
        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        await scaffold.DisposeAsync().AsTask().WaitAsync(Patience);
        await running.WaitAsync(Patience);
    }

    private static DebugStop Stop(Guid cell, int line)
        => new(DebugStopReason.Breakpoint, new[] { new DebugFrame("", cell, line, Array.Empty<DebugVariable>()) });

    private static Task WaitForChange(NotebookDebugger debugger, Func<NotebookDebugger, bool> condition)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        debugger.Changed += () =>
        {
            if (condition(debugger)) seen.TrySetResult();
        };
        return seen.Task;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for the debugger.");
            await Task.Delay(10);
        }
    }

    /// <summary>A kernel that stops once, at a fixed line of whatever code it is given.</summary>
    private sealed class StoppingKernel : ILanguageKernel, IDebuggableKernel
    {
        private readonly int _lineInCode;

        public StoppingKernel(int lineInCode) => _lineInCode = lineInCode;

        public string? CodeSeen { get; private set; }
        public int[] BreakpointsSeen { get; private set; } = Array.Empty<int>();

        public string ExtensionId => "com.test.stopping";
        public string Name => "Stopping";
        public string Version => "1.0.0";
        public string? Author => null;
        public string? Description => null;
        public string LanguageId => "stopping";
        public string DisplayName => "Stopping";
        public IReadOnlyList<string> FileExtensions => Array.Empty<string>();

        public Task OnLoadedAsync(IExtensionHostContext context) => Task.CompletedTask;
        public Task OnUnloadedAsync() => Task.CompletedTask;
        public Task InitializeAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<CellOutput>> ExecuteAsync(string code, IExecutionContext context)
            => throw new InvalidOperationException("With debugging on, a kernel that can pause is asked to.");

        public async Task<IReadOnlyList<CellOutput>> DebugAsync(string code, IExecutionContext context, IDebugSession session)
        {
            CodeSeen = code;
            BreakpointsSeen = session.GetBreakpoints(context.CellId).OrderBy(l => l).ToArray();
            await session.StopAsync(new DebugStop(
                DebugStopReason.Breakpoint,
                new[] { new DebugFrame("", context.CellId, _lineInCode, Array.Empty<DebugVariable>()) }));
            return Array.Empty<CellOutput>();
        }

        public Task<IReadOnlyList<Completion>> GetCompletionsAsync(string code, int cursorPosition)
            => Task.FromResult<IReadOnlyList<Completion>>(Array.Empty<Completion>());

        public Task<IReadOnlyList<Diagnostic>> GetDiagnosticsAsync(string code)
            => Task.FromResult<IReadOnlyList<Diagnostic>>(Array.Empty<Diagnostic>());

        public Task<HoverInfo?> GetHoverInfoAsync(string code, int cursorPosition)
            => Task.FromResult<HoverInfo?>(null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ExecutionPipeline BuildPipeline(ILanguageKernel kernel, NotebookDebugger debugger)
    {
        var magic = new PassThroughMagicCommand();
        return new ExecutionPipeline(
            new VariableStore(),
            new Verso.Stubs.StubThemeContext(),
            LayoutCapabilities.CellExecute,
            new Verso.Stubs.StubExtensionHostContext(() => new[] { kernel }),
            new NotebookMetadataContext(new NotebookModel()),
            new Verso.Stubs.StubNotebookOperations(),
            _ => kernel,
            _ => Task.CompletedTask,
            _ => kernel.LanguageId,
            _ => 1,
            name => name == magic.Name ? magic : null,
            debugger: debugger);
    }

    /// <summary>
    /// A kernel that, like one holding state between cells, can stop in a cell other than the one
    /// running: once told where, a debugged run stops at that line of the code the named cell gave it.
    /// </summary>
    private sealed class DefiningKernel : ILanguageKernel, IDebuggableKernel
    {
        public (Guid Cell, int Line)? StopAt { get; set; }
        public int[] BreakpointsSeen { get; private set; } = Array.Empty<int>();

        public string ExtensionId => "com.test.defining";
        public string Name => "Defining";
        public string Version => "1.0.0";
        public string? Author => null;
        public string? Description => null;
        public string LanguageId => "defining";
        public string DisplayName => "Defining";
        public IReadOnlyList<string> FileExtensions => Array.Empty<string>();

        public Task OnLoadedAsync(IExtensionHostContext context) => Task.CompletedTask;
        public Task OnUnloadedAsync() => Task.CompletedTask;
        public Task InitializeAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<CellOutput>> ExecuteAsync(string code, IExecutionContext context)
            => Task.FromResult<IReadOnlyList<CellOutput>>(Array.Empty<CellOutput>());

        public async Task<IReadOnlyList<CellOutput>> DebugAsync(string code, IExecutionContext context, IDebugSession session)
        {
            if (StopAt is { } at)
            {
                BreakpointsSeen = session.GetBreakpoints(at.Cell).OrderBy(l => l).ToArray();
                await session.StopAsync(new DebugStop(
                    DebugStopReason.Breakpoint,
                    new[] { new DebugFrame("f", at.Cell, at.Line, Array.Empty<DebugVariable>()) }));
            }
            return Array.Empty<CellOutput>();
        }

        public Task<IReadOnlyList<Completion>> GetCompletionsAsync(string code, int cursorPosition)
            => Task.FromResult<IReadOnlyList<Completion>>(Array.Empty<Completion>());

        public Task<IReadOnlyList<Diagnostic>> GetDiagnosticsAsync(string code)
            => Task.FromResult<IReadOnlyList<Diagnostic>>(Array.Empty<Diagnostic>());

        public Task<HoverInfo?> GetHoverInfoAsync(string code, int cursorPosition)
            => Task.FromResult<HoverInfo?>(null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PassThroughMagicCommand : IMagicCommand
    {
        public string ExtensionId => "test.passthrough";
        public string Name => "passthrough";
        public string Version => "0.1.0";
        public string? Author => null;
        public string Description => "Consumes its own line and lets the rest run.";
        public IReadOnlyList<ParameterDefinition> Parameters => Array.Empty<ParameterDefinition>();

        public Task OnLoadedAsync(IExtensionHostContext context) => Task.CompletedTask;
        public Task OnUnloadedAsync() => Task.CompletedTask;
        public Task ExecuteAsync(string arguments, IMagicCommandContext context) => Task.CompletedTask;
    }
}
