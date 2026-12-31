using Microsoft.AspNetCore.Components.Web;

namespace Verso.Blazor.Shared.Tests;

[TestClass]
public sealed class CellTests : BunitTestContext
{
    private FakeNotebookService _service = default!;

    [TestInitialize]
    public void Setup()
    {
        _service = new FakeNotebookService { IsLoaded = true };
        TestContext!.Services.AddSingleton<INotebookService>(_service);
    }

    [TestMethod]
    public void CssClass_ReflectsIsSelected()
    {
        var cell = CreateCodeCell("var x = 1;");

        var cut = RenderCell(cell, isSelected: true);

        Assert.IsTrue(cut.Markup.Contains("verso-cell--selected") || cut.Markup.Contains("selected"));
    }

    [TestMethod]
    public void CssClass_ReflectsNotSelected()
    {
        var cell = CreateCodeCell("var x = 1;");

        var cut = RenderCell(cell, isSelected: false);

        Assert.IsFalse(cut.Markup.Contains("verso-cell--selected"));
    }

    [TestMethod]
    public void CssClass_ReflectsIsExecuting()
    {
        var cell = CreateCodeCell("var x = 1;");

        var cut = RenderCell(cell, isExecuting: true);

        Assert.IsTrue(cut.Markup.Contains("executing") || cut.Markup.Contains("spinner") || cut.Markup.Contains("verso-spinner"));
    }

    [TestMethod]
    public void CellIndex_Displayed()
    {
        var cell = CreateCodeCell("code");

        var cut = RenderCell(cell, index: 3);

        Assert.IsTrue(cut.Markup.Contains("3"));
    }

    [TestMethod]
    public void MoveUp_Hidden_WhenFirstCell()
    {
        var cell = CreateCodeCell("first");

        var cut = RenderCell(cell, index: 0);

        var moveUpBtns = cut.FindAll("button[data-verso-tip='Move Up']");
        Assert.AreEqual(0, moveUpBtns.Count);
    }

    [TestMethod]
    public void MoveUp_Visible_WhenNotFirstCell()
    {
        var cell = CreateCodeCell("second");

        var cut = RenderCell(cell, index: 1);

        var moveUpBtns = cut.FindAll("button[data-verso-tip='Move Up']");
        Assert.IsTrue(moveUpBtns.Count > 0);
    }

    [TestMethod]
    public void MoveDown_Hidden_WhenLastCell()
    {
        var cell = CreateCodeCell("last");

        var cut = RenderCell(cell, index: 0, isLast: true);

        var moveDownBtns = cut.FindAll("button[data-verso-tip='Move Down']");
        Assert.AreEqual(0, moveDownBtns.Count);
    }

    [TestMethod]
    public void MoveDown_Visible_WhenNotLastCell()
    {
        var cell = CreateCodeCell("middle");

        var cut = RenderCell(cell, index: 0, isLast: false);

        var moveDownBtns = cut.FindAll("button[data-verso-tip='Move Down']");
        Assert.IsTrue(moveDownBtns.Count > 0);
    }

    [TestMethod]
    public void RunButton_DisabledDuringExecution()
    {
        var cell = CreateCodeCell("running");

        var cut = RenderCell(cell, isExecuting: true);

        // For kernels that support cancellation (csharp does), the Run button
        // is replaced by a Stop button while executing. Otherwise it remains
        // visible but disabled.
        var stopBtn = cut.FindAll("button[data-verso-tip='Stop']");
        if (stopBtn.Count > 0)
        {
            Assert.IsFalse(stopBtn[0].HasAttribute("disabled"));
        }
        else
        {
            var runBtn = cut.FindAll("button[data-verso-tip='Run']");
            Assert.IsTrue(runBtn.Count > 0);
            Assert.IsTrue(runBtn[0].HasAttribute("disabled"));
        }
    }

    [TestMethod]
    public void RunButton_EnabledWhenNotExecuting()
    {
        var cell = CreateCodeCell("ready");

        var cut = RenderCell(cell, isExecuting: false);

        var runBtn = cut.FindAll("button[data-verso-tip='Run']");
        Assert.IsTrue(runBtn.Count > 0);
        Assert.IsFalse(runBtn[0].HasAttribute("disabled"));
    }

    [TestMethod]
    public void Outputs_Rendered_WhenPresent()
    {
        var cell = CreateCodeCell("print('hello')");
        cell.Outputs.Add(new CellOutput("text/plain", "hello"));

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("hello"));
    }

    [TestMethod]
    public void ErrorOutput_RenderedWithErrorClass()
    {
        var cell = CreateCodeCell("throw new Exception();");
        cell.Outputs.Add(new CellOutput("text/plain", "NullReferenceException",
            IsError: true, ErrorName: "NullReferenceException"));

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("error") || cut.Markup.Contains("Error"));
        Assert.IsTrue(cut.Markup.Contains("NullReferenceException"));
    }

    [TestMethod]
    public void HtmlOutput_RenderedAsMarkup()
    {
        var cell = CreateCodeCell("display(html)");
        cell.Outputs.Add(new CellOutput("text/html", "<b>bold text</b>"));

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("<b>bold text</b>"));
    }

    [TestMethod]
    public void DuplicateHtmlOutputs_RenderWithoutKeyCollision()
    {
        // Two value-equal outputs in one cell (e.g. #!import --show-output where two imported
        // cells produce the same result table) must not collide on @key: CellOutput is a record
        // with value equality, and a duplicate key throws in the render tree diff and kills the
        // circuit, leaving the notebook stuck in the running state.
        var cell = CreateCodeCell("#!import ImportCall.verso --show-output");
        cell.Outputs.Add(new CellOutput("text/html", "<table><tr><td>same</td></tr></table>"));

        var cut = RenderCell(cell);

        cell.Outputs.Add(new CellOutput("text/html", "<table><tr><td>same</td></tr></table>"));
        cut.Render(); // re-render with the duplicate present; must not throw

        Assert.AreEqual(2, cut.FindAll(".verso-output--html").Count);
    }

    [TestMethod]
    public void ErrorOutput_ShowsStackTrace()
    {
        var cell = CreateCodeCell("fail");
        cell.Outputs.Add(new CellOutput("text/plain", "Error occurred",
            IsError: true, ErrorName: "Exception", ErrorStackTrace: "at Line 1"));

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("at Line 1"));
    }

    [TestMethod]
    public void DeleteButton_Present()
    {
        var cell = CreateCodeCell("code");

        var cut = RenderCell(cell);

        var deleteBtns = cut.FindAll("button[data-verso-tip='Delete']");
        Assert.IsTrue(deleteBtns.Count > 0);
    }

    [TestMethod]
    public void LanguageLabel_ShownForCodeCells()
    {
        var cell = CreateCodeCell("code");
        cell.Language = "csharp";

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("C#"));
    }

    [TestMethod]
    public void RenderOnlyCell_Deselected_ShowsRenderedOutput()
    {
        // A deselected Markdown cell shows its rendered output (preview mode).
        var cell = CreateMarkdownCell("# Heading");
        cell.Outputs.Add(new CellOutput("text/html", "<em>rendered-md</em>"));

        var cut = RenderCell(cell, isSelected: false, collapsesInput: true);

        Assert.IsTrue(cut.Markup.Contains("<em>rendered-md</em>"),
            "A deselected render-only cell should show its rendered output.");
    }

    [TestMethod]
    public void RenderOnlyCell_Selected_HidesOutput_ShowsEditorOnly()
    {
        // Selecting a Markdown cell enters edit mode: only the editor shows, not the
        // rendered output, matching Jupyter/Polyglot.
        var cell = CreateMarkdownCell("# Heading");
        cell.Outputs.Add(new CellOutput("text/html", "<em>rendered-md</em>"));

        var cut = RenderCell(cell, isSelected: true, collapsesInput: true);

        Assert.IsFalse(cut.Markup.Contains("<em>rendered-md</em>"),
            "A render-only cell being edited should not show its rendered output alongside the editor.");
    }

    [TestMethod]
    public void CodeCell_Selected_StillShowsOutput()
    {
        // Code cell output is independent of selection and always shows.
        var cell = CreateCodeCell("print('x')");
        cell.Outputs.Add(new CellOutput("text/plain", "code-output"));

        var cut = RenderCell(cell, isSelected: true, collapsesInput: false);

        Assert.IsTrue(cut.Markup.Contains("code-output"),
            "A code cell's output should remain visible while it is selected.");
    }

    [TestMethod]
    public void CodeCell_EditingLayout_MountsEditor()
    {
        // The default fake layout advertises CellEdit, so an editable code cell mounts its editor.
        var cell = CreateCodeCell("var x = 1;");

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.FindAll(".verso-cell-editor").Count > 0,
            "An editing layout should mount the code editor.");
    }

    [TestMethod]
    public void CodeCell_DisplayOnlyLayout_OmitsEditor()
    {
        // A read-only display layout (Presentation, Dashboard) advertises no CellEdit capability
        // and hides the editor with CSS anyway, so the cell should not mount a Monaco editor at all.
        _service.LayoutCapabilities = LayoutCapabilities.None;
        var cell = CreateCodeCell("var x = 1;");

        var cut = RenderCell(cell);

        Assert.AreEqual(0, cut.FindAll(".verso-cell-editor").Count,
            "A read-only display layout should not mount the code editor.");
    }

    [TestMethod]
    public void CodeCell_DisplayOnlyLayout_StillShowsOutput()
    {
        // Suppressing the editor must not suppress the output the reader came to see.
        _service.LayoutCapabilities = LayoutCapabilities.None;
        var cell = CreateCodeCell("print('x')");
        cell.Outputs.Add(new CellOutput("text/plain", "code-output"));

        var cut = RenderCell(cell);

        Assert.IsTrue(cut.Markup.Contains("code-output"),
            "A code cell's output should remain visible in a read-only display layout.");
        Assert.AreEqual(0, cut.FindAll(".verso-cell-editor").Count);
    }

    [TestMethod]
    public void WidgetOutput_SurvivesTheExecutionCountArriving()
    {
        // A widget output is a live frame rather than markup, so rebuilding it reloads the
        // document and draws the chart a second time, which is the flash this guards against.
        // Run All delivers a cell's outputs before its execution count, so a render lands with
        // the frame already up and the count still unset; nothing about the output changed
        // between the two, and the frame has to survive it.
        TestContext!.JSInterop.Setup<int?>("versoWidget.mount", _ => true).SetResult(1);
        TestContext.JSInterop.SetupVoid("versoWidget.detach", _ => true);

        var cell = CreateCodeCell("chart");
        cell.Outputs.Add(new CellOutput(CellOutput.WidgetMimeType, "<html><body>chart</body></html>"));

        var cut = RenderCell(cell);
        Assert.AreEqual(1, TestContext.JSInterop.Invocations["versoWidget.mount"].Count);

        cell.ExecutionCount = 1;
        cut.SetParametersAndRender(p => p.Add(c => c.CellData, cell));

        Assert.AreEqual(
            1,
            TestContext.JSInterop.Invocations["versoWidget.mount"].Count,
            "the widget was mounted a second time, so its document reloaded and redrew");
    }

    [TestMethod]
    public void WidgetOutput_IsRebuilt_WhenTheDocumentItselfChanges()
    {
        // The other side of the same coin. A frame shows a new document only by being built again,
        // so a re-run that produced different output must not be suppressed along with the flash.
        TestContext!.JSInterop.Setup<int?>("versoWidget.mount", _ => true).SetResult(1);
        TestContext.JSInterop.SetupVoid("versoWidget.detach", _ => true);

        var cell = CreateCodeCell("chart");
        cell.Outputs.Add(new CellOutput(CellOutput.WidgetMimeType, "<html><body>first</body></html>"));

        var cut = RenderCell(cell);
        Assert.AreEqual(1, TestContext.JSInterop.Invocations["versoWidget.mount"].Count);

        cell.Outputs[0] = new CellOutput(CellOutput.WidgetMimeType, "<html><body>second</body></html>");
        cell.ExecutionCount = 2;
        cut.SetParametersAndRender(p => p.Add(c => c.CellData, cell));

        Assert.AreEqual(
            2,
            TestContext.JSInterop.Invocations["versoWidget.mount"].Count,
            "a re-run's own document never reached the frame");
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static CellModel CreateCodeCell(string source)
    {
        return new CellModel
        {
            Id = Guid.NewGuid(),
            Type = "code",
            Language = "csharp",
            Source = source
        };
    }

    private static CellModel CreateMarkdownCell(string source)
    {
        return new CellModel
        {
            Id = Guid.NewGuid(),
            Type = "markdown",
            Source = source
        };
    }

    [TestMethod]
    public void CellToolbar_QueriesEnabledStates_OnlyWhenInputsChange()
    {
        // A non-hardcoded cell-toolbar action (like the built-in Clear Output) opens the enabled-state
        // path; run-cell is hardcoded and would not.
        _service.ToolbarActions.Add(new ToolbarActionInfo(
            "verso.action.clear-cell-output", "Clear Output", null, ToolbarPlacement.CellToolbar, 31));
        _service.ActionEnabledStates["verso.action.clear-cell-output"] = true;

        var cell = CreateCodeCell("var x = 1;");
        var cut = RenderCell(cell);

        // Initial render queries the host exactly once.
        Assert.AreEqual(1, _service.GetActionEnabledStatesCallCount);

        // Re-supplying identical parameters (what the parent does on every whole-notebook re-render,
        // e.g. once per streamed output during Run All) must not re-query the host.
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, false));
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, false));
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, false));
        Assert.AreEqual(1, _service.GetActionEnabledStatesCallCount);

        // Changing an input that affects enablement (selection) re-queries exactly once more.
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, true));
        Assert.AreEqual(2, _service.GetActionEnabledStatesCallCount);
    }

    [TestMethod]
    public void NonEditableCell_AutoRenders_Once_AcrossReRenders()
    {
        // Loose JS interop so the non-editable cell's OnAfterRender lifecycle runs without stubbing
        // every JS call; the auto-render path under test is pure C#.
        TestContext!.JSInterop.Mode = JSRuntimeMode.Loose;

        var cell = CreateCodeCell(string.Empty);
        var runCount = 0;

        var cut = RenderComponent<Cell>(p => p
            .Add(c => c.CellData, cell)
            .Add(c => c.IsEditable, false)
            .Add(c => c.OnRunCell, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<Guid>(this, _ => runCount++)));

        // A non-editable cell with no outputs (e.g. the parameters form) auto-renders exactly once on open.
        Assert.AreEqual(1, runCount);

        // Re-renders that occur before the first output arrives (outputs still empty, and a render-only
        // cell never reports an executing state) must NOT re-trigger execution; otherwise the cell spins
        // and can lock the UI. This is the regression the issue #83 fixes must not introduce.
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, false));
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, true));
        cut.SetParametersAndRender(p => p.Add(c => c.IsSelected, false));
        Assert.AreEqual(1, runCount);
    }

    [TestMethod]
    public void CellToolbar_RequeriesEnabledStates_WhenHostSideStateChanges()
    {
        _service.ToolbarActions.Add(new ToolbarActionInfo(
            "verso.action.clear-cell-output", "Clear Output", null, ToolbarPlacement.CellToolbar, 31));
        _service.ActionEnabledStates["verso.action.clear-cell-output"] = true;

        var cell = CreateCodeCell("var x = 1;");
        var cut = RenderCell(cell);
        Assert.AreEqual(1, _service.GetActionEnabledStatesCallCount);

        // An extension's IsEnabled predicate can depend on host-side state (variables, other
        // cells, kernel), so these events must re-query even though none of this cell's own
        // render inputs changed and no parent re-render is guaranteed to follow.
        _service.RaiseVariablesChanged();
        cut.WaitForAssertion(() => Assert.AreEqual(2, _service.GetActionEnabledStatesCallCount));

        _service.RaiseKernelRestarted();
        cut.WaitForAssertion(() => Assert.AreEqual(3, _service.GetActionEnabledStatesCallCount));

        _service.RaiseExtensionStatusChanged();
        cut.WaitForAssertion(() => Assert.AreEqual(4, _service.GetActionEnabledStatesCallCount));
    }

    [TestMethod]
    public void CellToolbar_RequeriesEnabledStates_WhenCellLanguageChanges()
    {
        _service.ToolbarActions.Add(new ToolbarActionInfo(
            "verso.action.clear-cell-output", "Clear Output", null, ToolbarPlacement.CellToolbar, 31));
        _service.ActionEnabledStates["verso.action.clear-cell-output"] = true;

        var cell = CreateCodeCell("var x = 1;");
        var cut = RenderCell(cell);
        Assert.AreEqual(1, _service.GetActionEnabledStatesCallCount);

        // Language-specific actions change availability with the cell language. The CellData
        // reference stays the same, so only the language field distinguishes the signatures.
        cell.Language = "python";
        cut.SetParametersAndRender(p => p.Add(c => c.CellData, cell));
        Assert.AreEqual(2, _service.GetActionEnabledStatesCallCount);
    }

    [TestMethod]
    public async Task Diagnostics_MasksLeadingMagicLines_AndMapsResult()
    {
        _service.DiagnosticsResult = new DiagnosticsResultDto(new[]
        {
            new DiagnosticItemDto("Error", "Cannot convert", 2, 8, 2, 14, "CS0029")
        });
        var cell = CreateCodeCell("");
        var cut = RenderCell(cell);
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetDiagnostics("#!time\n\nint x = \"text\";\n#!not-leading"));

        // The magic line is blanked, not removed, so line 2 in the reply is still line 2 in the
        // editor. Only leading magic lines are touched, as in the execution pipeline.
        Assert.AreEqual(1, _service.DiagnosticsRequests.Count);
        Assert.AreEqual(cell.Id, _service.DiagnosticsRequests[0].CellId);
        Assert.AreEqual("\n\nint x = \"text\";\n#!not-leading", _service.DiagnosticsRequests[0].Code);

        var json = System.Text.Json.JsonSerializer.Serialize(result);
        StringAssert.Contains(json, "\"source\":\"C#\"");
        StringAssert.Contains(json, "\"severity\":\"Error\"");
        StringAssert.Contains(json, "\"startLine\":2");
        StringAssert.Contains(json, "\"startColumn\":8");
        StringAssert.Contains(json, "\"code\":\"CS0029\"");
    }

    [TestMethod]
    public async Task SemanticTokens_MasksLeadingMagicLines_AndMapsResult()
    {
        _service.SemanticTokensResult = new SemanticTokensResultDto(new[]
        {
            new SemanticTokenItemDto(2, 4, 5, "variable", new[] { "mutable" }),
            new SemanticTokenItemDto(2, 12, 1, "function", null),
        });
        var cell = CreateCodeCell("");
        var cut = RenderCell(cell);
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetSemanticTokens("#!time\n\nlet mutable count = f 1"));

        Assert.AreEqual(1, _service.SemanticTokensRequests.Count);
        Assert.AreEqual(cell.Id, _service.SemanticTokensRequests[0].CellId);
        Assert.AreEqual("\n\nlet mutable count = f 1", _service.SemanticTokensRequests[0].Code);

        var json = System.Text.Json.JsonSerializer.Serialize(result);
        StringAssert.Contains(json, "{\"line\":2,\"startColumn\":4,\"length\":5,\"type\":\"variable\",\"modifiers\":[\"mutable\"]}");
        StringAssert.Contains(json, "\"type\":\"function\"");
    }

    [TestMethod]
    public async Task SemanticTokens_ServiceReturnsNull_ReturnsNull()
    {
        _service.SemanticTokensResult = null;
        var cut = RenderCell(CreateCodeCell(""));
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetSemanticTokens("let x = 1"));

        Assert.IsNull(result, "A failed request keeps the editor's colors, so it must stay null.");
    }

    [TestMethod]
    public async Task Diagnostics_ServiceReturnsNull_ReturnsNull()
    {
        _service.DiagnosticsResult = null;
        var cut = RenderCell(CreateCodeCell(""));
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetDiagnostics("var x = 1;"));

        Assert.IsNull(result, "A failed request keeps the editor's markers, so it must stay null.");
    }

    [TestMethod]
    public void Diagnostics_SuspendedWhileNotebookExecutes()
    {
        var cut = RenderCell(CreateCodeCell("var x = 1;"));
        Assert.IsFalse(cut.FindComponent<MonacoEditor>().Instance.DiagnosticsSuspended);

        cut.SetParametersAndRender(p => p.Add(c => c.IsNotebookExecuting, true));

        Assert.IsTrue(cut.FindComponent<MonacoEditor>().Instance.DiagnosticsSuspended);
    }

    [TestMethod]
    public void Diagnostics_RefreshedWhenOwnRunCompletes()
    {
        var cut = RenderCell(CreateCodeCell("var x = 1;"), isExecuting: true, editorCreated: true);
        Assert.AreEqual(0, RefreshAfterRunCallCount());

        cut.SetParametersAndRender(p => p.Add(c => c.IsExecuting, false));

        Assert.AreEqual(1, RefreshAfterRunCallCount());
    }

    [TestMethod]
    public void Diagnostics_RefreshedWhenExecutionCountMovesUnseen()
    {
        // In the VS Code webview a quick cell's executing and executed notifications are both
        // handled before the next render, so the cell is never rendered as executing.
        var cell = CreateCodeCell("var x = 1;");
        var cut = RenderCell(cell, editorCreated: true);
        Assert.AreEqual(0, RefreshAfterRunCallCount());

        cell.ExecutionCount = 1;
        cut.SetParametersAndRender(p => p.Add(c => c.CellData, cell));

        Assert.AreEqual(1, RefreshAfterRunCallCount());
    }

    [TestMethod]
    public void Diagnostics_NotRefreshedWhenARestartClearsTheCount()
    {
        var cell = CreateCodeCell("var x = 1;");
        cell.ExecutionCount = 3;
        var cut = RenderCell(cell, editorCreated: true);

        cell.ExecutionCount = null;
        cut.SetParametersAndRender(p => p.Add(c => c.CellData, cell));

        Assert.AreEqual(0, RefreshAfterRunCallCount());
    }

    [TestMethod]
    public void Diagnostics_ClearedOnKernelRestart()
    {
        var cut = RenderCell(CreateCodeCell("var x = 1;"), editorCreated: true);

        _service.RaiseKernelRestarted();

        cut.WaitForAssertion(() => Assert.AreEqual(1,
            TestContext!.JSInterop.Invocations.Count(i => i.Identifier == "versoMonaco.clearDiagnostics")));
    }

    [TestMethod]
    public void Diagnostics_ClearedWhenAnotherKernelRestarts()
    {
        // In VS Code a restart respawns the whole host, and a variable a SQL or HTTP cell reads may
        // be gone with it, so every cell clears whichever kernel restarted.
        var cut = RenderCell(CreateCodeCell("var x = 1;"), editorCreated: true);

        _service.RaiseKernelRestarted("python");

        cut.WaitForAssertion(() => Assert.AreEqual(1,
            TestContext!.JSInterop.Invocations.Count(i => i.Identifier == "versoMonaco.clearDiagnostics")));
    }

    [TestMethod]
    public async Task Diagnostics_HtmlCell_IsSentToTheService()
    {
        // HTML and Mermaid cells run on a kernel of their own that reports unresolved variables.
        _service.DiagnosticsResult = new DiagnosticsResultDto(Array.Empty<DiagnosticItemDto>());
        var cell = new CellModel { Id = Guid.NewGuid(), Type = "html", Language = "html", Source = "" };
        var cut = RenderCell(cell);
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        await cut.InvokeAsync(() => editor.GetDiagnostics("<p>@name</p>"));

        Assert.AreEqual(1, _service.DiagnosticsRequests.Count);
        Assert.AreEqual(cell.Id, _service.DiagnosticsRequests[0].CellId);
    }

    [TestMethod]
    public async Task Diagnostics_CodeCellWithoutLanguage_IsSentToTheService()
    {
        // A cell with no language runs on the notebook's default kernel.
        _service.DiagnosticsResult = new DiagnosticsResultDto(Array.Empty<DiagnosticItemDto>());
        var cell = new CellModel { Id = Guid.NewGuid(), Type = "code", Language = null, Source = "" };
        var cut = RenderCell(cell);
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetDiagnostics("var x = 1;"));

        Assert.AreEqual(1, _service.DiagnosticsRequests.Count);
        StringAssert.Contains(System.Text.Json.JsonSerializer.Serialize(result), "\"source\":\"C#\"");
    }

    [TestMethod]
    public async Task Diagnostics_MarkdownCell_IsNotSent()
    {
        var cell = new CellModel { Id = Guid.NewGuid(), Type = "markdown", Source = "" };
        var cut = RenderCell(cell, isSelected: true);
        var editor = cut.FindComponent<MonacoEditor>().Instance;

        var result = await cut.InvokeAsync(() => editor.GetDiagnostics("# Title"));

        Assert.AreEqual(0, _service.DiagnosticsRequests.Count);
        StringAssert.Contains(System.Text.Json.JsonSerializer.Serialize(result), "\"items\":[]");
    }

    private int RefreshAfterRunCallCount()
        => TestContext!.JSInterop.Invocations.Count(i => i.Identifier == "versoMonaco.refreshAfterRun");

    // --- Type and language menus ---

    [DataTestMethod]
    [DataRow("type")]
    [DataRow("lang")]
    public async Task Menu_StaysOpen_WhenFocusMovesFromItsBadgeToAnOption(string menu)
    {
        var cut = RenderCell(CreateCodeCell("var x = 1;"));
        cut.Find($".verso-cell-{menu}-badge").Click();

        // What the browser reports when an option is pressed: focus leaves the badge, then lands
        // on the option. The button may be held for any length of time after that.
        var leaving = cut.Find($".verso-cell-{menu}-badge").FocusOutAsync(new FocusEventArgs());
        await cut.Find($".verso-cell-{menu}-option").FocusInAsync(new FocusEventArgs());
        await leaving;

        Assert.AreEqual(1, cut.FindAll($".verso-cell-{menu}-popup").Count,
            "The menu should outlive the move, or the option is gone before the button comes up.");
    }

    [DataTestMethod]
    [DataRow("type")]
    [DataRow("lang")]
    public async Task Menu_Closes_WhenFocusLeavesIt(string menu)
    {
        var cut = RenderCell(CreateCodeCell("var x = 1;"));
        cut.Find($".verso-cell-{menu}-badge").Click();

        // Onto an option first, so that leaving from inside the menu is covered too.
        var toOption = cut.Find($".verso-cell-{menu}-badge").FocusOutAsync(new FocusEventArgs());
        await cut.Find($".verso-cell-{menu}-option").FocusInAsync(new FocusEventArgs());
        await toOption;
        await cut.Find($".verso-cell-{menu}-option").FocusOutAsync(new FocusEventArgs());

        Assert.AreEqual(0, cut.FindAll($".verso-cell-{menu}-popup").Count);
    }

    private IRenderedComponent<Cell> RenderCell(
        CellModel cell,
        bool isSelected = false,
        bool isExecuting = false,
        int index = 0,
        bool isLast = false,
        bool collapsesInput = false,
        bool editorCreated = false)
    {
        // Set up JS interop stub for MonacoEditor. The editor only forwards diagnostics calls
        // once its create call has completed, which a test asks for with editorCreated.
        var create = TestContext!.JSInterop.SetupVoid("versoMonaco.create", _ => true);
        if (editorCreated) create.SetVoidResult();
        TestContext.JSInterop.SetupVoid("versoMonaco.setValue", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.setLanguage", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.dispose", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.refreshDiagnostics", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.refreshAfterRun", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.clearDiagnostics", _ => true);
        TestContext.JSInterop.SetupVoid("versoMonaco.setDiagnosticsSuspended", _ => true);
        TestContext.JSInterop.SetupVoid("versoCellMenu.open", _ => true).SetVoidResult();
        TestContext.JSInterop.SetupVoid("versoCellMenu.close", _ => true).SetVoidResult();

        return RenderComponent<Cell>(p => p
            .Add(c => c.CellData, cell)
            .Add(c => c.IsSelected, isSelected)
            .Add(c => c.IsExecuting, isExecuting)
            .Add(c => c.Index, index)
            .Add(c => c.IsLast, isLast)
            .Add(c => c.CollapsesInput, collapsesInput));
    }
}
