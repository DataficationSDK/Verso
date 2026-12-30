using Verso.Kernels;
using Verso.Testing.Fakes;
using Verso.Testing.Stubs;

namespace Verso.Tests.Kernels;

[TestClass]
[DoNotParallelize] // Console.Out is process-wide
public sealed class CSharpKernelIteratorDebugTests
{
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
    public async Task AnIteratorAdvancedByASecondCaller_LeavesThatCallerInTheCallStack()
    {
        var session = await Debug("""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                yield return 2;
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            int Consume(IEnumerator<int> e)
            {
                e.MoveNext();
                return Helper(e.Current);
            }
            var it = Numbers().GetEnumerator();
            it.MoveNext();
            Consume(it)
            """);

        Assert.AreEqual("Helper < Consume < cell", CallStack(session.Stops.Single()));
    }

    [TestMethod]
    public async Task SteppingOverASecondCallersAdvance_StaysOutOfTheIterator()
    {
        var session = await Debug("""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                yield return 2;
            }
            int Consume(IEnumerator<int> e)
            {
                e.MoveNext(); // stop
                var second = e.Current;
                return second;
            }
            var it = Numbers().GetEnumerator();
            it.MoveNext();
            Consume(it)
            """, DebugResumeAction.StepOver);

        CollectionAssert.AreEqual(new[] { "Consume 8", "Consume 9" }, session.Stops.Select(Where).ToArray());
    }

    [TestMethod]
    public async Task DisposingAnUnfinishedIterator_LeavesTheDisposersCallStackAlone()
    {
        var session = await Debug("""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                yield return 2;
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            void Advance(IEnumerator<int> e)
            {
                e.MoveNext();
            }
            int Discard(IEnumerator<int> e)
            {
                e.Dispose();
                return Helper(1);
            }
            var it = Numbers().GetEnumerator();
            Advance(it);
            Discard(it)
            """);

        Assert.AreEqual("Helper < Discard < cell", CallStack(session.Stops.Single()));
    }

    [TestMethod]
    [Timeout(20_000)] // a call stack that loops is never finished being read
    public async Task AnIteratorAdvancedByAnAsyncCallItStarted_KeepsItsOwnCaller()
    {
        var session = await Debug("""
            IEnumerator<int> it = null;
            var gate = new TaskCompletionSource();
            Task pump = null;
            IEnumerable<int> Numbers()
            {
                pump = Pump();
                yield return 1;
                yield return 2; // stop
            }
            async Task Pump()
            {
                await gate.Task;
                it.MoveNext();
                Helper(it.Current);
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            it = Numbers().GetEnumerator();
            it.MoveNext();
            gate.SetResult();
            await pump;
            """);

        CollectionAssert.AreEqual(
            new[] { "Numbers < cell", "Helper < Pump < Numbers < cell" },
            session.Stops.Select(CallStack).ToArray());
    }

    [TestMethod]
    public async Task SteppingOutOfAnIterator_StopsInWhoeverAdvancedIt()
    {
        var session = await Debug("""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                yield return 2; // stop
            }
            int Consume(IEnumerator<int> e)
            {
                e.MoveNext();
                return e.Current;
            }
            var it = Numbers().GetEnumerator();
            it.MoveNext();
            Consume(it)
            """, DebugResumeAction.StepOut);

        CollectionAssert.AreEqual(
            new[] { "Numbers < Consume < cell", "Consume < cell" }, session.Stops.Select(CallStack).ToArray());
        Assert.AreEqual("Consume 9", Where(session.Stops[1]));
    }

    [TestMethod]
    public async Task AnIteratorStartedInOneCell_ShowsTheLaterCellThatAdvancesIt()
    {
        await Debug("""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                yield return 2;
            }
            var it = Numbers().GetEnumerator();
            it.MoveNext();
            """);

        var session = await Debug("""
            int Helper(int v)
            {
                return v + 1; // stop
            }
            it.MoveNext();
            Helper(it.Current)
            """);

        Assert.AreEqual("Helper < cell", CallStack(session.Stops.Single()));
        Assert.AreEqual(6, session.Stops.Single().Frames[1].Line);
    }

    [TestMethod]
    [DataRow("yield break;")]
    [DataRow("throw new Exception();")]
    public async Task AnIteratorThatEndsInASecondCaller_HandsBackToThatCaller(string ending)
    {
        var session = await Debug($$"""
            IEnumerable<int> Numbers()
            {
                yield return 1;
                {{ending}}
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            int Consume(IEnumerator<int> e)
            {
                try { e.MoveNext(); } catch { }
                return Helper(1);
            }
            var it = Numbers().GetEnumerator();
            it.MoveNext();
            Consume(it)
            """);

        Assert.AreEqual("Helper < Consume < cell", CallStack(session.Stops.Single()));
    }

    [TestMethod]
    public async Task AnIteratorInsideAnother_ShowsTheWholeChainThatAdvancesIt()
    {
        var session = await Debug("""
            IEnumerable<int> Inner()
            {
                yield return 1;
                yield return 2; // stop
            }
            IEnumerable<int> Outer()
            {
                foreach (var x in Inner()) yield return x;
            }
            int Consume(IEnumerator<int> e)
            {
                e.MoveNext();
                return e.Current;
            }
            var it = Outer().GetEnumerator();
            it.MoveNext();
            Consume(it)
            """, DebugResumeAction.StepOut);

        CollectionAssert.AreEqual(
            new[] { "Inner < Outer < Consume < cell", "Outer < Consume < cell" },
            session.Stops.Select(CallStack).ToArray());
    }

    [TestMethod]
    public async Task AnAsyncIteratorAdvancedByASecondCaller_ShowsThatCaller()
    {
        var session = await Debug("""
            async IAsyncEnumerable<int> Numbers()
            {
                yield return 1;
                await Task.Yield();
                yield return 2; // stop
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            async Task<int> Consume(IAsyncEnumerator<int> e)
            {
                await e.MoveNextAsync();
                return Helper(e.Current);
            }
            var it = Numbers().GetAsyncEnumerator();
            await it.MoveNextAsync();
            await Consume(it)
            """);

        CollectionAssert.AreEqual(
            new[] { "Numbers < Consume < cell", "Helper < Consume < cell" },
            session.Stops.Select(CallStack).ToArray());
    }

    [TestMethod]
    public async Task BreakingOutOfNestedIterators_KeepsTheOuterOneInTheCallStack()
    {
        var session = await Debug("""
            IEnumerable<int> Inner()
            {
                try
                {
                    yield return 1;
                }
                finally
                {
                    var closed = "inner"; // stop
                }
            }
            IEnumerable<int> Outer()
            {
                try
                {
                    foreach (var x in Inner()) yield return x;
                }
                finally
                {
                    var closed = "outer";
                }
            }
            foreach (var x in Outer()) break;
            """, DebugResumeAction.StepOut);

        CollectionAssert.AreEqual(
            new[] { "Inner < Outer < cell", "Outer < cell" }, session.Stops.Select(CallStack).ToArray());
    }

    [TestMethod]
    public async Task AnIteratorThatEndsInAnAsyncCallItStarted_HandsBackToThatCall()
    {
        var session = await Debug("""
            IEnumerator<int> it = null;
            var gate = new TaskCompletionSource();
            Task pump = null;
            IEnumerable<int> Numbers()
            {
                pump = Pump();
                yield return 1;
            }
            async Task Pump()
            {
                await gate.Task;
                it.MoveNext();
                Helper(1);
            }
            int Helper(int v)
            {
                return v + 1; // stop
            }
            it = Numbers().GetEnumerator();
            it.MoveNext();
            gate.SetResult();
            await pump;
            """);

        Assert.AreEqual("Helper < Pump < Numbers < cell", CallStack(session.Stops.Single()));
    }

    /// <summary>Debugs a cell with a breakpoint on each line marked <c>// stop</c>.</summary>
    private async Task<FakeDebugSession> Debug(string cell, params DebugResumeAction[] answers)
    {
        var context = new StubExecutionContext();
        var marked = cell.Split('\n')
            .Select((text, index) => (text, line: index + 1))
            .Where(l => l.text.Contains("// stop"))
            .Select(l => l.line);
        var session = new FakeDebugSession(answers).SetBreakpoints(context.CellId, marked.ToArray());

        var outputs = await _kernel.DebugAsync(cell, context, session);

        Assert.IsFalse(outputs.Any(o => o.IsError), outputs.FirstOrDefault(o => o.IsError)?.Content);
        return session;
    }

    private static string CallStack(DebugStop stop)
        => string.Join(" < ", stop.Frames.Select(f => f.Name.Length == 0 ? "cell" : f.Name));

    private static string Where(DebugStop stop) => $"{stop.Frames[0].Name} {stop.Frames[0].Line}";
}
