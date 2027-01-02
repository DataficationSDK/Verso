using Verso.Abstractions;
using Verso.Execution;
using Verso.FSharp.Kernel;
using Verso.FSharp.Kernel.Debugging;
using Verso.FSharp.Resources;
using Verso.Testing.Fakes;
using Verso.Testing.Stubs;

namespace Verso.FSharp.Tests.Kernel;

/// <summary>
/// The F# kernel as a debugger sees it, through <see cref="IDebuggableKernel.DebugAsync"/> and a
/// <see cref="FakeDebugSession"/>. Where the behaviour is the same as the C# kernel's, the tests
/// mirror that kernel's.
/// </summary>
[TestClass]
[DoNotParallelize] // Console.Out is process-wide, and the checks' switch is shared by every kernel
public sealed class FSharpKernelDebugTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // The model function sits in a cell of its own so there is something to step into, and so a
    // breakpoint can sit in a cell other than the one that is running.
    private static readonly string ModelCell = Cell(
        "let model x =",
        "    let basis = offset + factor * float x",
        "    let wave = 4.0 * sin (float x / 3.0)",
        "    basis + wave");

    private static readonly string SeriesCell = Cell(
        "let xs = [| 1 .. 30 |]",
        "let ys = xs |> Array.map (fun x -> model x)",
        "let top = Array.max ys",
        "printfn \"max = %.3f\" top");

    private FSharpKernel _kernel = null!;

    private static string Cell(params string[] lines) => string.Join("\n", lines);

    [TestInitialize]
    public async Task Setup()
    {
        _kernel = new FSharpKernel();
        await _kernel.InitializeAsync();
    }

    [TestCleanup]
    public async Task Cleanup() => await _kernel.DisposeAsync();

    [TestMethod]
    public void TheKernel_CanPauseARunningCell()
    {
        Assert.IsInstanceOfType<IDebuggableKernel>(_kernel);
    }

    [TestMethod]
    public async Task Breakpoint_StopsOnItsLine_WithTheVariablesInScope()
    {
        await _kernel.ExecuteAsync("let factor = 0.45\nlet offset = 20.0", new StubExecutionContext());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let xs = [| 1 .. 30 |]",
                "let scaled = xs |> Array.map (fun x -> offset + factor * float x)",
                "let top = Array.max scaled",
                "top"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual(1, session.Stops.Count);

        var stop = session.Stops[0];
        Assert.AreEqual(DebugStopReason.Breakpoint, stop.Reason);
        Assert.AreEqual(1, stop.Frames.Count);
        Assert.AreEqual("", stop.Frames[0].Name, "Code outside any function has no name.");
        Assert.AreEqual(context.CellId, stop.Frames[0].CellId);
        Assert.AreEqual(3, stop.Frames[0].Line);

        // What the cell declared above the line, innermost first, then what it reads from an
        // earlier cell. `top` is declared on the line itself and has no value yet.
        CollectionAssert.AreEqual(
            new[] { "scaled", "xs", "offset", "factor" },
            stop.Frames[0].Variables.Select(v => v.Name).ToArray());
        Assert.AreEqual("0.45", Variable(stop, "factor").Value);
        Assert.AreEqual("int array", Variable(stop, "xs").TypeName);
        StringAssert.StartsWith(Variable(stop, "xs").Value, "[|1; 2; 3");
    }

    [TestMethod]
    public async Task Variables_IncludeValuesFromEarlierCellsTheCellMentions_AndNotTheKernelsHelpers()
    {
        await _kernel.ExecuteAsync("let answer = 42\nlet unused = 1\nlet nothing : int option = None", new StubExecutionContext());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        AssertNoError(await _kernel.DebugAsync(
            "Variables.Set(\"shared\", 1)\nlet doubled = answer * 2\nlet found = nothing.IsNone\ndoubled",
            context, session));

        var names = session.Stops.Single().Frames[0].Variables.Select(v => v.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "doubled", "answer", "nothing" }, names);
        Assert.AreEqual("None", Variable(session.Stops[0], "nothing").Value);
        Assert.AreEqual("int option", Variable(session.Stops[0], "nothing").TypeName);
    }

    [TestMethod]
    public async Task Stepping_GoesIntoOverAndOutOfAFunctionTheCellCalls()
    {
        await _kernel.ExecuteAsync("let factor = 0.45\nlet offset = 20.0", new StubExecutionContext());

        var modelContext = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(ModelCell, modelContext, new FakeDebugSession()));

        var context = new StubExecutionContext();
        var session = new FakeDebugSession(
                DebugResumeAction.StepInto,
                DebugResumeAction.StepOver,
                DebugResumeAction.StepOver,
                DebugResumeAction.StepOut,
                DebugResumeAction.StepOver,
                DebugResumeAction.Continue)
            .SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => session.SetBreakpoints(context.CellId); // one stop from the breakpoint, the rest from steps

        AssertNoError(await _kernel.DebugAsync(SeriesCell, context, session));

        var where = session.Stops.Select(s => (s.Frames[0].CellId, s.Frames[0].Line, s.Frames[0].Name)).ToArray();
        CollectionAssert.AreEqual(
            new (Guid?, int, string)[]
            {
                (context.CellId, 2, ""),             // the breakpoint
                (modelContext.CellId, 2, "model"),   // into the function, in the cell that defined it
                (modelContext.CellId, 3, "model"),
                (modelContext.CellId, 4, "model"),
                (context.CellId, 3, ""),             // out, past the other twenty-nine calls
                (context.CellId, 4, ""),
            },
            where,
            string.Join(" | ", where));

        Assert.AreEqual(DebugStopReason.Breakpoint, session.Stops[0].Reason);
        Assert.IsTrue(session.Stops.Skip(1).All(s => s.Reason == DebugStopReason.Step));

        // Inside the function: its locals so far and its parameter, and the notebook values it reads.
        var inFunction = session.Stops[2];
        CollectionAssert.AreEqual(
            new[] { "basis", "x", "offset", "factor" },
            inFunction.Frames[0].Variables.Select(v => v.Name).ToArray());
        Assert.AreEqual("1", Variable(inFunction, "x").Value);
        Assert.AreEqual("20.45", Variable(inFunction, "basis").Value);

        // And the call that led there: the cell's own line, which made the call.
        Assert.AreEqual(2, inFunction.Frames.Count, string.Join(" <- ", inFunction.Frames.Select(f => f.Name + "@" + f.Line)));
        Assert.AreEqual(context.CellId, inFunction.Frames[1].CellId);
        Assert.AreEqual(2, inFunction.Frames[1].Line);
        Assert.AreEqual("", inFunction.Frames[1].Name);
        Assert.AreEqual(0, inFunction.Frames[1].Variables.Count);
    }

    [TestMethod]
    public async Task Stepping_OverARecursiveCall_RunsItToTheEnd()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.StepOver)
            .SetBreakpoints(context.CellId, 3);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let rec fact n =",
                "    if n <= 1 then 1",
                "    else n * fact (n - 1)",
                "let r = fact 5",
                "r"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("120", outputs[^1].Content);
        CollectionAssert.AreEqual(new[] { 3, 5 }, session.Stops.Select(s => s.Frames[0].Line).ToArray(),
            "Stepping over the recursive call runs every deeper call to its end, and then the caller's.");
        Assert.AreEqual("fact", session.Stops[0].Frames[0].Name);
        Assert.AreEqual("5", Variable(session.Stops[0], "n").Value);
    }

    [TestMethod]
    public async Task Stepping_AcrossAnAwait_StaysInTheTaskBody()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(
                DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.Continue)
            .SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let work (n: int) = task {",
                "    let a = n + 1",
                "    do! System.Threading.Tasks.Task.Delay(50)",
                "    let b = a * 2",
                "    return b",
                "}",
                "(work 4).Result"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("10", outputs[^1].Content);
        CollectionAssert.AreEqual(new[] { 2, 3, 4, 5 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
        Assert.IsTrue(session.Stops.All(s => s.Frames[0].Name == "work (task)"));
        Assert.AreEqual("5", Variable(session.Stops[2], "a").Value, "The step over the await lands after it, in the same body.");
    }

    [TestMethod]
    public async Task Stepping_AcrossALetBangInAsync_StaysInTheAsyncBody()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(
                DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.Continue)
            .SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let fetch = async {",
                "    let! a = async { return 21 }",
                "    do! Async.Sleep 30",
                "    let b = a * 2",
                "    return b",
                "}",
                "fetch |> Async.RunSynchronously"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("42", outputs[^1].Content);
        CollectionAssert.AreEqual(new[] { 2, 3, 4, 5 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
        Assert.IsTrue(session.Stops.All(s => s.Frames[0].Name == "fetch (async)"));
        Assert.AreEqual("21", Variable(session.Stops[2], "a").Value, "The step over the sleep lands after it, in the same body.");
    }

    [TestMethod]
    public async Task TheCallStack_AfterAnAwait_HoldsTheTaskBody()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);

        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "let work (n: int) = task {",
                "    let a = n + 1",
                "    do! System.Threading.Tasks.Task.Delay(20)",
                "    return a * 2",
                "}",
                "(work 4).Result"),
            context, session));

        // The continuation runs on a thread of the pool, with nothing beneath it from the cell.
        var stop = session.Stops.Single();
        Assert.AreEqual("work (task)", stop.Frames[0].Name);
        Assert.AreEqual(1, stop.Frames.Count, string.Join(" <- ", stop.Frames.Select(f => f.Name + "@" + f.Line)));
    }

    [TestMethod]
    public async Task StepOut_OfALambdaInAPipeline_ReturnsToTheCaller()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(DebugResumeAction.StepOut, DebugResumeAction.Continue)
            .SetBreakpoints(context.CellId, 3);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);

        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "let total =",
                "    [1; 2; 3] |> List.map (fun x ->",
                "        x * 10)",
                "    |> List.sum",
                "total"),
            context, session));

        CollectionAssert.AreEqual(new[] { 3, 5 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
        Assert.AreEqual("lambda", session.Stops[0].Frames[0].Name);
        Assert.AreEqual("", session.Stops[1].Frames[0].Name);
    }

    /// <summary>
    /// Runs a cell to a breakpoint, takes the given steps, and says where each stop was. Every run
    /// has a kernel of its own, so that one test can take several ways through the same cell.
    /// </summary>
    private static async Task<string> Walk(string code, int line, params DebugResumeAction[] steps)
    {
        await using var kernel = new FSharpKernel();
        await kernel.InitializeAsync();
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(steps).SetBreakpoints(context.CellId, line);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);
        AssertNoError(await kernel.DebugAsync(code, context, session));
        return string.Join(", ", session.Stops.Select(s => (s.Frames[0].Name.Length == 0 ? "cell" : s.Frames[0].Name) + " " + s.Frames[0].Line));
    }

    [TestMethod]
    public async Task Stepping_WhereASequenceIsAdvancedByASecondCaller_KeepsToThatCaller()
    {
        // The cell makes the first MoveNext, so the sequence is older than `consume`, which makes
        // the second.
        var code = Cell(
            "let numbers () = seq {",
            "    for i in 1 .. 3 do",
            "        let j = i * 10",
            "        yield j",
            "}",
            "let helper v =",
            "    let w = v + 1",
            "    w",
            "let consume (e: System.Collections.Generic.IEnumerator<int>) =",
            "    e.MoveNext() |> ignore",
            "    let r = helper e.Current",
            "    let q = r * 2",
            "    q",
            "let e = (numbers ()).GetEnumerator()",
            "e.MoveNext() |> ignore",
            "let answer = consume e",
            "answer");
        const DebugResumeAction into = DebugResumeAction.StepInto, over = DebugResumeAction.StepOver, outOf = DebugResumeAction.StepOut;

        Assert.AreEqual("consume 10, consume 11, consume 12", await Walk(code, 10, over, over));
        Assert.AreEqual("consume 10, cell 17", await Walk(code, 10, outOf));

        Assert.AreEqual("consume 10, numbers (seq) 3, consume 11, cell 17", await Walk(code, 10, into, outOf, outOf));
        Assert.AreEqual(
            "consume 10, numbers (seq) 3, numbers (seq) 4, consume 11, consume 12",
            await Walk(code, 10, into, over, over, over));
    }

    [TestMethod]
    public async Task Stepping_WhereASequenceHasOneCaller_GoesBetweenThem()
    {
        const DebugResumeAction over = DebugResumeAction.StepOver, outOf = DebugResumeAction.StepOut;

        var loop = Cell(
            "let numbers () = seq {",
            "    for i in 1 .. 2 do",
            "        let j = i * 10",
            "        yield j",
            "}",
            "let mutable total = 0",
            "for n in numbers () do",
            "    total <- total + n",
            "total");
        Assert.AreEqual("cell 7, cell 8, cell 8, cell 9", await Walk(loop, 7, over, over, over));
        Assert.AreEqual("numbers (seq) 3, numbers (seq) 4, cell 8", await Walk(loop, 3, over, over));
        Assert.AreEqual("numbers (seq) 3, cell 8", await Walk(loop, 3, outOf));

        // Each sequence goes back to the one that is reading it.
        var nested = Cell(
            "let inner () = seq {",
            "    for i in 1 .. 2 do",
            "        let j = i * 10",
            "        yield j",
            "}",
            "let outer () = seq {",
            "    for x in inner () do",
            "        let y = x + 1",
            "        yield y",
            "}",
            "let mutable total = 0",
            "for n in outer () do",
            "    total <- total + n",
            "total");
        Assert.AreEqual(
            "inner (seq) 3, inner (seq) 4, outer (seq) 8, outer (seq) 9, cell 13",
            await Walk(nested, 3, over, over, over, over));
        Assert.AreEqual("inner (seq) 3, outer (seq) 8, cell 13", await Walk(nested, 3, outOf, outOf));

        // Read by the library, a sequence has no line of a cell to go back to between two items.
        var summed = Cell(
            "let numbers () = seq {",
            "    for i in 1 .. 2 do",
            "        let j = i * 10",
            "        yield j",
            "}",
            "let total = numbers () |> Seq.sum",
            "total");
        Assert.AreEqual(
            "numbers (seq) 3, numbers (seq) 4, numbers (seq) 3, numbers (seq) 4, cell 7",
            await Walk(summed, 3, over, over, over, over));

        // A function a sequence calls goes back to the sequence.
        var calls = Cell(
            "let helper x =",
            "    let y = x + 1",
            "    y",
            "let numbers () = seq {",
            "    let j = helper 1",
            "    yield j",
            "}",
            "let total = numbers () |> Seq.sum",
            "total");
        Assert.AreEqual("helper 2, numbers (seq) 6, cell 9", await Walk(calls, 2, outOf, outOf));
    }

    [TestMethod]
    public async Task ABreakpointInAnEarlierCellsFunction_StopsACellThatCallsIt()
    {
        await _kernel.ExecuteAsync("let factor = 0.45\nlet offset = 20.0", new StubExecutionContext());

        var modelContext = new StubExecutionContext();
        await _kernel.DebugAsync(ModelCell, modelContext, new FakeDebugSession());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(modelContext.CellId, 3);
        session.OnStop = _ => session.SetBreakpoints(modelContext.CellId);

        AssertNoError(await _kernel.DebugAsync("model 7", context, session));

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(modelContext.CellId, session.Stops[0].Frames[0].CellId);
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);
        Assert.AreEqual("7", Variable(session.Stops[0], "x").Value);
    }

    [TestMethod]
    public async Task TheCallStack_ShowsCallersWithTheirOwnLines_AcrossCells()
    {
        var first = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "let inner v =",
                "    let w = v + 1",
                "    w * 2",
                "let outer x =",
                "    let a = inner x",
                "    a + 1"),
            first, new FakeDebugSession()));

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(first.CellId, 3);
        AssertNoError(await _kernel.DebugAsync("let r = outer 1\nr", context, session));

        var frames = session.Stops.Single().Frames.Select(f => (f.Name, f.CellId, f.Line)).ToArray();
        CollectionAssert.AreEqual(
            new (string, Guid?, int)[]
            {
                ("inner", first.CellId, 3),
                ("outer", first.CellId, 5),
                ("", context.CellId, 1),
            },
            frames,
            string.Join(" <- ", frames));
    }

    private static string Calls(DebugStop stop)
        => string.Join(" <- ", stop.Frames.Select(f => (f.Name.Length == 0 ? "cell" : f.Name) + " " + f.Line));

    [TestMethod]
    public async Task TheCallStack_ShowsARecursiveFunctionOncePerCall()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);
        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "let rec fact n =",
                "    if n <= 1 then",
                "        let one = 1",
                "        one",
                "    else",
                "        n * fact (n - 1)",
                "fact 5"),
            context, session));

        Assert.AreEqual(
            "fact 4 <- fact 6 <- fact 6 <- fact 6 <- fact 6 <- cell 7",
            Calls(session.Stops.Single()));

        // On one line, every call is waiting on the line the cell is stopped at.
        var oneLine = new StubExecutionContext();
        session = new FakeDebugSession().SetBreakpoints(oneLine.CellId, 1);
        AssertNoError(await _kernel.DebugAsync(
            "let rec down n = if n <= 1 then 1 else n * down (n - 1)\ndown 3", oneLine, session));

        CollectionAssert.AreEqual(
            new[] { "down 1 <- cell 2", "down 1 <- down 1 <- cell 2", "down 1 <- down 1 <- down 1 <- cell 2" },
            session.Stops.Select(Calls).ToArray());
    }

    [TestMethod]
    public async Task TheCallStack_ShowsACallAndTheLambdaOnItsLineAsOneEntry()
    {
        // `walk k` is called by a lambda that `walk` hands to List.map on the same line: two
        // methods to the runtime, and one line of one call to the reader.
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 5);
        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "type Tree = { Value: int; Kids: Tree list }",
                "let rec walk t =",
                "    if t.Kids.IsEmpty then",
                "        let v = t.Value",
                "        v",
                "    else t.Kids |> List.map (fun k -> walk k) |> List.sum",
                "let leaf = { Value = 1; Kids = [] }",
                "[ { Value = 0; Kids = [ { Value = 0; Kids = [ leaf ] } ] } ] |> List.map (fun t -> walk t)"),
            context, session));

        Assert.AreEqual("walk 5 <- walk 6 <- walk 6 <- cell 8", Calls(session.Stops.Single()));
    }

    [TestMethod]
    public async Task TheCallStack_OfADeepRecursion_ShowsTheInnermostCalls()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);
        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "let rec sum n =",
                "    if n = 0 then",
                "        let none = 0",
                "        none",
                "    else",
                "        n + sum (n - 1)",
                "sum 1000"),
            context, session));

        var frames = session.Stops.Single().Frames;
        Assert.AreEqual(100, frames.Count);
        Assert.IsTrue(frames.All(f => f.Name == "sum"));
        Assert.AreEqual(4, frames[0].Line);
    }

    [TestMethod]
    public async Task TheCallStack_NamesACallerThatIsWaitingOnTheLineALambdaStartsOn()
    {
        var helper = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync("let f x =\n    x + 1", helper, new FakeDebugSession()));

        async Task<string> CallsAtF(params string[] lines)
        {
            var session = new FakeDebugSession().SetBreakpoints(helper.CellId, 2);
            AssertNoError(await _kernel.DebugAsync(Cell(lines), new StubExecutionContext(), session));
            return Calls(session.Stops[0]);
        }

        Assert.AreEqual(
            "f 2 <- lambda 2 <- cell 1",
            await CallsAtF(
                "[ 1; 2 ] |> List.map (fun x ->",
                "    let y = f x",
                "    y)"));

        Assert.AreEqual(
            "f 2 <- lambda 4 <- lambda 3 <- run 2 <- cell 8",
            await CallsAtF(
                "let run () =",
                "    let all = [ 1 ] |> List.map (fun a ->",
                "        let each = [ a ] |> List.map (fun b ->",
                "            let c = f b",
                "            c)",
                "        each)",
                "    all",
                "run ()"));

        // The braces of a task hold code of their own; the line they open on is the function's.
        Assert.AreEqual(
            "f 2 <- work (task) 2 <- work 1 <- cell 5",
            await CallsAtF(
                "let work n = task {",
                "    let a = f n",
                "    return a",
                "}",
                "(work 1).Result"));

        // An arm written on one line is the function's own code.
        Assert.AreEqual(
            "f 2 <- count 2 <- count 3 <- cell 4",
            await CallsAtF(
                "let rec count = function",
                "    | 0 -> f 0",
                "    | n -> 1 + count (n - 1)",
                "count 1"));
    }

    [TestMethod]
    public async Task AStopHoldsTheCellsThread_NotTheCallers()
    {
        var definingContext = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            "let compute x =\n    let y = x * 2\n    y", definingContext, new FakeDebugSession()));

        using var stopped = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        var session = new FakeDebugSession().SetBreakpoints(definingContext.CellId, 3);
        session.OnStop = _ =>
        {
            stopped.Set();
            answered.Wait();
        };

        Task<IReadOnlyList<CellOutput>>? run = null;
        using var returned = new ManualResetEventSlim();
        var callerThread = 0;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            run = _kernel.DebugAsync("let total = compute 1\ntotal", new StubExecutionContext(), session);
            returned.Set();
        }) { IsBackground = true };
        caller.Start();

        try
        {
            Assert.IsTrue(stopped.Wait(Patience), "The cell never stopped in the function it calls.");
            Assert.IsTrue(returned.Wait(Patience), "The stop is holding the thread that started the run.");
        }
        finally
        {
            answered.Set();
        }

        var outputs = await run!.WaitAsync(Patience);
        AssertNoError(outputs);
        Assert.AreEqual("2", outputs[^1].Content);
        Assert.AreEqual(definingContext.CellId, session.Stops[0].Frames[0].CellId);
    }

    [TestMethod]
    public async Task ARunThatOutlivesItsKernel_LetsGoOfItsOwnLock_NotTheRestartedKernels()
    {
        using var stopped = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        session.OnStop = _ =>
        {
            stopped.Set();
            answered.Wait();
        };

        var run = Task.Run(() => _kernel.DebugAsync("let a = 1\nlet b = a + 1\nb", context, session));
        Assert.IsTrue(stopped.Wait(Patience));

        try
        {
            await _kernel.DisposeAsync().AsTask().WaitAsync(Patience);
            await _kernel.InitializeAsync();
        }
        finally
        {
            answered.Set();
        }

        // The run outlived its kernel. However it ends, letting go of what it held must not throw,
        // nor touch the lock the restarted kernel runs its cells under.
        try { await run.WaitAsync(Patience); } catch (Exception ex) when (ex is not TimeoutException) { }

        var outputs = await _kernel.ExecuteAsync("1 + 1", new StubExecutionContext());
        AssertNoError(outputs);
        Assert.AreEqual("2", outputs[^1].Content);

        var debugged = new StubExecutionContext();
        var again = new FakeDebugSession().SetBreakpoints(debugged.CellId, 2);
        AssertNoError(await _kernel.DebugAsync("let c = 1\nc + 1", debugged, again).WaitAsync(Patience));
        Assert.AreEqual(1, again.Stops.Count, "The restarted kernel stops at breakpoints of its own.");
    }

    [TestMethod]
    public async Task ADebuggedCell_LeavesTheSameStateBehindAsAnOrdinaryRun()
    {
        var plain = new FSharpKernel();
        await plain.InitializeAsync();
        var plainContext = new StubExecutionContext();
        const string cell = "let a = 2\nlet b = a * 21\nlet twice n = n * 2\nb";
        var expected = await plain.ExecuteAsync(cell, plainContext);
        var expectedNext = await plain.ExecuteAsync("twice b", new StubExecutionContext());
        await plain.DisposeAsync();

        var session = new FakeDebugSession(DebugResumeAction.StepOver, DebugResumeAction.StepOver, DebugResumeAction.StepOver);
        var context = new StubExecutionContext();
        session.SetBreakpoints(context.CellId, 1);

        var outputs = await _kernel.DebugAsync(cell, context, session);
        AssertNoError(outputs);
        CollectionAssert.AreEqual(expected.Select(o => o.Content).ToArray(), outputs.Select(o => o.Content).ToArray());

        // The next cell runs the ordinary way and sees what the debugged one declared, and nothing
        // the debugger added.
        var next = new StubExecutionContext();
        var nextOutputs = await _kernel.ExecuteAsync("twice b", next);
        AssertNoError(nextOutputs);
        Assert.AreEqual(expectedNext[^1].Content, nextOutputs[^1].Content);

        Assert.IsTrue(context.Variables.TryGet<int>("b", out var published));
        Assert.AreEqual(42, published);
        CollectionAssert.AreEquivalent(
            plainContext.Variables.GetAll().Select(v => v.Name).ToArray(),
            context.Variables.GetAll().Select(v => v.Name).ToArray(),
            "The debugged run publishes the same variables as an ordinary one.");

        // IntelliSense reads the cell as written, so later cells see the same names.
        var completions = await _kernel.GetCompletionsAsync("twi", 3);
        Assert.IsTrue(completions.Any(c => c.DisplayText == "twice"));
        var diagnostics = await _kernel.GetDiagnosticsAsync("twice b + a");
        Assert.AreEqual(0, diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error));
        var hover = await _kernel.GetHoverInfoAsync("twice", 1);
        Assert.IsNotNull(hover);
        StringAssert.DoesNotMatch(hover!.Content, new System.Text.RegularExpressions.Regex("__verso"));
    }

    [TestMethod]
    public async Task WithDebuggingOffAgain_AFunctionCompiledForDebugging_RunsStraightThrough()
    {
        var modelContext = new StubExecutionContext();
        var first = new FakeDebugSession().SetBreakpoints(modelContext.CellId, 2);
        await _kernel.DebugAsync("let add a b =\n    let sum = a + b\n    sum\nadd 1 2", modelContext, first);
        Assert.AreEqual(1, first.Stops.Count);

        var outputs = await _kernel.ExecuteAsync("add 20 22", new StubExecutionContext());

        AssertNoError(outputs);
        Assert.AreEqual("42", outputs[^1].Content);
        Assert.AreEqual(1, first.Stops.Count, "The session of a run that has ended must not hear from later runs.");
        Assert.IsFalse(FSharpCellProbes.Armed, "No check is active once no run is being debugged.");
    }

    [TestMethod]
    public async Task ABreakpointOnALineWithNoStatement_TakesTheNextStatementBelow()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);

        await _kernel.DebugAsync("let a = 1\n\n// nothing to stop at here\nlet b = a + 1\nb", context, session);

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(4, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task ABreakpointInsideAStatementSpanningLines_TakesThatStatement()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);

        // Line 4 continues the pipeline that starts on line 3, which is the statement that stops.
        await _kernel.DebugAsync("let a = 1\nlet b =\n    [ 1 .. 5 ]\n    |> List.map (fun n -> n + a)\nb.Length", context, session);

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task AddingABreakpointWhileStopped_TakesEffectInTheSameRun()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 1);
        session.OnStop = stop =>
        {
            if (stop.Frames[0].Line == 1)
                session.SetBreakpoints(context.CellId, 3);
        };

        await _kernel.DebugAsync("let a = 1\nlet b = 2\nlet c = a + b\nc", context, session);

        CollectionAssert.AreEqual(new[] { 1, 3 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
    }

    [TestMethod]
    public async Task CancellingAStoppedCell_EndsIt_AndKeepsNothingItDeclared()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync("let declared = 1\nlet b = 2\nprintfn \"ran on\"", context, session));

        // The kernel is still usable, the cell did not get past its stop, and F# Interactive kept
        // nothing a cancelled cell declared.
        var outputs = await _kernel.ExecuteAsync("1 + 1", new StubExecutionContext());
        Assert.AreEqual("2", outputs[^1].Content);
        Assert.IsFalse(context.WrittenOutputs.Concat(context.UpdatedOutputs.Select(u => u.Output)).Any(o => o.Content.Contains("ran on")));
        var after = await _kernel.ExecuteAsync("declared", new StubExecutionContext());
        Assert.IsTrue(after[^1].IsError);
        Assert.IsFalse(FSharpCellProbes.Armed);
    }

    [TestMethod]
    public async Task CancellingACellThatSwallowsTheFirstCancel_EndsItAtItsNextLine()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);
        session.OnStop = _ => cts.Cancel();

        // The cell catches whatever ends its stop and goes round again.
        var run = _kernel.DebugAsync(
            Cell(
                "let mutable rounds = 0",
                "while rounds < 1000000 do",
                "    try",
                "        rounds <- rounds + 1",
                "    with _ -> ()",
                "    printfn \"round %d\" rounds",
                "rounds"),
            context, session);

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run.WaitAsync(Patience));
        Assert.AreEqual(1, session.Stops.Count, "One stop, and then the cell was ended at the next line it reached.");
        Assert.IsFalse(context.WrittenOutputs.Concat(context.UpdatedOutputs.Select(u => u.Output)).Any(o => o.Content.Contains("round")));
    }

    [TestMethod]
    public async Task SteppingOverTheLastLineOfAFunction_ReturnsToTheCaller_PastASecondCallOnTheSameLine()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession(DebugResumeAction.StepOver, DebugResumeAction.Continue)
            .SetBreakpoints(context.CellId, 3);
        session.OnStop = _ => session.SetBreakpoints(context.CellId);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let first x =",
                "    let r = x + 1",
                "    r",
                "let second x =",
                "    let s = x * 2",
                "    s",
                "let total = first 1 + second 2",
                "total"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("6", outputs[^1].Content);

        // `second` is entered after `first` returns, so it is a newer call than the one stepped
        // over and is passed: the step lands on the caller's next line.
        CollectionAssert.AreEqual(new[] { 3, 8 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
    }

    [TestMethod]
    public async Task ABreakpointInsideAProperty_TakesTheNextStatementBelow()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "type Box(v: int) =",
                "    member _.Doubled =",
                "        v * 2",
                "let b = Box(4)",
                "b.Doubled"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("8", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(4, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task CancellingARunningCell_EndsItAtItsNextLine_WhileDebugging()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };

        // Never stops and never ends by itself. It says so once it is running its own code, which
        // is past the point where the cell is prepared.
        var run = _kernel.DebugAsync(
            "Variables.Set(\"running\", true)\nlet mutable spins = 0L\nwhile true do\n    spins <- spins + 1L",
            context, new FakeDebugSession());

        await WaitUntil(() => context.Variables.TryGet<bool>("running", out var running) && running);
        Assert.IsFalse(run.IsCompleted);
        cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run.WaitAsync(Patience));
        Assert.IsFalse(FSharpCellProbes.Armed);
    }

    [TestMethod]
    public async Task CancellingACell_ThrowsNothingIntoCodeAnotherThreadIsRunning()
    {
        var defining = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            "let work x =\n    let y = x + 1\n    y", defining, new FakeDebugSession()));

        var id = Guid.NewGuid().ToString("N");
        var stopKey = "stop-" + id;
        var failedKey = "failed-" + id;
        var startedKey = "started-" + id;
        var doneKey = "done-" + id;

        // A thread an earlier cell left running, calling a function that was compiled with checks.
        // Nothing catches what is thrown on a thread like this one, and the process ends when
        // something is. Here it is caught, so the test can say what it was.
        AssertNoError(await _kernel.ExecuteAsync(
            Cell(
                "let loop () =",
                "    try",
                "        try",
                "            while isNull (System.AppDomain.CurrentDomain.GetData \"" + stopKey + "\") do",
                "                work 1 |> ignore",
                "        with ex -> System.AppDomain.CurrentDomain.SetData(\"" + failedKey + "\", ex)",
                "    finally",
                "        System.AppDomain.CurrentDomain.SetData(\"" + doneKey + "\", box true)",
                "let worker = System.Threading.Thread(System.Threading.ThreadStart loop)",
                "worker.IsBackground <- true",
                "worker.Start()"),
            new StubExecutionContext()));

        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };

        // The cell is cancelled while it is inside a library call, where nothing can end it. Until
        // it comes back, the run is cancelled and still open, and the other thread keeps calling.
        var run = _kernel.DebugAsync(
            Cell(
                "System.AppDomain.CurrentDomain.SetData(\"" + startedKey + "\", box true)",
                "System.Threading.Thread.Sleep 1500",
                "1 + 1"),
            context, new FakeDebugSession());

        try
        {
            await WaitUntil(() => AppDomain.CurrentDomain.GetData(startedKey) is not null);
            cts.Cancel();
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run.WaitAsync(Patience));
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(stopKey, true);
        }

        await WaitUntil(() => AppDomain.CurrentDomain.GetData(doneKey) is not null);
        Assert.IsNull(
            AppDomain.CurrentDomain.GetData(failedKey),
            "Cancelling the cell threw into a thread that was not running it.");
    }

    [TestMethod]
    public async Task AStop_DoesNotWaitForAWriteThatIsWaitingForTheStop()
    {
        var thing = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "type Thing() =",
                "    override _.ToString() =",
                "        let text = \"thing\"",
                "        text"),
            thing, new FakeDebugSession()));

        // One thread writes a value whose ToString stops, which it reaches with the console held.
        // The cell's own thread stops in a loop meanwhile, and each stop reads the console.
        var context = new StubExecutionContext();
        var writerStopped = "writer-stopped-" + Guid.NewGuid().ToString("N");
        var session = new FakeDebugSession()
            .SetBreakpoints(thing.CellId, 4)
            .SetBreakpoints(context.CellId, 11);
        session.OnStop = stop =>
        {
            if (stop.Frames[0].CellId == thing.CellId)
                AppDomain.CurrentDomain.SetData(writerStopped, true);
        };

        var run = _kernel.DebugAsync(
            Cell(
                "let writing = ref true",
                "let write () =",
                "    while writing.Value do",
                "        System.Console.Out.WriteLine(box (Thing()))",
                "let writer = System.Threading.Thread(System.Threading.ThreadStart write)",
                "writer.IsBackground <- true",
                "writer.Start()",
                "while isNull (System.AppDomain.CurrentDomain.GetData \"" + writerStopped + "\") do",
                "    System.Threading.Thread.Sleep 1",
                "for round in 1 .. 10 do",
                "    System.Threading.Thread.Sleep 5",
                "writing.Value <- false",
                "writer.Join()"),
            context, session);

        AssertNoError(await run.WaitAsync(Patience));
        Assert.AreEqual(10, session.Stops.Count(s => s.Frames[0].CellId == context.CellId));
    }

    [TestMethod]
    public async Task CancellingARunningCell_WithDebuggingOff_LetsItRunOn_AsBefore()
    {
        // What an ordinary run does, so the guide can say what debugging adds: F# Interactive does
        // not stop a cell's code part way through.
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };

        var started = DateTime.UtcNow;
        var run = _kernel.ExecuteAsync(
            "let until = System.DateTime.UtcNow.AddMilliseconds 1500.0\nlet mutable spins = 0L\nwhile System.DateTime.UtcNow < until do\n    spins <- spins + 1L\nspins > 0L",
            context);
        await Task.Delay(200);
        cts.Cancel();

        var outputs = await run.WaitAsync(Patience);
        Assert.IsTrue(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(1400), "The loop ran to its end.");
        Assert.AreEqual("True", outputs[^1].Content);
    }

    [TestMethod]
    public async Task RestartingTheKernelWhileStopped_EndsTheCell_AndTheNewKernelRuns()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "fsharp";
        scaffold.RegisterKernel(_kernel);

        var cell = scaffold.AddCell(source: "let first = 1\nlet second = first + 1\nprintfn \"ran on\"\nsecond");
        Assert.IsTrue(scaffold.CanDebugCell(cell.Id));
        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 2 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);
        Assert.AreEqual(2, scaffold.Debugger.CurrentStop!.Frames[0].Line);
        Assert.AreEqual("1", scaffold.Debugger.CurrentStop.Frames[0].Variables.Single(v => v.Name == "first").Value);

        await scaffold.RestartKernelAsync().WaitAsync(Patience);
        var result = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Cancelled, result.Status);
        Assert.IsNull(scaffold.Debugger.CurrentStop, "No stop is left behind.");
        Assert.IsFalse(cell.Outputs.Any(o => o.Content.Contains("ran on")));
        Assert.IsFalse(FSharpCellProbes.Armed);

        // And a cell run on the kernel that came back can stop, and run on.
        var next = scaffold.AddCell(source: "let a = 1\nlet b = a + 1\nb");
        scaffold.Debugger.SetBreakpoints(next.Id, new[] { 2 });
        var nextRun = Task.Run(() => scaffold.ExecuteCellAsync(next.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);
        Assert.AreEqual(next.Id, scaffold.Debugger.CurrentStop!.Frames[0].CellId);

        scaffold.Debugger.Resume(DebugResumeAction.Continue);
        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, (await nextRun.WaitAsync(Patience)).Status);
        Assert.AreEqual("2", next.Outputs[^1].Content);
    }

    [TestMethod]
    public async Task TurningDebuggingOffWhileStopped_LetsTheCellRunToItsEnd()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "fsharp";
        scaffold.RegisterKernel(_kernel);

        var cell = scaffold.AddCell(source: "let mutable n = 0\nfor i in 1 .. 3 do\n    n <- n + i\nn");
        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 3 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        scaffold.Debugger.Enabled = false;
        var result = await running.WaitAsync(Patience);

        Assert.AreEqual(ExecutionResult.ExecutionStatus.Success, result.Status);
        Assert.AreEqual("6", cell.Outputs[^1].Content, "The loop ran on past the breakpoint it would have stopped at twice more.");
        Assert.IsNull(scaffold.Debugger.CurrentStop);
    }

    [TestMethod]
    public async Task RestartingTheKernel_EndsACellThatSwallowsTheCancel_AndLeavesNoStopBehind()
    {
        await using var scaffold = new Verso.Scaffold();
        scaffold.DefaultKernelId = "fsharp";
        scaffold.RegisterKernel(_kernel);

        // The cell catches whatever ends its stop and goes round again, to the same breakpoint.
        var cell = scaffold.AddCell(source:
            "for i in 0 .. 2 do\n    try\n        let x = i\n        printfn \"%d\" x\n    with _ -> ()");
        scaffold.Debugger.Enabled = true;
        scaffold.Debugger.SetBreakpoints(cell.Id, new[] { 3 });

        var running = Task.Run(() => scaffold.ExecuteCellAsync(cell.Id));
        await WaitUntil(() => scaffold.Debugger.CurrentStop is not null);

        await scaffold.RestartKernelAsync().WaitAsync(Patience);
        await running.WaitAsync(Patience);

        Assert.IsNull(scaffold.Debugger.CurrentStop);
        Assert.IsFalse(FSharpCellProbes.Armed);
    }

    [TestMethod]
    public async Task ACellThatDoesNotCompile_ReportsTheSameErrorAsAnOrdinaryRun()
    {
        const string broken = "let a = 1\nlet b = a +\n";

        var expected = await _kernel.ExecuteAsync(broken, new StubExecutionContext());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 1);
        var outputs = await _kernel.DebugAsync(broken, context, session);

        Assert.AreEqual(0, session.Stops.Count);
        Assert.IsTrue(outputs[0].IsError);
        Assert.AreEqual(expected[0].Content, outputs[0].Content);
        Assert.AreEqual(0, context.WrittenOutputs.Count, "A cell that fails to compile needs no note about debugging.");
    }

    [TestMethod]
    public async Task ARuntimeError_ReportsTheSameErrorAsAnOrdinaryRun()
    {
        const string failing = "let boom () : int =\n    let x = 1\n    failwithf \"bang %d\" x\nboom ()";

        var expected = await _kernel.ExecuteAsync(failing, new StubExecutionContext());

        var context = new StubExecutionContext();
        var outputs = await _kernel.DebugAsync(failing, context, new FakeDebugSession());

        Assert.IsNotNull(_kernel.LastPreparedText, "The cell was prepared.");
        Assert.IsTrue(outputs[^1].IsError);
        Assert.AreEqual(expected[^1].Content, outputs[^1].Content);
        Assert.AreEqual(expected[^1].ErrorName, outputs[^1].ErrorName);

        // The lines in the stack trace are the cell's own, not the prepared text's. (The call to
        // failwithf is a tail call, so the function's own frame is gone in both runs.)
        StringAssert.Contains(expected[^1].ErrorStackTrace, "input.fsx:line 4");
        StringAssert.Contains(outputs[^1].ErrorStackTrace, "input.fsx:line 4");
        Assert.AreEqual(LinesIn(expected[^1].ErrorStackTrace), LinesIn(outputs[^1].ErrorStackTrace));
        Assert.AreEqual(0, context.WrittenOutputs.Count(o => o.Content.StartsWith("This cell", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AnErrorFSharpInteractiveRaisesOnlyWhenItRuns_IsTheSameAsAnOrdinaryRun_WithNoNote()
    {
        // F# Interactive gives a last line's value a type only as it evaluates, so a value it
        // cannot type passes the checks made before the run and fails in the run itself.
        const string cell = "let boom () =\n    let x = 1\n    failwithf \"bang %d\" x\nboom ()";

        var expected = await _kernel.ExecuteAsync(cell, new StubExecutionContext());
        Assert.IsTrue(expected[^1].IsError);

        var context = new StubExecutionContext();
        var outputs = await _kernel.DebugAsync(cell, context, new FakeDebugSession());

        CollectionAssert.AreEqual(expected.Select(o => o.Content).ToArray(), outputs.Select(o => o.Content).ToArray());
        Assert.AreEqual(0, context.WrittenOutputs.Count(o => o.Content == Strings.Debug_FSharp_CellNotPausable),
            "The cell's own error says why it did not run.");
    }

    [TestMethod]
    public async Task APreparedTextThatReadsDifferently_IsNotRun()
    {
        // Compiles, draws the same warnings, and would print 43 rather than 42. Only the
        // comparison of the two syntax trees can tell.
        _kernel.PreparedTextOverride = text => text.Replace("x + 1", "x + 2");

        var context = new StubExecutionContext();
        var outputs = await _kernel.DebugAsync("let f x =\n    let y = x + 1\n    y\nf 41", context, new FakeDebugSession());

        AssertNoError(outputs);
        Assert.AreEqual("42", outputs[^1].Content);
        Assert.AreEqual(Strings.Debug_FSharp_CellNotPausable, context.WrittenOutputs[0].Content);
        StringAssert.Contains(_kernel.LastPreparationProblem, "reads differently");
    }

    [TestMethod]
    public async Task ShowingASequenceThatHasNotRunYet_DoesNotRunIt()
    {
        // The sequence prints as it is read. A debugger that read it to show a value would print
        // too early, and run the cell's own code where it should not.
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 6);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let pending = seq {",
                "    printfn \"reading\"",
                "    yield 1",
                "    yield 2 }",
                "let filtered = pending |> Seq.filter (fun n -> n > 0)",
                "let total = Seq.sum filtered",
                "total"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("3", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count);
        StringAssert.StartsWith(Variable(session.Stops[0], "pending").Value, "{");
        StringAssert.StartsWith(Variable(session.Stops[0], "filtered").Value, "{");
        // Once, with the line ending of the machine the cell ran on.
        Assert.AreEqual(
            "reading" + Environment.NewLine,
            outputs.First(o => o.MimeType == "text/plain" && !o.IsError).Content);
    }

    [TestMethod]
    public async Task ShowingAValue_DoesNotStopInsideTheCodeThatFormatsIt()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4, 7);

        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "type Money(amount: decimal) =",
                "    member _.Amount = amount",
                "    override this.ToString() =",
                "        let text = amount.ToString(\"0.00\")",
                "        text + \" EUR\"",
                "let price = Money(12.5m)",
                "let copy = price",
                "copy.Amount"),
            context, session));

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(7, session.Stops[0].Frames[0].Line);
        Assert.AreEqual("12.50 EUR", Variable(session.Stops[0], "price").Value);
    }

    [TestMethod]
    public async Task ACellThatOnlyDeclares_RunsWithoutANoteAboutDebugging()
    {
        foreach (var cell in new[]
                 {
                     "open System.Text",
                     "type Point = { X: int; Y: int }",
                     "// nothing to run here",
                     "type Shape =\n    | Circle of float\n    | Square of float",
                 })
        {
            var context = new StubExecutionContext();
            var session = new FakeDebugSession().SetBreakpoints(context.CellId, 1);

            AssertNoError(await _kernel.DebugAsync(cell, context, session));

            Assert.AreEqual(0, session.Stops.Count, cell);
            Assert.AreEqual(0, context.WrittenOutputs.Count,
                $"A cell with no line to stop on has nothing to say about debugging: {cell}");
        }

        var outputs = await _kernel.ExecuteAsync("{ X = 1; Y = 2 }.Y", new StubExecutionContext());
        AssertNoError(outputs);
        Assert.AreEqual("2", outputs[^1].Content);
    }

    [TestMethod]
    public async Task ACellWithALoadOrReference_SaysSoAndRunsNormally()
    {
        var directory = Path.Combine(Path.GetTempPath(), "verso-fsharp-debug-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var script = Path.Combine(directory, "helpers.fsx");
            File.WriteAllText(script, "module Helpers\nlet triple x =\n    x * 3\n");
            var assembly = typeof(FSharpKernelDebugTests).Assembly.Location;

            // A function from a prepared cell, so a cell that cannot be prepared still has
            // somewhere to stop.
            var defining = new StubExecutionContext();
            AssertNoError(await _kernel.DebugAsync("let check x =\n    let y = x + 1\n    y", defining, new FakeDebugSession()));

            foreach (var cell in new[]
                     {
                         $"#load @\"{script}\"\nlet a = Helpers.triple 2\ncheck a",
                         $"#r @\"{assembly}\"\nlet b = 2\ncheck b",
                         $"#I @\"{directory}\"\nlet c = 3\ncheck c",
                         "#i \"nuget: https://example.invalid/v3/index.json\"\nlet d = 4\ncheck d",
                     })
            {
                var context = new StubExecutionContext();
                var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2, 3).SetBreakpoints(defining.CellId, 3);

                var outputs = await _kernel.DebugAsync(cell, context, session);

                AssertNoError(outputs);
                Assert.AreEqual(Strings.Debug_FSharp_CellLoadsCode, context.WrittenOutputs[0].Content, cell);
                Assert.IsFalse(session.Stops.Any(s => s.Frames[0].CellId == context.CellId), "The cell itself is not prepared: " + cell);
                Assert.AreEqual(1, session.Stops.Count(s => s.Frames[0].CellId == defining.CellId),
                    "A function from a prepared cell still stops it: " + cell);
            }

            // A cell that only loads, with nothing of its own to stop at, has nothing to say.
            var quiet = new StubExecutionContext();
            AssertNoError(await _kernel.DebugAsync($"#r @\"{assembly}\"\nopen System", quiet, new FakeDebugSession()));
            Assert.AreEqual(0, quiet.WrittenOutputs.Count(o => o.Content == Strings.Debug_FSharp_CellLoadsCode));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task ACellTheRewriterCannotPrepare_SaysSoAndRunsNormally()
    {
        // No real cell is known to fail the checks, so the test breaks the prepared text itself.
        _kernel.PreparedTextOverride = text => text.Replace("let __verso_f =", "let __verso_g =");

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        var outputs = await _kernel.DebugAsync("let f x =\n    let y = x + 1\n    y\nf 41", context, session);

        AssertNoError(outputs);
        Assert.AreEqual(Strings.Debug_FSharp_CellNotPausable, context.WrittenOutputs[0].Content);
        Assert.AreEqual("42", outputs[^1].Content);
        Assert.AreEqual(0, session.Stops.Count);
        Assert.IsNotNull(_kernel.LastPreparationProblem);
    }

    [TestMethod]
    public async Task WhenVariablesCannotBeRead_TheCellSaysSo()
    {
        // As if reading a variable broke the build: only text that reads none passes.
        _kernel.PreparedTextOverride = text => text.Contains("Operators.box", StringComparison.Ordinal)
            ? text.Replace("let __verso_f =", "let __verso_g =") + "\nlet broken: int = \"\""
            : text;

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);
        var outputs = await _kernel.DebugAsync("let f x =\n    let y = x + 1\n    y\nf 41", context, session);

        AssertNoError(outputs);
        Assert.AreEqual(Strings.Debug_FSharp_NoVariables, context.WrittenOutputs[0].Content);
        Assert.AreEqual(1, session.Stops.Count, "Stops still happen.");
        Assert.AreEqual(0, session.Stops[0].Frames[0].Variables.Count);
        Assert.AreEqual("42", outputs[^1].Content);
    }

    [TestMethod]
    public async Task WhatACellPrinted_IsInTheCellWhileItIsStopped()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2, 4);
        var shownAtStops = new List<string>();
        session.OnStop = _ => shownAtStops.Add(context.UpdatedOutputs.LastOrDefault().Output?.Content ?? "");

        var outputs = await _kernel.DebugAsync(
            "printf \"loaded;\"\nlet b = 2\nprintf \"half;\"\nprintf \"done\"",
            context, session);

        AssertNoError(outputs);
        CollectionAssert.AreEqual(new[] { "loaded;", "loaded;half;" }, shownAtStops);

        // One block that grew. It ends up holding what an ordinary run leaves, and the text is
        // written nowhere else, so the cell does not show it twice.
        Assert.AreEqual(1, context.UpdatedOutputs.Select(u => u.OutputBlockId).Distinct().Count());
        Assert.AreEqual("loaded;half;done", outputs.Single().Content);
        Assert.AreSame(outputs.Single(), context.UpdatedOutputs[^1].Output);
        Assert.AreEqual(0, context.WrittenOutputs.Count);
    }

    [TestMethod]
    public async Task WhatACellPrinted_InAFunctionAnEarlierCellDefined_IsShownAtTheStop()
    {
        var defining = new StubExecutionContext();
        await _kernel.DebugAsync("let shout x =\n    printf \"shouting;\"\n    eprintf \"warned;\"\n    x", defining, new FakeDebugSession());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(defining.CellId, 4);
        var shown = new List<string>();
        session.OnStop = _ => shown.AddRange(context.UpdatedOutputs.Select(u => u.OutputBlockId + "=" + u.Output.Content));

        AssertNoError(await _kernel.DebugAsync("printf \"before;\"\nshout 1", context, session));

        CollectionAssert.AreEquivalent(new[] { "fsharp-stdout=before;shouting;", "fsharp-stderr=warned;" }, shown);
    }

    [TestMethod]
    public async Task ACellThatNeverStops_WritesWhatItPrintedOnce_AsAnOrdinaryRunDoes()
    {
        var plain = new StubExecutionContext();
        var expected = await _kernel.ExecuteAsync("printf \"out\"\neprintf \"err\"", plain);

        var context = new StubExecutionContext();
        var outputs = await _kernel.DebugAsync("printf \"out\"\neprintf \"err\"", context, new FakeDebugSession());

        AssertNoError(outputs);
        CollectionAssert.AreEqual(new[] { "out", "err" }, outputs.Select(o => o.Content).ToArray());
        CollectionAssert.AreEqual(expected.Select(o => (o.MimeType, o.Content, o.IsError)).ToArray(),
            outputs.Select(o => (o.MimeType, o.Content, o.IsError)).ToArray());
        CollectionAssert.AreEqual(outputs.ToArray(), context.WrittenOutputs);
        Assert.AreEqual(0, context.UpdatedOutputs.Count);
    }

    [TestMethod]
    public async Task StoppingACell_KeepsWhatItPrintedBeforeTheStop()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync("printf \"loaded\"\nlet b = 2\nprintf \"never\"", context, session));

        Assert.AreEqual("loaded", context.UpdatedOutputs.Single().Output.Content);
    }

    [TestMethod]
    public async Task StoppingACellThatNeverStopped_KeepsWhatItPrinted()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var run = _kernel.DebugAsync(
            Cell(
                "printf \"out;\"",
                "eprintf \"err;\"",
                "Variables.Set(\"printed\", true)",
                "while true do",
                "    System.Threading.Thread.Sleep 1"),
            context, new FakeDebugSession());

        await WaitUntil(() => context.Variables.TryGet<bool>("printed", out var printed) && printed);
        cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run.WaitAsync(Patience));

        CollectionAssert.AreEqual(
            new[] { "out;", "err;" }, context.UpdatedOutputs.Select(u => u.Output.Content).ToArray());
        Assert.AreEqual(0, context.WrittenOutputs.Count);
    }

    [TestMethod]
    public async Task StoppingACellThatRanOnFromABreakpoint_KeepsWhatItPrintedSince()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        var run = _kernel.DebugAsync(
            Cell(
                "printf \"before;\"",
                "let a = 1",
                "printf \"after;\"",
                "Variables.Set(\"printed\", true)",
                "while true do",
                "    System.Threading.Thread.Sleep 1"),
            context, session);

        await WaitUntil(() => context.Variables.TryGet<bool>("printed", out var printed) && printed);
        cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => run.WaitAsync(Patience));

        // The block shown at the breakpoint grew; the text is not in the cell a second time.
        CollectionAssert.AreEqual(
            new[] { "before;", "before;after;" }, context.UpdatedOutputs.Select(u => u.Output.Content).ToArray());
        Assert.AreEqual(1, context.UpdatedOutputs.Select(u => u.OutputBlockId).Distinct().Count());
        Assert.AreEqual(0, context.WrittenOutputs.Count);
    }

    [TestMethod]
    public async Task StoppingAStoppedCell_KeepsWhatItPrintsAsItEnds()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync(
                Cell(
                    "printf \"before;\"",
                    "try",
                    "    let a = 1",
                    "    printf \"never;\"",
                    "finally printf \"tidied;\""),
                context, session));

        Assert.AreEqual("before;tidied;", context.UpdatedOutputs[^1].Output.Content);
    }

    [TestMethod]
    public async Task StoppingARerunOfACell_LeavesItsBreakpointsWorking()
    {
        const string defining = "let compute x =\n    let y = x * 2\n    y\nlet first = compute 1";
        var cellId = Guid.NewGuid();
        AssertNoError(await _kernel.DebugAsync(
            defining, new StubExecutionContext { CellId = cellId }, new FakeDebugSession()));

        // The cell is run again and the user stops it part way. Nothing that run declared is kept,
        // so compute is still the function the first run left behind.
        using var cts = new CancellationTokenSource();
        var rerun = new FakeDebugSession().SetBreakpoints(cellId, 3);
        rerun.OnStop = _ => cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync(
                defining, new StubExecutionContext { CellId = cellId, CancellationToken = cts.Token }, rerun));

        var session = new FakeDebugSession().SetBreakpoints(cellId, 3);
        var outputs = await _kernel.DebugAsync("compute 5", new StubExecutionContext(), session);

        AssertNoError(outputs);
        Assert.AreEqual("10", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count, "The function in use still answers to its cell's breakpoints.");
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task AStoppedRerunOfEditedText_DoesNotStopInTheOlderCode()
    {
        const string original = "let compute x =\n    let y = x * 2\n    y\nlet first = compute 1";
        const string edited = "// a line added above\n" + original;
        var cellId = Guid.NewGuid();
        AssertNoError(await _kernel.DebugAsync(
            original, new StubExecutionContext { CellId = cellId }, new FakeDebugSession()));

        using var cts = new CancellationTokenSource();
        var rerun = new FakeDebugSession().SetBreakpoints(cellId, 4);
        rerun.OnStop = _ => cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync(
                edited, new StubExecutionContext { CellId = cellId, CancellationToken = cts.Token }, rerun));

        // The function in use is the one compiled from the older text, where line 4 is a different
        // statement. The lines on screen belong to the edited text, so the older code stays quiet.
        var session = new FakeDebugSession().SetBreakpoints(cellId, 4);
        var outputs = await _kernel.DebugAsync("compute 5", new StubExecutionContext(), session);

        AssertNoError(outputs);
        Assert.AreEqual("10", outputs[^1].Content);
        Assert.AreEqual(0, session.Stops.Count);
    }

    [TestMethod]
    public async Task TwoThreadsReachABreakpoint_OneStopsAtATime()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);
        var stoppedAtOnce = 0;
        var mostAtOnce = 0;
        session.OnStop = _ =>
        {
            var now = Interlocked.Increment(ref stoppedAtOnce);
            mostAtOnce = Math.Max(mostAtOnce, now);
            Thread.Sleep(50);
            Interlocked.Decrement(ref stoppedAtOnce);
        };

        var outputs = await _kernel.DebugAsync(
            Cell(
                "let work (i: int) =",
                "    System.Threading.Thread.Sleep 10",
                "    i * 2",
                "[| 1 .. 4 |] |> Array.Parallel.map work |> Array.sum"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("20", outputs[^1].Content);
        Assert.AreEqual(4, session.Stops.Count);
        Assert.AreEqual(1, mostAtOnce, "Only one stop is shown at a time.");
    }

    [TestMethod]
    public async Task TwoFSharpKernels_DoNotStopEachOthersCells()
    {
        var other = new FSharpKernel();
        await other.InitializeAsync();
        try
        {
            var definedHere = new StubExecutionContext();
            AssertNoError(await _kernel.DebugAsync("let here x =\n    let y = x + 1\n    y", definedHere, new FakeDebugSession()));
            var definedThere = new StubExecutionContext();
            AssertNoError(await other.DebugAsync("let there x =\n    let y = x + 2\n    y", definedThere, new FakeDebugSession()));

            // While this kernel debugs a cell, the other runs one of its prepared functions the
            // ordinary way. The checks are active in the process, but the other kernel's are not asked.
            using var stopped = new ManualResetEventSlim();
            using var answered = new ManualResetEventSlim();
            var session = new FakeDebugSession()
                .SetBreakpoints(definedHere.CellId, 3)
                .SetBreakpoints(definedThere.CellId, 3);
            session.OnStop = _ =>
            {
                stopped.Set();
                answered.Wait();
            };

            var run = Task.Run(() => _kernel.DebugAsync("here 1", new StubExecutionContext(), session));
            Assert.IsTrue(stopped.Wait(Patience));
            try
            {
                Assert.IsTrue(FSharpCellProbes.Armed);
                var outputs = await other.ExecuteAsync("there 1", new StubExecutionContext()).WaitAsync(Patience);
                AssertNoError(outputs);
                Assert.AreEqual("3", outputs[^1].Content);
            }
            finally
            {
                answered.Set();
            }

            AssertNoError(await run.WaitAsync(Patience));
            Assert.AreEqual(1, session.Stops.Count);
            Assert.AreEqual(definedHere.CellId, session.Stops[0].Frames[0].CellId);
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task TwoFSharpKernels_DebuggingAtOnce_EachStopsOnlyInItsOwnCells()
    {
        var other = new FSharpKernel();
        await other.InitializeAsync();
        try
        {
            var definedHere = new StubExecutionContext();
            AssertNoError(await _kernel.DebugAsync("let here x =\n    let y = x + 1\n    y", definedHere, new FakeDebugSession()));
            var definedThere = new StubExecutionContext();
            AssertNoError(await other.DebugAsync("let there x =\n    let y = x + 2\n    y", definedThere, new FakeDebugSession()));

            // Each session holds a breakpoint in both kernels' functions, as a host showing both
            // notebooks might. Each kernel must report only its own.
            using var hereStopped = new ManualResetEventSlim();
            using var thereStopped = new ManualResetEventSlim();
            using var answered = new ManualResetEventSlim();
            var hereSession = new FakeDebugSession()
                .SetBreakpoints(definedHere.CellId, 3)
                .SetBreakpoints(definedThere.CellId, 3);
            hereSession.OnStop = _ => { hereStopped.Set(); answered.Wait(); };
            var thereSession = new FakeDebugSession()
                .SetBreakpoints(definedHere.CellId, 3)
                .SetBreakpoints(definedThere.CellId, 3);
            thereSession.OnStop = _ => { thereStopped.Set(); answered.Wait(); };

            var hereRun = Task.Run(() => _kernel.DebugAsync("here 1 + here 2", new StubExecutionContext(), hereSession));
            var thereRun = Task.Run(() => other.DebugAsync("there 1 + there 2", new StubExecutionContext(), thereSession));
            try
            {
                Assert.IsTrue(hereStopped.Wait(Patience));
                Assert.IsTrue(thereStopped.Wait(Patience), "Both kernels are stopped at the same moment.");
            }
            finally
            {
                answered.Set();
            }

            var hereOutputs = await hereRun.WaitAsync(Patience);
            var thereOutputs = await thereRun.WaitAsync(Patience);
            Assert.AreEqual("5", hereOutputs[^1].Content);
            Assert.AreEqual("7", thereOutputs[^1].Content);
            Assert.AreEqual(2, hereSession.Stops.Count);
            Assert.AreEqual(2, thereSession.Stops.Count);
            Assert.IsTrue(hereSession.Stops.All(s => s.Frames[0].CellId == definedHere.CellId));
            Assert.IsTrue(thereSession.Stops.All(s => s.Frames[0].CellId == definedThere.CellId));
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ACellRunInGroupsByADirective_IsRefused_AndRunsItsSideEffectsOnce()
    {
        // F# Interactive runs the declarations before a directive such as #time as a group of
        // their own. A cell like this cannot be prepared and run as one, so it is run as written.
        const string cell = "runs <- runs + 1\nprintfn \"side effect %d\" runs\n#time \"off\"\nlet boom () = failwith \"x\"\nboom ()";

        var plain = new FSharpKernel();
        await plain.InitializeAsync();
        await plain.ExecuteAsync("let mutable runs = 0", new StubExecutionContext());
        var expected = await plain.ExecuteAsync(cell, new StubExecutionContext());
        var expectedRuns = await plain.ExecuteAsync("runs", new StubExecutionContext());
        await plain.DisposeAsync();

        await _kernel.ExecuteAsync("let mutable runs = 0", new StubExecutionContext());
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        var outputs = await _kernel.DebugAsync(cell, context, session);
        var runs = await _kernel.ExecuteAsync("runs", new StubExecutionContext());

        CollectionAssert.AreEqual(
            expected.Select(o => o.Content).ToArray(),
            outputs.Select(o => o.Content).ToArray(),
            string.Join(" | ", outputs.Select(o => o.Content)));
        Assert.AreEqual(expectedRuns[^1].Content, runs[^1].Content, "The side effect happened once.");
        Assert.AreEqual(Strings.Debug_FSharp_CellNotPausable, context.WrittenOutputs[0].Content);
    }

    [TestMethod]
    public async Task ItAfterADirectiveGroup_IsTheSameAsAnOrdinaryRun()
    {
        var plain = new FSharpKernel();
        await plain.InitializeAsync();
        await plain.ExecuteAsync("42", new StubExecutionContext());
        var expectedCell = await plain.ExecuteAsync("43\n#time \"off\"\nlet z = 1", new StubExecutionContext());
        var expectedIt = await plain.ExecuteAsync("it", new StubExecutionContext());
        await plain.DisposeAsync();

        await _kernel.DebugAsync("42", new StubExecutionContext(), new FakeDebugSession());
        var cellOutputs = await _kernel.DebugAsync("43\n#time \"off\"\nlet z = 1", new StubExecutionContext(), new FakeDebugSession());
        var it = await _kernel.DebugAsync("it", new StubExecutionContext(), new FakeDebugSession());

        CollectionAssert.AreEqual(
            expectedCell.Select(o => o.Content).ToArray(),
            cellOutputs.Where(o => o.Content != Strings.Debug_FSharp_CellNotPausable).Select(o => o.Content).ToArray());
        Assert.AreEqual(expectedIt[^1].Content, it[^1].Content);
    }

    [TestMethod]
    public async Task APreparedTextWithADifferentByteString_IsNotRun()
    {
        // A byte string's contents are data the tree carries outside its syntax nodes.
        _kernel.PreparedTextOverride = text => text.Replace("\"abc\"B", "\"abd\"B");

        var context = new StubExecutionContext();
        var outputs = await _kernel.DebugAsync("let bytes = \"abc\"B\nlet last = bytes.[2]\nlast", context, new FakeDebugSession());

        AssertNoError(outputs);
        Assert.AreEqual("99", outputs[^1].Content);
        Assert.AreEqual(Strings.Debug_FSharp_CellNotPausable, context.WrittenOutputs[0].Content);
    }

    [TestMethod]
    public async Task ATaskTheCellReturns_StopsWhileItRuns()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        var outputs = await _kernel.DebugAsync(
            Cell(
                "async {",
                "    do! Async.Sleep 10",
                "    let x = 41",
                "    return x + 1",
                "}"),
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual("42", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count, "The kernel runs a returned async; that is still the cell's own code.");
        Assert.IsFalse(FSharpCellProbes.Armed);
    }

    [TestMethod]
    public async Task ARunWithNoBreakpoints_StillPreparesFunctionsALaterRunStopsIn()
    {
        var defining = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync("let helper x =\n    let y = x - 1\n    y", defining, new FakeDebugSession()));

        var session = new FakeDebugSession().SetBreakpoints(defining.CellId, 3);
        AssertNoError(await _kernel.DebugAsync("helper 10", new StubExecutionContext(), session));

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual("9", Variable(session.Stops[0], "y").Value);
    }

    private sealed class Noisy
    {
        public static int ToStringCalls;

        public override string ToString()
        {
            Interlocked.Increment(ref ToStringCalls);
            return "noisy";
        }
    }

    [TestMethod]
    public void ShowingAValue_RunsItsOwnToStringOnly()
    {
        // The value itself is shown through its ToString, as the C# kernel shows it. What it holds
        // is not: the C# kernel shows a list as a count, and runs nothing of the items.
        Noisy.ToStringCalls = 0;
        Assert.AreEqual("noisy", FSharpValueDescriber.Describe(new Noisy()));
        Assert.AreEqual(1, Noisy.ToStringCalls);

        Noisy.ToStringCalls = 0;
        var list = Microsoft.FSharp.Collections.ListModule.OfSeq(new[] { new Noisy(), new Noisy() });
        StringAssert.StartsWith(FSharpValueDescriber.Describe(list), "[");
        FSharpValueDescriber.Describe(new[] { new Noisy() });
        FSharpValueDescriber.Describe(Tuple.Create(1, new Noisy()));
        FSharpValueDescriber.Describe(Microsoft.FSharp.Core.FSharpOption<Noisy>.Some(new Noisy()));
        Assert.AreEqual(0, Noisy.ToStringCalls, "Nothing the items or fields are was run to show them.");
    }

    [TestMethod]
    public void Values_AreDescribedBriefly()
    {
        Assert.AreEqual("null", FSharpValueDescriber.Describe(null));
        Assert.AreEqual("None", FSharpValueDescriber.Describe(null, "None"));
        Assert.AreEqual("()", FSharpValueDescriber.Describe(null, "()"));
        Assert.AreEqual("\"hi\"", FSharpValueDescriber.Describe("hi"));
        Assert.AreEqual("true", FSharpValueDescriber.Describe(true));
        Assert.AreEqual("'c'", FSharpValueDescriber.Describe('c'));
        Assert.AreEqual("[|1; 2; 3|]", FSharpValueDescriber.Describe(new[] { 1, 2, 3 }));
        // Cut at the same length as the other kernels' values, and before quoting.
        Assert.AreEqual(1000, FSharpValueDescriber.Describe(new string('x', 5000)).Length);
        Assert.AreEqual("Some 5", FSharpValueDescriber.Describe(Microsoft.FSharp.Core.FSharpOption<int>.Some(5)));

        // A long F# list: its head, never its length, which would walk all of it.
        var list = Microsoft.FSharp.Collections.ListModule.OfSeq(Enumerable.Range(1, 1_000_000));
        // The first twenty items, as the other kernels show.
        Assert.AreEqual(
            "[" + string.Join("; ", Enumerable.Range(1, 20)) + "; ...]",
            FSharpValueDescriber.Describe(list));

        var map = Microsoft.FSharp.Collections.MapModule.OfSeq(new[] { Tuple.Create(1, "a"), Tuple.Create(2, "b") });
        Assert.AreEqual("map [(1, \"a\"); (2, \"b\")]", FSharpValueDescriber.Describe(map));

        // A lazy value is not forced to be shown.
        var forced = false;
        var lazyValue = new Lazy<int>(() => { forced = true; return 1; });
        FSharpValueDescriber.Describe(lazyValue);
        Assert.IsFalse(forced);
    }

    [TestMethod]
    public async Task AnFSharpStructure_ShowsItsCasesAndNone_AtEveryDepth()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 6);

        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "type Tree = Leaf | Node of Tree * int",
                "type Link = { Next: int option; Value: int }",
                "let tree = Node (Node (Leaf, 1), 2)",
                "let link = { Next = None; Value = 1 }",
                "let pair = (None : string option), Some 3",
                "link.Value"),
            context, session));

        Assert.AreEqual("Node (Node (Leaf, 1), 2)", Variable(session.Stops[0], "tree").Value);
        Assert.AreEqual("{ Next = None; Value = 1 }", Variable(session.Stops[0], "link").Value);
        Assert.AreEqual("(None, Some 3)", Variable(session.Stops[0], "pair").Value);
    }

    [TestMethod]
    public async Task AUnionCaseWithoutFields_IsShownOnce_HoweverDeepItSits()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 6);

        AssertNoError(await _kernel.DebugAsync(
            Cell(
                "type Colour = Red | Green | Mixed of int",
                "let paint = [ (1, [ Red; Green ]) ]",
                "let nested = [ [ [ Red ] ] ]",
                "let mixed = [ (1, [ Mixed 2; Green ]) ]",
                "let keyed = Map [ (1, [ Red ]) ]",
                "paint.Length"),
            context, session));

        Assert.AreEqual("[(1, [Red; Green])]", Variable(session.Stops[0], "paint").Value);
        Assert.AreEqual("[[[Red]]]", Variable(session.Stops[0], "nested").Value);
        Assert.AreEqual("[(1, [...; Green])]", Variable(session.Stops[0], "mixed").Value);
        Assert.AreEqual("map [(1, [Red])]", Variable(session.Stops[0], "keyed").Value);
    }

    private static string LinesIn(string? stackTrace)
        => string.Join(",", System.Text.RegularExpressions.Regex.Matches(stackTrace ?? "", @"input\.fsx:line \d+")
            .Select(m => m.Value).Distinct());

    private static DebugVariable Variable(DebugStop stop, string name)
        => stop.Frames[0].Variables.Single(v => v.Name == name);

    private static void AssertNoError(IReadOnlyList<CellOutput> outputs)
        => Assert.IsFalse(outputs.Any(o => o.IsError), outputs.FirstOrDefault(o => o.IsError)?.Content);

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
}
