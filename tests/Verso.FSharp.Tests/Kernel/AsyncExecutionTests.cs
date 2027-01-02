using Verso.Abstractions;
using Verso.FSharp.Formatters;
using Verso.FSharp.Kernel;
using Verso.Stubs;
using Verso.Testing.Stubs;

namespace Verso.FSharp.Tests.Kernel;

[TestClass]
public class AsyncExecutionTests
{
    private FSharpKernel _kernel = null!;
    private StubExecutionContext _context = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _kernel = new FSharpKernel();
        await _kernel.InitializeAsync();
        _context = new StubExecutionContext();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _kernel.DisposeAsync();
    }

    [TestMethod]
    public async Task AsyncWorkflow_Evaluates()
    {
        var outputs = await _kernel.ExecuteAsync(
            "async { return 42 } |> Async.RunSynchronously", _context);
        var allText = string.Join(" ", outputs.Select(o => o.Content));
        Assert.IsTrue(allText.Contains("42"), $"Expected '42', got: {allText}");
    }

    [TestMethod]
    public async Task TaskResult_Evaluates()
    {
        var outputs = await _kernel.ExecuteAsync(
            "System.Threading.Tasks.Task.FromResult(99).Result", _context);
        var allText = string.Join(" ", outputs.Select(o => o.Content));
        Assert.IsTrue(allText.Contains("99"), $"Expected '99', got: {allText}");
    }

    [TestMethod]
    public async Task Cancellation_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _context.CancellationToken = cts.Token;

        var ex = await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () =>
        {
            await _kernel.ExecuteAsync("let x = 1", _context);
        });
        Assert.IsInstanceOfType(ex, typeof(OperationCanceledException));
    }

    [TestMethod]
    public async Task ConcurrentExecution_Serialized()
    {
        // Two concurrent executions should be serialized via the semaphore
        var task1 = _kernel.ExecuteAsync("let a = 1", _context);
        var task2 = _kernel.ExecuteAsync("let b = 2", _context);

        var results = await Task.WhenAll(task1, task2);

        // Both should succeed without errors
        Assert.IsFalse(results[0].Any(o => o.IsError), "First execution had errors");
        Assert.IsFalse(results[1].Any(o => o.IsError), "Second execution had errors");
    }

    // A task that had to wait for something is a type derived from Task<T>, where one that never
    // waited is a Task<T> itself. Both have to show their result.
    [DataTestMethod]
    [DataRow("task {\n    do! Task.Delay 50\n    return 42\n}", DisplayName = "waits")]
    [DataRow("task { return 42 }", DisplayName = "never waits")]
    [DataRow("Task.Run(fun () -> 42)", DisplayName = "Task.Run")]
    public async Task TrailingTask_ShowsItsResult(string code)
    {
        var outputs = await _kernel.ExecuteAsync(code, _context);

        Assert.AreEqual(1, outputs.Count, Describe(outputs));
        Assert.IsFalse(outputs[0].IsError, outputs[0].Content);
        Assert.AreEqual("42", outputs[0].Content);
    }

    [TestMethod]
    public async Task TrailingTask_FromTheFramework_ShowsItsResult()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "from the file");

            // Delayed, so that the read has not finished by the time its task is looked at.
            var outputs = await _kernel.ExecuteAsync(
                $"Task.Delay(50).ContinueWith(fun (_: Task) -> File.ReadAllTextAsync(@\"{path}\")).Unwrap()",
                _context);

            Assert.AreEqual(1, outputs.Count, Describe(outputs));
            Assert.AreEqual("from the file", outputs[0].Content);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [DataTestMethod]
    [DataRow("Task.Delay 50", DisplayName = "delay")]
    [DataRow("Task.CompletedTask", DisplayName = "completed task")]
    [DataRow("Task.Run(fun () -> task { do! Task.Delay 50 } :> Task)", DisplayName = "unwrapped task")]
    [DataRow("task { do! Task.Delay 50 }", DisplayName = "unit result")]
    [DataRow("task { return () }", DisplayName = "unit result, never waits")]
    public async Task TrailingTask_WithoutAResult_ShowsNothing(string code)
    {
        var outputs = await _kernel.ExecuteAsync(code, _context);

        Assert.AreEqual(0, outputs.Count, Describe(outputs));
    }

    [DataTestMethod]
    [DataRow("task {\n    do! Task.Delay 50\n    invalidOp \"went wrong\"\n    return 42\n}", DisplayName = "after waiting")]
    [DataRow("task {\n    invalidOp \"went wrong\"\n    return 42\n}", DisplayName = "before waiting")]
    [DataRow("task {\n    do! Task.Delay 50\n    invalidOp \"went wrong\"\n}", DisplayName = "without a result")]
    public async Task TrailingTask_ThatFails_ShowsItsOwnError(string code)
    {
        var outputs = await _kernel.ExecuteAsync(code, _context);

        Assert.AreEqual(1, outputs.Count, Describe(outputs));
        Assert.IsTrue(outputs[0].IsError, outputs[0].Content);
        Assert.AreEqual("InvalidOperationException", outputs[0].ErrorName);
        StringAssert.Contains(outputs[0].Content, "went wrong");
    }

    [TestMethod]
    public async Task TrailingTask_ThatIsCancelled_EndsTheCellAsCancelled()
    {
        await Assert.ThrowsExceptionAsync<OperationCanceledException>(() => _kernel.ExecuteAsync(
            "task {\n    do! Task.Delay 50\n    raise (OperationCanceledException())\n    return 42\n}",
            _context));
    }

    [TestMethod]
    public async Task TrailingTask_ResultIsFormattedLikeAnyOtherValue()
    {
        _context.ExtensionHost = new StubExtensionHostContext(
            () => Array.Empty<ILanguageKernel>(),
            getFormatters: () => new IDataFormatter[] { new FSharpDataFormatter() });

        await _kernel.ExecuteAsync("type Person = { Name: string; Age: int }", _context);
        var plain = await _kernel.ExecuteAsync("{ Name = \"Ada\"; Age = 36 }", _context);
        var fromTask = await _kernel.ExecuteAsync(
            "task {\n    do! Task.Delay 50\n    return { Name = \"Ada\"; Age = 36 }\n}", _context);

        Assert.AreEqual(1, fromTask.Count, Describe(fromTask));
        Assert.AreEqual("text/html", fromTask[0].MimeType);
        Assert.AreEqual(plain.Single().Content, fromTask[0].Content);
    }

    [DataTestMethod]
    [DataRow("task {\n    do! Task.Delay -1\n    return 42\n}", DisplayName = "with a result")]
    [DataRow("Task.Delay -1", DisplayName = "without a result")]
    public async Task TrailingTask_ThatNeverEnds_StopsWhenTheCellIsCancelled(string code)
    {
        var patience = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();
        _context.CancellationToken = cts.Token;

        // The code is evaluated before this returns, so a run that has not completed by then is
        // one that is waiting for the task.
        var run = _kernel.ExecuteAsync(code, _context);
        Assert.IsFalse(run.IsCompleted, "The cell did not wait for its task.");

        cts.Cancel();
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => run.WaitAsync(patience));

        // The kernel is free for the next cell, although the task is still going.
        var outputs = await _kernel.ExecuteAsync("1 + 1", new StubExecutionContext()).WaitAsync(patience);
        Assert.AreEqual("2", outputs.Single().Content);
    }

    [TestMethod]
    public async Task BoundTask_IsNotWaitedFor()
    {
        var outputs = await _kernel.ExecuteAsync(
            "let pending =\n    task {\n        do! Task.Delay -1\n        return 42\n    }", _context)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.AreEqual(0, outputs.Count, Describe(outputs));
        Assert.IsTrue(_context.Variables.TryGet<object>("pending", out var pending));
        Assert.IsFalse(((Task)pending!).IsCompleted);
    }

    private static string Describe(IEnumerable<CellOutput> outputs)
        => string.Join("; ", outputs.Select(o => o.Content));
}
