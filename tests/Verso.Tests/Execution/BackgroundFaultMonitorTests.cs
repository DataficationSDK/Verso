using Verso.Execution;

namespace Verso.Tests.Execution;

/// <summary>
/// Cell code can start work and return before that work finishes. When it then throws, there is no
/// longer a result to carry the failure, and .NET discards an unobserved task exception silently.
/// These cover the per-notebook queue that holds such failures until there is a cell to report them
/// against, and the rules deciding which notebook a fault belongs to.
/// </summary>
[TestClass]
public sealed class BackgroundFaultMonitorTests
{
    [TestInitialize]
    public void Setup()
    {
        // The registry is process-wide, and a notebook another test built and did not dispose
        // would otherwise still be listening when these run.
        BackgroundFaultMonitor.ResetForTesting();
    }

    [TestCleanup]
    public void Cleanup()
    {
        BackgroundFaultMonitor.ResetForTesting();
    }

    // --- faults that are the web front end's own ---

    [TestMethod]
    public void AFaultThrownAndCarriedByTheFrontEnd_IsNotANotebooksFailure()
    {
        // What a closed browser tab leaves behind: the framework's own call back to the page
        // fails, on a task nobody waits for, with nothing but framework beneath it.
        var fault = ThrownFrom("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet");

        Assert.IsTrue(BackgroundFaultMonitor.IsFrontEndPlumbing(fault));
        Assert.IsTrue(BackgroundFaultMonitor.IsFrontEndPlumbing(new AggregateException(fault)),
            "an unobserved task exception arrives wrapped");
    }

    [TestMethod]
    public void AFrontEndFaultReachedThroughTheRestOfTheFramework_IsNotANotebooksFailure()
    {
        // The shape the real one has: the connection's own send fails, called by the circuit,
        // called by the dispatcher that finishes a call from the page, and all of it framework.
        var fault = ThrownFrom(
            ("Microsoft.AspNetCore.SignalR", "ClientProxyExtensions", "SendAsync"),
            ("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet"),
            ("Microsoft.JSInterop.Infrastructure", "DotNetDispatcher", "EndInvokeDotNetAfterTask"),
            ("Microsoft.Extensions.Internal", "Continuation", "Run"),
            ("Microsoft.AspNetCore.Http", "Pipeline", "Next"));

        Assert.AreEqual(5, new System.Diagnostics.StackTrace(fault).GetFrames()
            .Count(f => f.GetMethod()?.DeclaringType?.Namespace?.StartsWith("Microsoft.", StringComparison.Ordinal) == true),
            "every made frame is on the stack");
        Assert.IsTrue(BackgroundFaultMonitor.IsFrontEndPlumbing(new AggregateException(fault)));
    }

    [TestMethod]
    public void AFrontEndFaultWithALibraryBeneathIt_IsStillReported()
    {
        var fault = ThrownFrom(
            ("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet"),
            ("Newtonsoft.Json", "JsonSerializer", "Serialize"),
            ("Microsoft.JSInterop.Infrastructure", "DotNetDispatcher", "EndInvokeDotNetAfterTask"));

        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(fault));
    }

    [TestMethod]
    public void AFrontEndFaultThatWrapsAnother_IsStillReported()
    {
        // Whatever it wraps began somewhere else.
        var fault = ThrownFrom(
            "Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet",
            wrapping: true);

        Assert.IsNotNull(fault.InnerException);
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(fault));
    }

    [TestMethod]
    public void AnUnobservedFrontEndFault_ReachesNoNotebook_AndAnyOtherDoes()
    {
        var sink = new BackgroundFaultSink();
        using var registration = BackgroundFaultMonitor.Register(sink);

        BackgroundFaultMonitor.ReportUnobserved(new AggregateException(
            ThrownFrom("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet")));

        Assert.AreEqual(0, sink.Drain().Count, "the front end's own failure is nobody's");

        BackgroundFaultMonitor.ReportUnobserved(new AggregateException(
            Thrown(() => throw new InvalidOperationException("mine"))));

        Assert.AreEqual(1, sink.Drain().Count, "a failure from anywhere else is still reported");
    }

    [TestMethod]
    public void AFaultFromAnywhereElse_IsStillReported()
    {
        // Thrown by code with no framework name on it, as a cell's own code is.
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(Thrown(() => throw new InvalidOperationException("mine"))));

        // Thrown inside a library, but not the part of the framework that carries the page.
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(ThrownFrom("System.Net.Http", "HttpClient", "Send")));
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(ThrownFrom("Microsoft.AspNetCore.Routing", "Router", "Match")));

        // The client half of the same libraries, which a cell can use to open a connection of its
        // own: a failure there on work the cell did not wait for is the cell's.
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(ThrownFrom("Microsoft.AspNetCore.SignalR.Client", "HubConnection", "StartAsync")));
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(ThrownFrom("Microsoft.AspNetCore.Http.Connections.Client.Internal", "WebSocketsTransport", "StartAsync")));

        // A name that only starts the same way is somebody else's.
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(ThrownFrom("Microsoft.JSInteropHelpers", "Bridge", "Call")));

        // One that never was thrown has no place it came from.
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(new InvalidOperationException("never thrown")));
        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(null));
    }

    [TestMethod]
    public void AFrontEndFaultWithACellsCodeBeneathIt_IsStillReported()
    {
        // The same framework method, reached from code that is not the framework's: whoever
        // called it is who needs to hear about it.
        var thrower = (Action)MethodThatThrows("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet")
            .CreateDelegate(typeof(Action));
        var fault = Thrown(() => thrower());

        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(fault),
            "a frame the framework does not own is beneath it");
    }

    [TestMethod]
    public void AFrontEndFaultAmongOthers_IsStillReported()
    {
        var mixed = new AggregateException(
            ThrownFrom("Microsoft.AspNetCore.Components.Server.Circuits", "RemoteJSRuntime", "EndInvokeDotNet"),
            Thrown(() => throw new InvalidOperationException("mine")));

        Assert.IsFalse(BackgroundFaultMonitor.IsFrontEndPlumbing(mixed));
    }

    private static Exception Thrown(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new AssertFailedException("Nothing was thrown.");
    }

    /// <summary>
    /// An exception thrown by a method of the given name in the given namespace, as the runtime's
    /// own task machinery would call it: through a delegate, with none of this test's code beneath
    /// it on the exception's own stack.
    /// </summary>
    private static Exception ThrownFrom(string @namespace, string type, string method, bool wrapping = false)
        => ThrownFrom(wrapping, (@namespace, type, method));

    /// <summary>
    /// The same, through a chain of such methods: the first one throws, and each of the others
    /// calls the one before it.
    /// </summary>
    private static Exception ThrownFrom(params (string Namespace, string Type, string Method)[] chain)
        => ThrownFrom(false, chain);

    private static Exception ThrownFrom(bool wrapping, params (string Namespace, string Type, string Method)[] chain)
    {
        var thrower = (Action)MethodsThatThrow(wrapping, chain).CreateDelegate(typeof(Action));
        var task = Task.Factory.StartNew(thrower, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
        try
        {
            task.Wait();
        }
        catch (AggregateException ex)
        {
            return ex.InnerException!;
        }

        throw new AssertFailedException("Nothing was thrown.");
    }

    private static System.Reflection.MethodInfo MethodThatThrows(string @namespace, string type, string method)
        => MethodsThatThrow(false, (@namespace, type, method));

    // Real methods in real types of the given namespaces, made at run time. The first one's body
    // throws, each of the others calls the one before it, and the last is what is returned.
    private static System.Reflection.MethodInfo MethodsThatThrow(
        bool wrapping, params (string Namespace, string Type, string Method)[] chain)
    {
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new System.Reflection.AssemblyName("Made." + Guid.NewGuid().ToString("N")),
            System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("m");

        var types = new List<System.Reflection.Emit.TypeBuilder>();
        System.Reflection.MethodInfo? previous = null;
        foreach (var (@namespace, type, method) in chain)
        {
            var made = module.DefineType(
                @namespace + "." + type,
                System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Sealed);
            var builder = made.DefineMethod(
                method,
                System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static,
                typeof(void), Type.EmptyTypes);

            // Each has to stay a frame of its own for the stack to be the one described.
            builder.SetImplementationFlags(
                System.Reflection.MethodImplAttributes.NoInlining | System.Reflection.MethodImplAttributes.NoOptimization);

            var body = builder.GetILGenerator();
            if (previous is null)
            {
                if (wrapping)
                {
                    body.Emit(System.Reflection.Emit.OpCodes.Ldstr, "wrapped");
                    body.Emit(System.Reflection.Emit.OpCodes.Newobj, typeof(Exception).GetConstructor(Type.EmptyTypes)!);
                    body.Emit(System.Reflection.Emit.OpCodes.Newobj,
                        typeof(InvalidOperationException).GetConstructor(new[] { typeof(string), typeof(Exception) })!);
                }
                else
                {
                    body.Emit(System.Reflection.Emit.OpCodes.Newobj, typeof(NullReferenceException).GetConstructor(Type.EmptyTypes)!);
                }

                body.Emit(System.Reflection.Emit.OpCodes.Throw);
            }
            else
            {
                body.Emit(System.Reflection.Emit.OpCodes.Call, previous);
                body.Emit(System.Reflection.Emit.OpCodes.Ret);
            }

            types.Add(made);
            previous = builder;
        }

        System.Reflection.MethodInfo? last = null;
        for (var i = 0; i < types.Count; i++)
            last = types[i].CreateType().GetMethod(chain[i].Method)!;

        return last!;
    }

    // --- the queue itself ---

    [TestMethod]
    public void Drain_WithNothingRecorded_ReturnsEmpty()
    {
        Assert.AreEqual(0, new BackgroundFaultSink().Drain().Count);
    }

    [TestMethod]
    public void Drain_ReportsARecordedFaultAsAFailure()
    {
        var sink = new BackgroundFaultSink();
        sink.Record("Unhandled exception in background work", new InvalidOperationException("late failure"));

        var outputs = sink.Drain();

        Assert.AreEqual(1, outputs.Count);
        Assert.IsTrue(outputs[0].IsError, "a background failure has to fail the cell it lands on");
        Assert.AreEqual("BackgroundFailure", outputs[0].ErrorName);
        StringAssert.Contains(outputs[0].Content, "late failure");

        // The text says where it came from, because the cell it is attached to may not be the
        // cell that caused it.
        StringAssert.Contains(outputs[0].Content, "background work");
    }

    [TestMethod]
    public void Drain_EmptiesTheQueue()
    {
        var sink = new BackgroundFaultSink();
        sink.Record("Unhandled exception in background work", new Exception("once"));

        Assert.AreEqual(1, sink.Drain().Count);
        Assert.AreEqual(0, sink.Drain().Count, "a fault must not be reported twice");
    }

    [TestMethod]
    public void Drain_SaysHowManyWereDiscarded()
    {
        var sink = new BackgroundFaultSink();

        // The cap drops the oldest first, and the oldest is often the one that explains the rest,
        // so a partial list has to admit that it is one.
        for (var i = 0; i < 130; i++)
            sink.Record("Unhandled exception in background work", new Exception($"failure {i}"));

        var outputs = sink.Drain();

        Assert.AreEqual(101, outputs.Count, "the cap holds 100, plus the line accounting for the rest");
        StringAssert.Contains(outputs[0].Content, "30");
        Assert.IsFalse(outputs.Any(o => o.Content.Contains("failure 0")), "the oldest go first");

        Assert.AreEqual(0, sink.Drain().Count, "the count resets with the queue");
    }

    [TestMethod]
    public void Record_WithNoException_StillReportsSomething()
    {
        var sink = new BackgroundFaultSink();
        sink.Record("Unhandled exception on a background thread", exception: null);

        var outputs = sink.Drain();

        Assert.AreEqual(1, outputs.Count);
        Assert.IsTrue(outputs[0].IsError);
    }

    // --- attribution ---

    [TestMethod]
    public void Record_GoesToTheOnlyNotebookThatIsRunning()
    {
        var running = new BackgroundFaultSink();
        var idle = new BackgroundFaultSink();

        using var runningRegistration = BackgroundFaultMonitor.Register(running);
        using var idleRegistration = BackgroundFaultMonitor.Register(idle);

        using (running.BeginExecution())
        {
            BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("theirs"));
        }

        Assert.AreEqual(1, running.Drain().Count);
        Assert.AreEqual(0, idle.Drain().Count, "a notebook that was not running cannot have caused it");
    }

    [TestMethod]
    public void Record_WithNothingRunning_ReachesEveryNotebook()
    {
        var first = new BackgroundFaultSink();
        var second = new BackgroundFaultSink();

        using var firstRegistration = BackgroundFaultMonitor.Register(first);
        using var secondRegistration = BackgroundFaultMonitor.Register(second);

        BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("unowned"));

        // Nothing says which notebook this belongs to, and a failure nobody is told about is worse
        // than one reported in more places than it happened.
        Assert.AreEqual(1, first.Drain().Count);
        Assert.AreEqual(1, second.Drain().Count);
    }

    [TestMethod]
    public void Record_WithSeveralRunning_ReachesEveryNotebook()
    {
        var first = new BackgroundFaultSink();
        var second = new BackgroundFaultSink();

        using var firstRegistration = BackgroundFaultMonitor.Register(first);
        using var secondRegistration = BackgroundFaultMonitor.Register(second);

        using (first.BeginExecution())
        using (second.BeginExecution())
        {
            BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("ambiguous"));
        }

        Assert.AreEqual(1, first.Drain().Count);
        Assert.AreEqual(1, second.Drain().Count);
    }

    [TestMethod]
    public void Record_AfterANotebookCloses_DoesNotReachIt()
    {
        var closed = new BackgroundFaultSink();
        var open = new BackgroundFaultSink();

        var closedRegistration = BackgroundFaultMonitor.Register(closed);
        using var openRegistration = BackgroundFaultMonitor.Register(open);

        closedRegistration.Dispose();
        BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("after"));

        Assert.AreEqual(0, closed.Drain().Count, "a closed notebook has no cell left to report against");
        Assert.AreEqual(1, open.Drain().Count);
    }

    [TestMethod]
    public void Record_WithNoNotebookOpen_IsHeldForTheHost()
    {
        BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("hostless"));

        var outputs = BackgroundFaultMonitor.Drain();

        Assert.AreEqual(1, outputs.Count);
        StringAssert.Contains(outputs[0].Content, "hostless");
    }

    [TestMethod]
    public void BeginExecution_IsCounted()
    {
        var sink = new BackgroundFaultSink();
        Assert.IsFalse(sink.IsExecuting);

        var outer = sink.BeginExecution();
        var inner = sink.BeginExecution();

        inner.Dispose();
        Assert.IsTrue(sink.IsExecuting, "one cell finishing does not mean the notebook is idle");

        outer.Dispose();
        Assert.IsFalse(sink.IsExecuting);
    }

    [TestMethod]
    public void Install_IsIdempotent()
    {
        // Every host calls this without coordinating, so calling it repeatedly must not stack
        // handlers and report the same fault several times.
        BackgroundFaultMonitor.Install();
        BackgroundFaultMonitor.Install();
        BackgroundFaultMonitor.Install();

        var sink = new BackgroundFaultSink();
        using var registration = BackgroundFaultMonitor.Register(sink);

        BackgroundFaultMonitor.Record("Unhandled exception in background work", new Exception("single"));

        Assert.AreEqual(1, sink.Drain().Count);
    }
}
