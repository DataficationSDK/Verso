using System.Text.Json;
using Microsoft.JSInterop;

namespace Verso.Blazor.Shared.Tests;

/// <summary>
/// What becomes of a change that arrives while the editor is still being created. Creating it is
/// a round trip to the browser, and a cell goes on rendering in the meantime: a debugged run
/// steps to another line, a run ends, another client edits the cell. Each test holds the create
/// call open, changes something, and then lets the call finish.
/// </summary>
[TestClass]
public sealed class MonacoEditorCreationTests : BunitTestContext
{
    private const string Created = "var x = 1;\nvar y = 2;\nvar z = 3;";

    private JSRuntimeInvocationHandler _create = null!;

    private IRenderedComponent<MonacoEditor> RenderWithCreatePending(
        Action<ComponentParameterCollectionBuilder<MonacoEditor>>? parameters = null)
    {
        TestContext!.JSInterop.Mode = JSRuntimeMode.Loose;
        _create = TestContext.JSInterop.SetupVoid("versoMonaco.create", _ => true);
        return TestContext.RenderComponent<MonacoEditor>(p =>
        {
            p.Add(e => e.Value, Created)
             .Add(e => e.Language, "csharp")
             .Add(e => e.DebugGutter, true);
            parameters?.Invoke(p);
        });
    }

    // Lets create return and waits until the component has carried on from it. Asking for
    // diagnostics does nothing before then, so the first request that gets through marks the
    // point, and by then whatever the component had to send first has been sent.
    private async Task FinishCreate(IRenderedComponent<MonacoEditor> cut)
    {
        _create.SetVoidResult();
        await Until(cut, async () =>
        {
            await cut.Instance.RefreshDiagnosticsAsync();
            return Calls("refreshDiagnostics").Count > 0;
        });
    }

    // The component carries on by itself once a held call finishes, and the list of calls cannot
    // be read while it is being added to, so it is read where the component runs.
    private static async Task Until(IRenderedComponent<MonacoEditor> cut, Func<Task<bool>> condition)
    {
        var met = false;
        for (var i = 0; i < 1000 && !met; i++)
        {
            await cut.InvokeAsync(async () => met = await condition());
            if (!met) await Task.Delay(5);
        }
        Assert.IsTrue(met, "The editor did not carry on from the call that was held.");
    }

    private IReadOnlyList<JSRuntimeInvocation> Calls(string function)
        => TestContext!.JSInterop.Invocations.Where(i => i.Identifier == "versoMonaco." + function).ToList();

    private string[] SettersCalled()
        => TestContext!.JSInterop.Invocations
            .Select(i => i.Identifier)
            .Where(name => name.StartsWith("versoMonaco.set", StringComparison.Ordinal))
            .ToArray();

    private static int StoppedLine(JSRuntimeInvocation call)
        => JsonDocument.Parse(JsonSerializer.Serialize(call.Arguments[1])).RootElement
            .GetProperty("stoppedLine").GetInt32();

    [TestMethod]
    public async Task StepDuringCreation_MovesTheStoppedLine()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));

        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2));
        await FinishCreate(cut);

        Assert.AreEqual(2, StoppedLine(Calls("setDebugState").Single()));
    }

    [TestMethod]
    public async Task ValueChangedDuringCreation_IsSent()
    {
        var cut = RenderWithCreatePending();

        cut.SetParametersAndRender(p => p.Add(e => e.Value, "var x = 2;"));
        await FinishCreate(cut);

        Assert.AreEqual("var x = 2;", Calls("setValue").Single().Arguments[1]);
    }

    [TestMethod]
    public async Task LanguageChangedDuringCreation_IsSent()
    {
        var cut = RenderWithCreatePending();

        cut.SetParametersAndRender(p => p.Add(e => e.Language, "fsharp"));
        await FinishCreate(cut);

        Assert.AreEqual("fsharp", Calls("setLanguage").Single().Arguments[1]);
    }

    [TestMethod]
    public async Task RunEndingDuringCreation_LiftsTheSuspension()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.DiagnosticsSuspended, true));

        cut.SetParametersAndRender(p => p.Add(e => e.DiagnosticsSuspended, false));
        await FinishCreate(cut);

        Assert.AreEqual(false, Calls("setDiagnosticsSuspended").Single().Arguments[1]);
    }

    [TestMethod]
    public async Task NothingChangedDuringCreation_SendsNothing()
    {
        var cut = RenderWithCreatePending(p => p
            .Add(e => e.Breakpoints, new[] { 1, 3 })
            .Add(e => e.StoppedLine, 1));

        // The cell renders again with the same content, as it does for every output of a run.
        cut.SetParametersAndRender(p => p.Add(e => e.Breakpoints, new List<int> { 1, 3 }));
        await FinishCreate(cut);

        Assert.AreEqual(0, SettersCalled().Length);
    }

    [TestMethod]
    public async Task ChangeUndoneDuringCreation_SendsNothing()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));

        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2).Add(e => e.Value, "var x = 2;"));
        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 1).Add(e => e.Value, Created));
        await FinishCreate(cut);

        Assert.AreEqual(0, SettersCalled().Length);
    }

    [TestMethod]
    public async Task ChangeSentAfterCreation_IsNotRepeated()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));

        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2).Add(e => e.Value, "var x = 2;"));
        await FinishCreate(cut);
        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2).Add(e => e.Value, "var x = 2;"));

        CollectionAssert.AreEqual(new[] { "versoMonaco.setValue", "versoMonaco.setDebugState" }, SettersCalled());
    }

    [TestMethod]
    public async Task TextTypedDuringCreation_IsNotOverwritten()
    {
        // The editor takes text before .NET hears that it exists. Here the parent has not rendered
        // since, so the component still holds the text the editor was created with.
        var cut = RenderWithCreatePending();

        await cut.InvokeAsync(() => cut.Instance.OnContentChanged(Created + "\n// typed"));
        await FinishCreate(cut);

        Assert.AreEqual(0, Calls("setValue").Count);
    }

    [TestMethod]
    public async Task TextTypedAfterTheNotebookChangedIt_IsNotOverwritten()
    {
        // What was typed has replaced the notebook's text by now, so sending the older text
        // would undo it.
        var cut = RenderWithCreatePending();

        cut.SetParametersAndRender(p => p.Add(e => e.Value, "var x = 2;"));
        await cut.InvokeAsync(() => cut.Instance.OnContentChanged(Created + "\n// typed"));
        await FinishCreate(cut);

        Assert.AreEqual(0, Calls("setValue").Count);
    }

    [TestMethod]
    public async Task TextTypedDuringCreation_AndRenderedBack_IsNotSentBack()
    {
        var cut = RenderWithCreatePending();
        var typed = Created + "\n// typed";

        await cut.InvokeAsync(() => cut.Instance.OnContentChanged(typed));
        cut.SetParametersAndRender(p => p.Add(e => e.Value, typed));
        await FinishCreate(cut);

        Assert.AreEqual(0, Calls("setValue").Count);
    }

    [TestMethod]
    public async Task ValueChangedAfterTyping_DuringCreation_IsSent()
    {
        // The notebook's text is the newer of the two, as when another client edits the cell.
        var cut = RenderWithCreatePending();

        await cut.InvokeAsync(() => cut.Instance.OnContentChanged(Created + "\n// typed"));
        cut.SetParametersAndRender(p => p.Add(e => e.Value, "var x = 2;"));
        await FinishCreate(cut);

        Assert.AreEqual("var x = 2;", Calls("setValue").Single().Arguments[1]);
    }

    [TestMethod]
    public async Task ChangeWhileCatchingUp_IsSentOnce()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));
        var setValue = TestContext!.JSInterop.SetupVoid("versoMonaco.setValue", _ => true);

        // The catch-up is waiting for the text to be set, with the stopped line still to send,
        // when the next step arrives.
        cut.SetParametersAndRender(p => p.Add(e => e.Value, "var x = 2;").Add(e => e.StoppedLine, 2));
        await FinishCreate(cut);
        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 3));
        setValue.SetVoidResult();
        await Task.Delay(50);

        string[] setters = null!;
        await cut.InvokeAsync(() => setters = SettersCalled());
        CollectionAssert.AreEqual(new[] { "versoMonaco.setValue", "versoMonaco.setDebugState" }, setters);
        Assert.AreEqual(3, StoppedLine(Calls("setDebugState").Single()));
    }

    [TestMethod]
    public async Task DisposedDuringCreation_SendsNothing()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));
        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2).Add(e => e.Value, "var x = 2;"));

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        await FinishCreate(cut);

        Assert.AreEqual(0, SettersCalled().Length);
    }

    [TestMethod]
    public async Task DisposedWhileCatchingUp_SendsNothingMore()
    {
        // The script side would start keeping state again for an editor that is gone.
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));
        var setValue = TestContext!.JSInterop.SetupVoid("versoMonaco.setValue", _ => true);
        cut.SetParametersAndRender(p => p.Add(e => e.Value, "var x = 2;").Add(e => e.StoppedLine, 2));
        await FinishCreate(cut);

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());
        setValue.SetVoidResult();
        await Task.Delay(50);

        string[] setters = null!;
        await cut.InvokeAsync(() => setters = SettersCalled());
        CollectionAssert.AreEqual(new[] { "versoMonaco.setValue" }, setters);
    }

    [TestMethod]
    public async Task PageGoneWhileCatchingUp_IsNotAnError()
    {
        var cut = RenderWithCreatePending(p => p.Add(e => e.StoppedLine, 1));
        TestContext!.JSInterop.SetupVoid("versoMonaco.setDebugState", _ => true)
            .SetException(new JSDisconnectedException("The page is gone."));

        cut.SetParametersAndRender(p => p.Add(e => e.StoppedLine, 2));
        await FinishCreate(cut);

        Assert.AreEqual(1, Calls("setDebugState").Count);
        Assert.IsFalse(TestContext.Renderer.UnhandledException.IsCompleted);
    }
}
