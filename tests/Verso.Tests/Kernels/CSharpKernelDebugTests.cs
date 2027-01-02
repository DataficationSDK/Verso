using Verso.Kernels;
using Verso.Testing.Fakes;
using Verso.Testing.Stubs;

namespace Verso.Tests.Kernels;

[TestClass]
[DoNotParallelize] // Console.Out is process-wide
public sealed class CSharpKernelDebugTests
{
    // The model function sits in a cell of its own so there is something to step into, and so a
    // breakpoint can sit in a cell other than the one that is running.
    private const string ModelCell = """
        double Model(int x)
        {
            var basis = offset + factor * x;
            var wave = 4 * Math.Sin(x / 3.0);
            return basis + wave;
        }
        """;

    private const string SeriesCell = """
        var xs = Enumerable.Range(1, 30).ToArray();
        var ys = xs.Select(x => Model(x)).ToArray();
        var max = ys.Max();
        Console.WriteLine($"max = {max:F3}");
        """;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private CSharpKernel _kernel = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _kernel = new CSharpKernel();
        await _kernel.InitializeAsync();
    }

    [TestCleanup]
    public async Task Cleanup() => await _kernel.DisposeAsync();

    [TestMethod]
    public async Task Breakpoint_StopsOnItsLine_WithTheVariablesInScope()
    {
        await _kernel.ExecuteAsync("var factor = 0.45;\nvar offset = 20.0;", new StubExecutionContext());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        var outputs = await _kernel.DebugAsync(
            "var xs = Enumerable.Range(1, 30).ToArray();\nvar scaled = xs.Select(x => offset + factor * x).ToArray();\nvar max = scaled.Max();\nmax",
            context, session);

        AssertNoError(outputs);
        Assert.AreEqual(1, session.Stops.Count);

        var stop = session.Stops[0];
        Assert.AreEqual(DebugStopReason.Breakpoint, stop.Reason);
        Assert.AreEqual(1, stop.Frames.Count);
        Assert.AreEqual("", stop.Frames[0].Name, "Code outside any function has no name.");
        Assert.AreEqual(context.CellId, stop.Frames[0].CellId);
        Assert.AreEqual(3, stop.Frames[0].Line);

        // What the cell declared above the line, then what it reads from an earlier cell. `max`
        // is declared on the line itself and has no value yet.
        CollectionAssert.AreEqual(
            new[] { "xs", "scaled", "offset", "factor" },
            VariableNames(stop));
        Assert.AreEqual("0.45", Variable(stop, "factor").Value);
        Assert.AreEqual("int[]", Variable(stop, "xs").TypeName);
    }

    [TestMethod]
    public async Task Stepping_GoesIntoOverAndOutOfAFunctionTheCellCalls()
    {
        await _kernel.ExecuteAsync("var factor = 0.45;\nvar offset = 20.0;", new StubExecutionContext());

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
                (context.CellId, 2, ""),            // the breakpoint
                (modelContext.CellId, 3, "Model"),  // into the function, in the cell that defined it
                (modelContext.CellId, 4, "Model"),
                (modelContext.CellId, 5, "Model"),
                (context.CellId, 3, ""),            // out, past the other twenty-nine calls
                (context.CellId, 4, ""),
            },
            where);

        Assert.AreEqual(DebugStopReason.Breakpoint, session.Stops[0].Reason);
        Assert.IsTrue(session.Stops.Skip(1).All(s => s.Reason == DebugStopReason.Step));

        // Inside the function: its parameter, its locals so far, and the notebook variables it reads.
        var inFunction = session.Stops[2];
        CollectionAssert.AreEqual(
            new[] { "x", "basis", "offset", "factor" },
            VariableNames(inFunction));
        Assert.AreEqual("1", Variable(inFunction, "x").Value);
        Assert.AreEqual("20.45", Variable(inFunction, "basis").Value);

        // And the call that led there: the cell's own line, which made the call.
        Assert.AreEqual(2, inFunction.Frames.Count);
        Assert.AreEqual(context.CellId, inFunction.Frames[1].CellId);
        Assert.AreEqual(2, inFunction.Frames[1].Line);
        Assert.AreEqual("", inFunction.Frames[1].Name);
    }

    [TestMethod]
    public async Task ABreakpointInAnEarlierCellsFunction_StopsACellThatCallsIt()
    {
        await _kernel.ExecuteAsync("var factor = 0.45;\nvar offset = 20.0;", new StubExecutionContext());

        var modelContext = new StubExecutionContext();
        await _kernel.DebugAsync(ModelCell, modelContext, new FakeDebugSession());

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(modelContext.CellId, 4);
        session.OnStop = _ => session.SetBreakpoints(modelContext.CellId);

        AssertNoError(await _kernel.DebugAsync("Model(7)", context, session));

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(modelContext.CellId, session.Stops[0].Frames[0].CellId);
        Assert.AreEqual(4, session.Stops[0].Frames[0].Line);
        Assert.AreEqual("7", Variable(session.Stops[0], "x").Value);
    }

    [TestMethod]
    public async Task ACellWithNoStatementOfItsOwn_StopsInAnEarlierCellsFunction_OffTheCallersThread()
    {
        var definingContext = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            "int Compute(int x)\n{\n    var y = x * 2;\n    return y;\n}", definingContext, new FakeDebugSession()));

        // The stop holds whichever thread reached it until the user answers, as a real one does.
        using var stopped = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        var session = new FakeDebugSession().SetBreakpoints(definingContext.CellId, 3);
        session.OnStop = _ =>
        {
            stopped.Set();
            answered.Wait();
        };

        // A property initializer is not a statement the cell can stop at, so the cell runs without
        // checks of its own. The function it calls has them.
        Task<IReadOnlyList<CellOutput>>? run = null;
        using var returned = new ManualResetEventSlim();
        var caller = new Thread(() =>
        {
            run = _kernel.DebugAsync("int Total { get; } = Compute(1);", new StubExecutionContext(), session);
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

        AssertNoError(await run!.WaitAsync(Patience));
        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(definingContext.CellId, session.Stops[0].Frames[0].CellId);
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);

        var outputs = await _kernel.ExecuteAsync("Total", new StubExecutionContext());
        AssertNoError(outputs);
        Assert.AreEqual("2", outputs[^1].Content);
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

        var run = Task.Run(() => _kernel.DebugAsync("var a = 1;\nvar b = a + 1;\nb", context, session));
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
        await run.WaitAsync(Patience);

        var outputs = await _kernel.ExecuteAsync("1 + 1", new StubExecutionContext());
        AssertNoError(outputs);
        Assert.AreEqual("2", outputs[^1].Content);
    }

    [TestMethod]
    public async Task ADebuggedCell_LeavesTheSameStateBehindAsAnOrdinaryRun()
    {
        var session = new FakeDebugSession(DebugResumeAction.StepOver, DebugResumeAction.StepOver);
        var context = new StubExecutionContext();
        session.SetBreakpoints(context.CellId, 1);

        AssertNoError(await _kernel.DebugAsync("var a = 2;\nvar b = a * 21;\nint Twice(int n) => n * 2;", context, session));

        // The next cell runs the ordinary way and sees what the debugged one declared, and nothing
        // the debugger added.
        var next = new StubExecutionContext();
        var outputs = await _kernel.ExecuteAsync("Twice(b)", next);
        AssertNoError(outputs);
        Assert.AreEqual("84", outputs[^1].Content);

        Assert.IsTrue(next.Variables.TryGet<int>("b", out var published));
        Assert.AreEqual(42, published);
        Assert.IsFalse(next.Variables.GetAll().Any(v => v.Name.StartsWith("__", StringComparison.Ordinal)),
            "Nothing the debugger added should be published as a notebook variable.");
    }

    [TestMethod]
    public async Task WithDebuggingOffAgain_AFunctionCompiledForDebugging_RunsStraightThrough()
    {
        var modelContext = new StubExecutionContext();
        var first = new FakeDebugSession().SetBreakpoints(modelContext.CellId, 3);
        await _kernel.DebugAsync("int Add(int a, int b)\n{\n    var sum = a + b;\n    return sum;\n}\nAdd(1, 2)", modelContext, first);
        Assert.AreEqual(1, first.Stops.Count);

        var outputs = await _kernel.ExecuteAsync("Add(20, 22)", new StubExecutionContext());

        AssertNoError(outputs);
        Assert.AreEqual("42", outputs[^1].Content);
        Assert.AreEqual(1, first.Stops.Count, "The session of a run that has ended must not hear from later runs.");
    }

    [TestMethod]
    public async Task SingleSteppingAMixedCell_ProducesTheOutputOfAnOrdinaryRun()
    {
        const string cell = """
            using System.Collections.Generic;
            using System.Threading.Tasks;

            record Point(double X, double Y);

            class Scaler
            {
                private readonly double _by;
                public Scaler(double by) { _by = by; }
                public double Apply(double v)
                {
                    var r = v * _by;
                    return r;
                }
                public IEnumerable<int> Squares(int n)
                {
                    for (var i = 0; i < n; i++)
                    {
                        yield return i * i;
                    }
                }
            }

            async Task<int> LoadAsync(int n)
            {
                await Task.Delay(1);
                var doubled = n * 2;
                await Task.Yield();
                return doubled;
            }

            T First<T>(IEnumerable<T> source) where T : struct
            {
                foreach (var e in source)
                {
                    return e;
                }
                return default;
            }

            int WithSpan()
            {
                Span<int> buffer = stackalloc int[3];
                buffer[0] = 7;
                var first = buffer[0];
                return first;
            }

            var scaler = new Scaler(0.45);
            var (a, b) = (1, 2);
            var total = 0.0;
            foreach (var q in scaler.Squares(4))
            {
                if (q % 2 == 0) total += scaler.Apply(q);
                else
                    total -= 1;
            }
            object o = WithSpan();
            if (o is int number && number > 3)
            {
                total += number;
            }
            var loaded = await LoadAsync(a + b);
            Func<int, int> square = v =>
            {
                var squared = v * v;
                return squared;
            };
            switch (loaded)
            {
                case 6:
                    total += square(3);
                    break;
                default:
                    total = -1;
                    break;
            }
            try
            {
                var points = new List<Point> { new(1, 2), new(3, 4) };
                total += points.Sum(p => p.X);
                throw new InvalidOperationException("x");
            }
            catch (InvalidOperationException ex)
            {
                total += ex.Message.Length;
            }
            Console.WriteLine($"total = {total}, first = {First(new[] { 5, 6 })}");
            """;

        var plain = new CSharpKernel();
        await plain.InitializeAsync();
        var expected = await plain.ExecuteAsync(cell, new StubExecutionContext());
        await plain.DisposeAsync();
        AssertNoError(expected);

        var context = new StubExecutionContext();
        var session = new FakeDebugSession(Enumerable.Repeat(DebugResumeAction.StepInto, 500).ToArray());
        session.SetBreakpoints(context.CellId, 1);

        var outputs = await _kernel.DebugAsync(cell, context, session);

        AssertNoError(outputs);
        Assert.AreEqual(expected[^1].Content, outputs[^1].Content);

        var lines = session.Stops.Select(s => s.Frames[0].Line).ToHashSet();
        foreach (var expectedLine in new[] { 9, 12, 19, 26, 29, 36, 43, 54, 56, 61, 66, 72, 73, 80, 82, 86, 88 })
            Assert.IsTrue(lines.Contains(expectedLine), $"No stop on line {expectedLine}. Stopped on: {string.Join(", ", lines.OrderBy(l => l))}");

        // Inside a method of a type the cell declares, `this` is what there is to show.
        var inMethod = session.Stops.First(s => s.Frames[0].Name == "Scaler.Apply");
        CollectionAssert.Contains(VariableNames(inMethod), "this");

        // A value that cannot be boxed is left out rather than breaking the cell.
        var withSpan = session.Stops.Last(s => s.Frames[0].Name == "WithSpan");
        CollectionAssert.DoesNotContain(VariableNames(withSpan), "buffer");
        CollectionAssert.Contains(VariableNames(withSpan), "first");

        // A step into an awaited function still knows who called it once the await has run.
        var afterAwait = session.Stops.Last(s => s.Frames[0].Name == "LoadAsync");
        Assert.AreEqual(29, afterAwait.Frames[0].Line);
        Assert.AreEqual(2, afterAwait.Frames.Count);
    }

    [TestMethod]
    public async Task AnOutParameter_IsListedInItsOwnMethod_AndNotInALambdaInsideIt()
    {
        const string cell = """
            using System.Collections.Generic;
            bool TryTotal(List<int> xs, out int total)
            {
                total = 0;
                var sum = 0;
                xs.ForEach(x =>
                {
                    sum += x;
                });
                total = sum;
                return true;
            }
            var numbers = new List<int> { 1, 2, 3 };
            var ok = TryTotal(numbers, out var t);
            t
            """;

        var session = await DebugWithBreakpoints(cell, 8, 10, 14);

        CollectionAssert.AreEqual(new[] { "xs", "sum", "x" }, VariablesAt(session, line: 8));
        CollectionAssert.AreEqual(new[] { "xs", "total", "sum" }, VariablesAt(session, line: 10));
        CollectionAssert.AreEqual(new[] { "numbers" }, VariablesAt(session, line: 14));
    }

    [DataTestMethod]
    [DataRow("ref")]
    [DataRow("in")]
    [DataRow("ref readonly")]
    public async Task AParameterPassedByReference_IsListedInItsOwnMethod_AndNotInALambdaInsideIt(string modifier)
    {
        var cell = $$"""
            int Total({{modifier}} int start, int[] xs)
            {
                var sum = 0;
                Array.ForEach(xs, x =>
                {
                    sum += x;
                });
                return start + sum;
            }
            var ten = 10;
            Total({{(modifier == "ref" ? "ref" : "in")}} ten, new[] { 1, 2 })
            """;

        var session = await DebugWithBreakpoints(cell, 6, 8);

        CollectionAssert.AreEqual(new[] { "xs", "sum", "x" }, VariablesAt(session, line: 6));
        CollectionAssert.AreEqual(new[] { "start", "xs", "sum" }, VariablesAt(session, line: 8));
    }

    [TestMethod]
    public async Task ARefParameter_IsNotListedInALocalFunctionOfItsMethod()
    {
        const string cell = """
            int Bump(ref int value, int by)
            {
                int Twice()
                {
                    return by * 2;
                }
                value += Twice();
                return value;
            }
            var ten = 10;
            Bump(ref ten, 1)
            """;

        var session = await DebugWithBreakpoints(cell, 5, 7);

        CollectionAssert.AreEqual(new[] { "by" }, VariablesAt(session, line: 5));
        CollectionAssert.AreEqual(new[] { "value", "by" }, VariablesAt(session, line: 7));
    }

    [TestMethod]
    public async Task ARefLocal_IsListedWhereItIsDeclared_AndNotInALambdaBesideIt()
    {
        const string cell = """
            int Bump(int[] xs)
            {
                ref var first = ref xs[0];
                Func<int> count = () =>
                {
                    return xs.Length;
                };
                first += count();
                return first;
            }
            Bump(new[] { 1, 2 })
            """;

        var session = await DebugWithBreakpoints(cell, 6, 8);

        CollectionAssert.AreEqual(new[] { "xs" }, VariablesAt(session, line: 6));
        CollectionAssert.AreEqual(new[] { "xs", "first", "count" }, VariablesAt(session, line: 8));
    }

    [TestMethod]
    public async Task ALambdasOwnRefParameter_IsListedInThatLambda_AndNotInOneInsideIt()
    {
        const string cell = """
            delegate int Bump(ref int value);
            Bump bump = (ref int value) =>
            {
                Func<int> one = () =>
                {
                    return 1;
                };
                value += one();
                return value;
            };
            var ten = 10;
            bump(ref ten)
            """;

        var session = await DebugWithBreakpoints(cell, 6, 8);

        CollectionAssert.AreEqual(Array.Empty<string>(), VariablesAt(session, line: 6));
        CollectionAssert.AreEqual(new[] { "value", "one" }, VariablesAt(session, line: 8));
    }

    [TestMethod]
    public async Task ARefLocalOutsideAnyFunction_IsListed()
    {
        const string cell = """
            var xs = new[] { 1, 2 };
            {
                ref var first = ref xs[0];
                first += 1;
            }
            xs[0]
            """;

        var session = await DebugWithBreakpoints(cell, 4);

        CollectionAssert.AreEqual(new[] { "first", "xs" }, VariablesAt(session, line: 4));
    }

    [TestMethod]
    public async Task APrimaryConstructorsInParameter_IsNotListedInAMethodOfTheType()
    {
        const string cell = """
            class Offset(in int by)
            {
                private readonly int _by = by;
                public int Apply(int value)
                {
                    return value + _by;
                }
            }
            new Offset(10).Apply(1)
            """;

        var session = await DebugWithBreakpoints(cell, 6);

        CollectionAssert.AreEqual(new[] { "value", "this" }, VariablesAt(session, line: 6));
    }

    [TestMethod]
    public async Task ARefLocalThatRefersToNothing_DoesNotBreakTheCellWhenItStops()
    {
        const string cell = """
            using System.Collections.Generic;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            int Find(Dictionary<string, int> ages, string name)
            {
                ref var age = ref CollectionsMarshal.GetValueRefOrNullRef(ages, name);
                Func<int> missing = () =>
                {
                    return -1;
                };
                return Unsafe.IsNullRef(ref age) ? missing() : age;
            }
            Find(new Dictionary<string, int>(), "nobody")
            """;

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 11);

        var outputs = await _kernel.DebugAsync(cell, context, session);

        AssertNoError(outputs);
        Assert.AreEqual("-1", outputs[^1].Content);
        Assert.AreEqual("null", Variable(session.Stops[0], "age").Value);
    }

    [DataTestMethod]
    [DataRow("ref")]
    [DataRow("in")]
    [DataRow("ref readonly")]
    public async Task AParameterThatRefersToNothing_DoesNotBreakTheCellWhenItStops(string modifier)
    {
        var cell = $$"""
            using System.Runtime.CompilerServices;
            int Read({{modifier}} int value)
            {
                return Unsafe.IsNullRef(in value) ? -1 : value;
            }
            Read({{(modifier == "ref" ? "ref" : "in")}} Unsafe.NullRef<int>())
            """;

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);

        var outputs = await _kernel.DebugAsync(cell, context, session);

        AssertNoError(outputs);
        Assert.AreEqual("-1", outputs[^1].Content);
        Assert.AreEqual("null", Variable(session.Stops[0], "value").Value);
    }

    [TestMethod]
    public async Task ARefLocal_IsListedUpToAnAwait_AndNotAfterIt()
    {
        const string cell = """
            async Task<int> Bump(int[] xs)
            {
                ref var first = ref xs[0];
                first += 1;
                await Task.Yield();
                var bumped = xs[0];
                return bumped;
            }
            var numbers = new[] { 1, 2 };
            await Bump(numbers)
            """;

        var (session, result) = await DebugToResult(cell, 4, 5, 6, 7, 10);

        Assert.AreEqual("2", result);
        CollectionAssert.AreEqual(new[] { "xs", "first" }, VariablesAt(session, line: 4));
        CollectionAssert.AreEqual(new[] { "xs", "first" }, VariablesAt(session, line: 5));
        CollectionAssert.AreEqual(new[] { "xs" }, VariablesAt(session, line: 6));
        CollectionAssert.AreEqual(new[] { "xs", "bumped" }, VariablesAt(session, line: 7));
        CollectionAssert.AreEqual(new[] { "numbers" }, VariablesAt(session, line: 10));
    }

    [TestMethod]
    public async Task ARefLocal_IsListedUpToAYield_AndNotAfterIt()
    {
        const string cell = """
            using System.Collections.Generic;
            IEnumerable<int> Bumped(int[] xs)
            {
                ref var first = ref xs[0];
                first += 1;
                yield return first;
                yield return xs[1];
            }
            var numbers = new[] { 1, 2 };
            Bumped(numbers).Sum()
            """;

        var (session, result) = await DebugToResult(cell, 6, 7, 10);

        Assert.AreEqual("4", result);
        CollectionAssert.AreEqual(new[] { "xs", "first" }, VariablesAt(session, line: 6));
        Assert.AreEqual("2", Variable(session.Stops.First(s => s.Frames[0].Line == 6), "first").Value);
        CollectionAssert.AreEqual(new[] { "xs" }, VariablesAt(session, line: 7));
        CollectionAssert.AreEqual(new[] { "numbers" }, VariablesAt(session, line: 10));
    }

    [TestMethod]
    public async Task ARefLocal_IsNotListedInALoopThatAwaitsFurtherDown()
    {
        const string cell = """
            async Task<int> Bump(int[] xs)
            {
                ref var first = ref xs[0];
                first += 1;
                foreach (var x in xs)
                {
                    var seen = x;
                    await Task.Yield();
                }
                return xs[0];
            }
            await Bump(new[] { 1, 2 })
            """;

        var (session, result) = await DebugToResult(cell, 5, 7, 10);

        Assert.AreEqual("2", result);
        CollectionAssert.AreEqual(new[] { "xs", "first" }, VariablesAt(session, line: 5));
        CollectionAssert.AreEqual(new[] { "xs", "x" }, VariablesAt(session, line: 7));
        CollectionAssert.AreEqual(new[] { "xs" }, VariablesAt(session, line: 10));
    }

    [TestMethod]
    public async Task ARefLocal_IsStillListedOnThePathThatDoesNotAwait_AndOnceItIsBoundAgain()
    {
        const string cell = """
            async Task<int> Bump(int[] xs, bool wait)
            {
                ref var at = ref xs[0];
                if (wait)
                {
                    await Task.Yield();
                }
                else
                {
                    at += 1;
                }
                var total = xs[0];
                at = ref xs[1];
                return total + at;
            }
            await Bump(new[] { 1, 2 }, false)
            """;

        var (session, result) = await DebugToResult(cell, 10, 12, 14);

        Assert.AreEqual("4", result);
        CollectionAssert.AreEqual(new[] { "xs", "wait", "at" }, VariablesAt(session, line: 10));
        CollectionAssert.AreEqual(new[] { "xs", "wait" }, VariablesAt(session, line: 12));
        CollectionAssert.AreEqual(new[] { "xs", "wait", "at", "total" }, VariablesAt(session, line: 14));
    }

    [DataTestMethod]
    [DataRow("struct", "Func<int> twice = () =>")]
    [DataRow("struct", "int twice()")]
    [DataRow("readonly struct", "Func<int> twice = () =>")]
    public async Task AStructsPrimaryConstructorParameter_IsListedInItsMethods_AndNotInAFunctionInsideThem(
        string kind, string function)
    {
        var cell = $$"""
            {{kind}} Offset(int by)
            {
                public int Apply(int value)
                {
                    {{function}}
                    {
                        return value * 2;
                    };
                    var doubled = twice();
                    return doubled + by;
                }
            }
            var ten = 10;
            new Offset(1).Apply(ten)
            """;

        var (session, result) = await DebugToResult(cell, 7, 10, 14);

        Assert.AreEqual("21", result);
        CollectionAssert.AreEqual(new[] { "value" }, VariablesAt(session, line: 7));
        CollectionAssert.IsSubsetOf(new[] { "by", "value", "doubled", "this" }, VariablesAt(session, line: 10));
        CollectionAssert.AreEqual(new[] { "ten" }, VariablesAt(session, line: 14));
    }

    [TestMethod]
    public async Task AClasssPrimaryConstructorParameter_IsListedInALambdaInsideItsMethods()
    {
        const string cell = """
            class Offset(int by)
            {
                public int Apply(int value)
                {
                    Func<int> twice = () =>
                    {
                        return value * 2;
                    };
                    return twice() + by;
                }
            }
            new Offset(1).Apply(10)
            """;

        var (session, result) = await DebugToResult(cell, 7);

        Assert.AreEqual("21", result);
        CollectionAssert.AreEqual(new[] { "by", "value", "this" }, VariablesAt(session, line: 7));
    }

    [TestMethod]
    public async Task APrimaryConstructorParameter_IsNotListedInAnotherConstructorOfTheType()
    {
        const string cell = """
            class Offset(int by)
            {
                public Offset(string text) : this(int.Parse(text))
                {
                    var read = text;
                }
                public int Get()
                {
                    return by;
                }
            }
            new Offset("7").Get()
            """;

        var (session, result) = await DebugToResult(cell, 5, 9);

        Assert.AreEqual("7", result);
        CollectionAssert.AreEqual(new[] { "text", "this" }, VariablesAt(session, line: 5));
        CollectionAssert.AreEqual(new[] { "by", "this" }, VariablesAt(session, line: 9));
    }

    [DataTestMethod]
    [DataRow("base(() =>")]
    [DataRow("this(seed, () =>")]
    public async Task This_IsListedInAConstructorsBody_AndNotInALambdaPassedToAnotherConstructor(string initializer)
    {
        var cell = $$"""
            class Setting
            {
                public int Value;
                public Setting(Func<int> read) { Value = read(); }
            }
            class Fixed : Setting
            {
                public Fixed(int seed, Func<int> read) : base(read) { }
                public Fixed(int seed) : {{initializer}}
                {
                    var one = 1;
                    return one + seed;
                })
                {
                    Value += seed;
                }
            }
            var ten = 10;
            new Fixed(5).Value + ten
            """;

        var (session, result) = await DebugToResult(cell, 4, 12, 15, 19);

        Assert.AreEqual("21", result);
        CollectionAssert.AreEqual(new[] { "read", "this" }, VariablesAt(session, line: 4));
        CollectionAssert.AreEqual(new[] { "seed", "one" }, VariablesAt(session, line: 12));
        CollectionAssert.AreEqual(new[] { "seed", "this" }, VariablesAt(session, line: 15));
        CollectionAssert.AreEqual(new[] { "ten" }, VariablesAt(session, line: 19));
    }

    [TestMethod]
    public async Task AConstantOfALaterSwitchSection_IsNotListedBeforeItIsDeclared()
    {
        const string cell = """
            int Pick(int key)
            {
                switch (key)
                {
                    case 1:
                        return key;
                    default:
                        const int spare = 4;
                        return spare;
                }
            }
            Pick(1) + Pick(2)
            """;

        var (session, result) = await DebugToResult(cell, 6, 9);

        Assert.AreEqual("5", result);
        CollectionAssert.AreEqual(new[] { "key" }, VariablesAt(session, line: 6));
        CollectionAssert.AreEqual(new[] { "key", "spare" }, VariablesAt(session, line: 9));
    }

    // The compiler only looks at what an await does to a ref local once the rest of the cell has
    // compiled, so these are refused one after the other rather than together.
    [TestMethod]
    public async Task ReadsRefusedForDifferentReasonsInOneCell_AreEachLeftOutOfTheirOwnStop()
    {
        const string cell = """
            struct Offset(int by)
            {
                public async Task<int> Apply(int[] xs)
                {
                    ref var first = ref xs[0];
                    first += by;
                    await Task.Yield();
                    Func<int> twice = () =>
                    {
                        return xs[0] * 2;
                    };
                    return twice();
                }
            }
            await new Offset(1).Apply(new[] { 4, 2 })
            """;

        var (session, result) = await DebugToResult(cell, 7, 10, 12);

        Assert.AreEqual("10", result);
        CollectionAssert.AreEqual(new[] { "by", "xs", "first", "this" }, VariablesAt(session, line: 7));
        CollectionAssert.AreEqual(new[] { "xs" }, VariablesAt(session, line: 10));
        CollectionAssert.AreEqual(new[] { "by", "xs", "twice", "this" }, VariablesAt(session, line: 12));
    }

    [TestMethod]
    public async Task ABreakpointOnALineWithNoStatement_TakesTheNextStatementBelow()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);

        await _kernel.DebugAsync("var a = 1;\n\n// nothing to stop at here\nvar b = a + 1;\nb", context, session);

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(4, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task ABreakpointInsideAStatementSpanningLines_TakesThatStatement()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        await _kernel.DebugAsync("var a = 1;\nvar b = Enumerable.Range(0, a)\n    .Select(n => n + 1)\n    .ToArray();\nb.Length", context, session);

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(2, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task CancellingAStoppedCell_EndsIt()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync("var a = 1;\nvar b = 2;\nConsole.WriteLine(\"ran on\");", context, session));

        // The kernel is still usable, and the cancelled cell did not get past its stop.
        var outputs = await _kernel.ExecuteAsync("1 + 1", new StubExecutionContext());
        Assert.AreEqual("2", outputs[^1].Content);
    }

    // In the tests below the threads catch what ends their stop, so a failure is one failed test.
    // Threads that catch nothing are covered by StoppedThreadTests, in a process of their own.

    [TestMethod]
    public async Task EndingAStopOnAThreadTheCellWaitsFor_EndsTheCellAtItsNextStatement()
    {
        var seen = await EndAStopOnAThreadOfTheCell("""
            waiting = true;
            worker.Join();
            note("below the wait");
            """);

        CollectionAssert.AreEqual(new[] { "worker ended" }, seen);
    }

    [TestMethod]
    public async Task EndingAStopOnAThreadTheCellWaitsFor_LetsTheCellTidyUp()
    {
        var seen = await EndAStopOnAThreadOfTheCell("""
            try
            {
                waiting = true;
                worker.Join();
                note("below the wait");
            }
            catch (OperationCanceledException)
            {
                note("caught");
                throw;
            }
            finally
            {
                note("tidied");
            }
            note("below the block");
            """);

        CollectionAssert.AreEqual(new[] { "worker ended", "caught", "tidied" }, seen);
    }

    [TestMethod]
    public async Task EndingAStopInAFunctionTheCellCalls_LetsTheCellTidyUp()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var seen = Notes(context);
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 4);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => _kernel.DebugAsync("""
            var note = Variables.Get<Action<string>>("note");
            void Work()
            {
                note("ran on");
            }
            try
            {
                Work();
            }
            finally
            {
                note("tidied");
            }
            note("below the block");
            """, context, session));

        CollectionAssert.AreEqual(new[] { "tidied" }, seen.ToArray());
    }

    [TestMethod]
    public async Task AThreadWaitingItsTurnToStop_DoesNotRunOn_WhenTheRunIsStoppedAndGone()
    {
        using var cts = new CancellationTokenSource();
        using var firstStopped = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var seen = Notes(context);
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 6);
        session.OnStop = _ =>
        {
            firstStopped.Set();
            letGo.Wait();
        };

        try
        {
            // The cell waits only until one thread is stopped and the other is held behind it, and
            // then finishes with both of them still there.
            var run = Task.Run(() => _kernel.DebugAsync("""
                var note = Variables.Get<Action<string>>("note");
                void Work()
                {
                    try
                    {
                        note("ran on");
                    }
                    catch (OperationCanceledException) { note("ended"); }
                }
                var workers = new[] { new System.Threading.Thread(Work), new System.Threading.Thread(Work) };
                foreach (var worker in workers) worker.Start();
                while (!workers.All(w => w.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin)))
                    System.Threading.Thread.Sleep(5);
                """, context, session));

            Assert.IsTrue(firstStopped.Wait(Patience));
            AssertNoError(await run.WaitAsync(Patience));
            cts.Cancel();
        }
        finally
        {
            letGo.Set();
        }

        Assert.IsTrue(SpinWait.SpinUntil(() => seen.Count == 2, Patience), "A thread is still held.");
        CollectionAssert.AreEqual(new[] { "ended", "ended" }, seen.ToArray());
        Assert.AreEqual(1, session.Stops.Count);
    }

    // Runs a cell whose worker thread stops, ends that stop, and hands back what was noted. The
    // worker holds back until the cell has said it is waiting and is blocked in that wait. A new
    // thread can otherwise reach its stop, and have it ended, before the cell gets that far, and
    // the cell then ends at whichever statement it had reached instead.
    private async Task<string[]> EndAStopOnAThreadOfTheCell(string rest)
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var seen = Notes(context);
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 10);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => _kernel.DebugAsync("""
            var note = Variables.Get<Action<string>>("note");
            var cell = System.Threading.Thread.CurrentThread;
            var waiting = false;
            var worker = new System.Threading.Thread(() =>
            {
                while (!waiting || !cell.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin))
                    System.Threading.Thread.Sleep(5);
                try
                {
                    note("worker ran on");
                }
                catch (OperationCanceledException) { note("worker ended"); }
            });
            worker.Start();

            """ + rest, context, session));

        // The next debugged run stops and carries on as usual.
        var next = new StubExecutionContext();
        var nextSession = new FakeDebugSession().SetBreakpoints(next.CellId, 2);
        var outputs = await _kernel.DebugAsync("var a = 1;\nvar b = a + 1;\nb", next, nextSession);
        Assert.AreEqual(1, nextSession.Stops.Count);
        Assert.AreEqual("2", outputs[^1].Content);

        return seen.ToArray();
    }

    private static System.Collections.Concurrent.ConcurrentQueue<string> Notes(StubExecutionContext context)
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        context.Variables.Set("note", (Action<string>)seen.Enqueue);
        return seen;
    }

    [TestMethod]
    public async Task ACellThatDoesNotCompile_ReportsTheSameErrorAsAnOrdinaryRun()
    {
        const string broken = "var a = 1;\nvar b = a +;\n";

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
    public async Task AddingABreakpointWhileStopped_TakesEffectInTheSameRun()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 1);
        session.OnStop = stop =>
        {
            if (stop.Frames[0].Line == 1)
                session.SetBreakpoints(context.CellId, 3);
        };

        await _kernel.DebugAsync("var a = 1;\nvar b = 2;\nvar c = a + b;\nc", context, session);

        CollectionAssert.AreEqual(new[] { 1, 3 }, session.Stops.Select(s => s.Frames[0].Line).ToArray());
    }

    [TestMethod]
    public async Task PackageDirectives_DoNotMoveTheLinesBelowThem()
    {
        // The ordinary run strips a directive's line. A debugged run has to keep line numbers.
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 3);

        var outputs = await _kernel.DebugAsync(
            "#i \"nuget: https://api.nuget.org/v3/index.json\"\nvar a = 1;\nvar b = a + 1;\nb", context, session);

        AssertNoError(outputs);
        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);
        CollectionAssert.Contains(VariableNames(session.Stops[0]), "a");
    }

    [TestMethod]
    public async Task ShowingASequenceThatHasNotRunYet_DoesNotRunIt()
    {
        // The sequence can only be read once. A debugger that counted it to show a value would
        // leave the cell with nothing to read.
        const string cell = """
            IEnumerable<int> Once()
            {
                yield return 1;
                yield return 2;
            }
            var pending = Once();
            var filtered = pending.Where(n => n > 0);
            var total = filtered.Sum();
            total
            """;

        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 8);

        var outputs = await _kernel.DebugAsync(cell, context, session);

        AssertNoError(outputs);
        Assert.AreEqual("3", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count, "Showing the value must not run the cell's own code and stop in it.");
        StringAssert.StartsWith(Variable(session.Stops[0], "pending").Value, "{");
        StringAssert.StartsWith(Variable(session.Stops[0], "filtered").Value, "{");
    }

    [TestMethod]
    public async Task ShowingAValue_DoesNotStopInsideTheCodeThatFormatsIt()
    {
        const string cell = """
            class Money
            {
                public decimal Amount;
                public override string ToString()
                {
                    var text = Amount.ToString("0.00");
                    return text + " EUR";
                }
            }
            var price = new Money { Amount = 12.5m };
            var copy = price;
            copy.Amount
            """;

        var session = await DebugWithBreakpoints(cell, 6, 11);

        Assert.AreEqual(1, session.Stops.Count);
        Assert.AreEqual(11, session.Stops[0].Frames[0].Line);
        Assert.AreEqual("12.50 EUR", Variable(session.Stops[0], "price").Value);
    }

    [TestMethod]
    public async Task ACellThatOnlyDeclares_RunsWithoutANoteAboutDebugging()
    {
        foreach (var cell in new[]
                 {
                     "using System.Text.Json;",
                     "int Sq(int x) => x * x;",
                     "record Point(int X, int Y);",
                     "// nothing to run here",
                 })
        {
            var context = new StubExecutionContext();
            var session = new FakeDebugSession().SetBreakpoints(context.CellId, 1);

            AssertNoError(await _kernel.DebugAsync(cell, context, session));

            Assert.AreEqual(0, session.Stops.Count, cell);
            Assert.AreEqual(0, context.WrittenOutputs.Count,
                $"A cell with no line to stop on has nothing to say about debugging: {cell}");
        }

        // What those cells declared is there for the next one.
        var outputs = await _kernel.ExecuteAsync("Sq(4) + new Point(1, 2).Y", new StubExecutionContext());
        AssertNoError(outputs);
        Assert.AreEqual("18", outputs[^1].Content);
    }

    [TestMethod]
    public async Task WhatACellPrinted_IsInTheCellWhileItIsStopped()
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2, 4);
        var shownAtStops = new List<string>();
        session.OnStop = _ => shownAtStops.Add(context.UpdatedOutputs.LastOrDefault().Output?.Content ?? "");

        var outputs = await _kernel.DebugAsync(
            "Console.Write(\"loaded;\");\nvar b = 2;\nConsole.Write(\"half;\");\nConsole.Write(\"done\");",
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
    public async Task ACellThatNeverStops_WritesWhatItPrintedOnce_AsAnOrdinaryRunDoes()
    {
        var context = new StubExecutionContext();

        var outputs = await _kernel.DebugAsync(
            "Console.Write(\"out\");\nConsole.Error.Write(\"err\");", context, new FakeDebugSession());

        AssertNoError(outputs);
        CollectionAssert.AreEqual(new[] { "out", "err" }, outputs.Select(o => o.Content).ToArray());
        CollectionAssert.AreEqual(outputs.ToArray(), context.WrittenOutputs);
        Assert.AreEqual(0, context.UpdatedOutputs.Count);
    }

    [TestMethod]
    public async Task AStop_DoesNotWaitForAWriteThatIsWaitingForTheStop()
    {
        var thing = new StubExecutionContext();
        AssertNoError(await _kernel.DebugAsync(
            "class Thing\n{\n    public override string ToString()\n    {\n        var text = \"thing\";\n        return text;\n    }\n}",
            thing, new FakeDebugSession()));

        // One thread writes a value whose ToString stops, which it reaches with the console held.
        // The cell's own thread stops in a loop meanwhile, and each stop reads the console.
        var context = new StubExecutionContext();
        var writerStopped = "writer-stopped-" + Guid.NewGuid().ToString("N");
        var session = new FakeDebugSession()
            .SetBreakpoints(thing.CellId, 6)
            .SetBreakpoints(context.CellId, 10);
        session.OnStop = stop =>
        {
            if (stop.Frames[0].CellId == thing.CellId)
                AppDomain.CurrentDomain.SetData(writerStopped, true);
        };

        var run = _kernel.DebugAsync(
            string.Join("\n",
                "var writing = new[] { true };",
                "var writer = new System.Threading.Thread(() =>",
                "{",
                "    while (writing[0]) System.Console.Out.WriteLine((object)new Thing());",
                "}) { IsBackground = true };",
                "writer.Start();",
                "while (System.AppDomain.CurrentDomain.GetData(\"" + writerStopped + "\") == null) System.Threading.Thread.Sleep(1);",
                "for (var round = 0; round < 10; round++)",
                "{",
                "    System.Threading.Thread.Sleep(5);",
                "}",
                "writing[0] = false;",
                "writer.Join();"),
            context, session);

        AssertNoError(await run.WaitAsync(Patience));
        Assert.AreEqual(10, session.Stops.Count(s => s.Frames[0].CellId == context.CellId));
    }

    [TestMethod]
    public async Task StoppingACell_KeepsWhatItPrintedBeforeTheStop()
    {
        using var cts = new CancellationTokenSource();
        var context = new StubExecutionContext { CancellationToken = cts.Token };
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, 2);
        session.OnStop = _ => cts.Cancel();

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync(
                "Console.Write(\"loaded\");\nvar b = 2;\nConsole.Write(\"never\");", context, session));

        Assert.AreEqual("loaded", context.UpdatedOutputs.Single().Output.Content);
    }

    [TestMethod]
    public async Task StoppingARerunOfACell_LeavesItsBreakpointsWorking()
    {
        const string defining = "int Compute(int x)\n{\n    var y = x * 2;\n    return y;\n}\nvar first = Compute(1);";
        var cellId = Guid.NewGuid();
        AssertNoError(await _kernel.DebugAsync(
            defining, new StubExecutionContext { CellId = cellId }, new FakeDebugSession()));

        // The cell is run again and the user stops it part way. Nothing that run declared is kept,
        // so Compute is still the function the first run left behind.
        using var cts = new CancellationTokenSource();
        var rerun = new FakeDebugSession().SetBreakpoints(cellId, 3);
        rerun.OnStop = _ => cts.Cancel();
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => _kernel.DebugAsync(
                defining, new StubExecutionContext { CellId = cellId, CancellationToken = cts.Token }, rerun));

        var session = new FakeDebugSession().SetBreakpoints(cellId, 3);
        var outputs = await _kernel.DebugAsync("Compute(5)", new StubExecutionContext(), session);

        AssertNoError(outputs);
        Assert.AreEqual("10", outputs[^1].Content);
        Assert.AreEqual(1, session.Stops.Count, "The function in use still answers to its cell's breakpoints.");
        Assert.AreEqual(3, session.Stops[0].Frames[0].Line);
    }

    [TestMethod]
    public async Task AStoppedRerunOfEditedText_DoesNotStopInTheOlderCode()
    {
        const string original = "int Compute(int x)\n{\n    var y = x * 2;\n    return y;\n}\nvar first = Compute(1);";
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
        // statement. The lines on screen belong to the edited text, so the older code stays quiet
        // rather than stopping somewhere the editor does not show.
        var session = new FakeDebugSession().SetBreakpoints(cellId, 4);
        var outputs = await _kernel.DebugAsync("Compute(5)", new StubExecutionContext(), session);

        AssertNoError(outputs);
        Assert.AreEqual("10", outputs[^1].Content);
        Assert.AreEqual(0, session.Stops.Count);
    }

    [TestMethod]
    public void Values_AreDescribedBriefly()
    {
        Assert.AreEqual("null", Describe(null));
        Assert.AreEqual("\"hi\"", Describe("hi"));
        Assert.AreEqual("true", Describe(true));
        Assert.AreEqual(1000, Describe(new string('x', 5000)).Length);
        StringAssert.EndsWith(Describe(new string('x', 5000)), "...");
    }

    [TestMethod]
    public void ACollection_IsShownFromItsFirstItems()
    {
        Assert.AreEqual("Count = 3 { 1, 2, 3 }", Describe(new[] { 1, 2, 3 }));
        Assert.AreEqual("Count = 2 { \"a\", null }", Describe(new List<string?> { "a", null }));
        Assert.AreEqual("Count = 1 { [a, 1] }", Describe(new Dictionary<string, int> { ["a"] = 1 }));
        Assert.AreEqual("Count = 0", Describe(Array.Empty<int>()));

        // One level: a collection inside a collection is sized and not opened.
        Assert.AreEqual("Count = 2 { Count = 2, Count = 0 }", Describe(new[] { new[] { 1, 2 }, Array.Empty<int>() }));

        var many = Describe(Enumerable.Range(1, 500).ToArray());
        StringAssert.StartsWith(many, "Count = 500 { 1, 2, 3, ");
        StringAssert.EndsWith(many, ", 20, ... }");
    }

    [TestMethod]
    public void ACollectionTypeTheCellWrote_IsSizedAndNotRead()
    {
        var bag = new CountingBag();

        Assert.AreEqual("Count = 2", Describe(bag));
        Assert.AreEqual(0, bag.TimesRead, "Reading a collection the cell wrote runs the cell's code.");
    }

    [TestMethod]
    public void ACollectionChangedWhileItIsRead_IsStillSized()
    {
        // A framework collection whose items fail to be read the way they do when another
        // thread adds to the collection part way through.
        var collection = new System.Collections.ObjectModel.Collection<int>(new FailsWhenRead());

        Assert.AreEqual("Count = 3", Describe(collection));
    }

    private static string Describe(object? value) => Verso.Kernels.Debugging.CSharpDebugController.DescribeValue(value);

    private sealed class CountingBag : System.Collections.ICollection
    {
        public int TimesRead { get; private set; }
        public int Count => 2;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public void CopyTo(Array array, int index) => TimesRead++;

        public System.Collections.IEnumerator GetEnumerator()
        {
            TimesRead++;
            return new[] { 1, 2 }.GetEnumerator();
        }
    }

    private sealed class FailsWhenRead : List<int>, IList<int>
    {
        public FailsWhenRead() : base(new[] { 1, 2, 3 }) { }

        IEnumerator<int> IEnumerable<int>.GetEnumerator()
            => throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");
    }

    private async Task<FakeDebugSession> DebugWithBreakpoints(string cell, params int[] lines)
        => (await DebugToResult(cell, lines)).Session;

    private async Task<(FakeDebugSession Session, string? Result)> DebugToResult(string cell, params int[] lines)
    {
        var context = new StubExecutionContext();
        var session = new FakeDebugSession().SetBreakpoints(context.CellId, lines);
        var outputs = await _kernel.DebugAsync(cell, context, session);
        AssertNoError(outputs);
        return (session, outputs.LastOrDefault()?.Content);
    }

    private static string[] VariablesAt(FakeDebugSession session, int line)
        => VariableNames(session.Stops.First(s => s.Frames[0].Line == line));

    private static string[] VariableNames(DebugStop stop)
        => stop.Frames[0].Variables.Select(v => v.Name).ToArray();

    private static DebugVariable Variable(DebugStop stop, string name)
        => stop.Frames[0].Variables.Single(v => v.Name == name);

    private static void AssertNoError(IReadOnlyList<CellOutput> outputs)
        => Assert.IsFalse(outputs.Any(o => o.IsError), outputs.FirstOrDefault(o => o.IsError)?.Content);
}
