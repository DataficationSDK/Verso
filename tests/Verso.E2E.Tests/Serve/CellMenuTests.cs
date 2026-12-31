using System.Text.Json;
using Motus.Abstractions;
using Motus.Testing.MSTest;
using Verso.E2E.Tests.Infrastructure;

namespace Verso.E2E.Tests.Serve;

/// <summary>
/// Choosing from a cell's type and language menus with a real pointer. A press has to choose the
/// option under it however long the button stays down: a quick click, a slow one, or a touchpad
/// tap that holds the button for a moment before letting go.
/// </summary>
[MotusTestClass]
public sealed class CellMenuTests : MotusTestBase
{
    private const int UiTimeoutMs = 15_000;

    // Far longer than a click with a mouse.
    private const int LongPressMs = 500;

    private static VersoServer s_server = null!;
    private ScratchDirectory _scratch = null!;

    [ClassInitialize]
    public static async Task StartServerAsync(TestContext _) => s_server = await VersoServer.StartAsync();

    [ClassCleanup]
    public static async Task StopServerAsync()
    {
        if (s_server is not null)
            await s_server.DisposeAsync();
    }

    [TestInitialize]
    public void CreateScratch() => _scratch = new ScratchDirectory();

    [TestCleanup]
    public void RemoveScratch() => _scratch.Dispose();

    [TestMethod]
    public async Task LongPressOnALanguage_ChangesTheLanguage()
    {
        await OpenAsync();
        await OpenMenuAsync("lang");

        await PressOptionAsync("lang", "F#", LongPressMs);

        await WaitForBadgeAsync("lang", "F#");
        await WaitForMenuToCloseAsync("lang");
    }

    [TestMethod]
    public async Task LongPressOnACellType_ChangesTheType()
    {
        await OpenAsync();
        await OpenMenuAsync("type");

        await PressOptionAsync("type", "Markdown", LongPressMs);

        await WaitForBadgeAsync("type", "Markdown");
        await WaitForMenuToCloseAsync("type");
        await WaitForAsync(
            "!document.querySelector('.verso-cell .verso-cell-lang-badge')",
            "the language badge to go, since a Markdown cell has no language");
    }

    [DataTestMethod]
    [DataRow("type")]
    [DataRow("lang")]
    public async Task ClickingElsewhere_ClosesTheMenu(string menu)
    {
        await OpenAsync();
        var before = await BadgeTextAsync(menu);
        await OpenMenuAsync(menu);

        // The far end of the editor's first line, well clear of the menu.
        var point = await PointInAsync("document.querySelector('.verso-cell .monaco-editor')", 0.8);
        await Page.Mouse.ClickAsync(point.X, point.Y);

        await WaitForMenuToCloseAsync(menu);
        Assert.AreEqual(before, await BadgeTextAsync(menu), "Closing the menu should choose nothing.");
    }

    private async Task OpenAsync()
    {
        var notebook = _scratch.Write("menus.verso", Notebooks.VersoWithSources("var a = 1;"));
        await Page.GotoAsync(s_server.UrlFor(notebook));

        // The editor is attached once the interactive circuit is up.
        await Page.WaitForFunctionAsync<bool>(
            "document.querySelectorAll('.verso-cell .monaco-editor').length >= 1", timeout: 60_000);
    }

    // Opens the menu and waits until it has been placed at its badge, so an option does not move
    // between being found and being pressed.
    private async Task OpenMenuAsync(string menu)
    {
        await Page.Locator($".verso-cell-{menu}-badge").ClickAsync();
        await WaitForAsync(
            "(() => { const p = document.querySelector('.verso-cell-" + menu + "-popup');"
            + " return !!p && p.matches(':popover-open') && p.style.left !== '' && p.style.left !== '0px'; })()",
            $"the {menu} menu to open at its badge");
    }

    // A press as its two halves, button down and button up, with a wait between them.
    private async Task PressOptionAsync(string menu, string name, int holdMs)
    {
        var option = "Array.from(document.querySelectorAll('.verso-cell-" + menu + "-option'))"
            + ".find(b => b.textContent.trim().startsWith(" + JsonSerializer.Serialize(name) + "))";
        var point = await PointInAsync(option, 0.5);

        await Page.Mouse.MoveAsync(point.X, point.Y);
        await Page.Mouse.DownAsync();
        await Page.WaitForTimeoutAsync(holdMs);
        await Page.Mouse.UpAsync();
    }

    private async Task<(double X, double Y)> PointInAsync(string element, double across)
    {
        var point = await Page.EvaluateAsync<JsonElement>(
            "(() => { const box = (" + element + ").getBoundingClientRect();"
            + " return { x: box.left + box.width * " + across.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ", y: box.top + box.height / 2 }; })()");
        return (point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble());
    }

    private Task WaitForMenuToCloseAsync(string menu)
        => WaitForAsync("!document.querySelector('.verso-cell-" + menu + "-popup')", $"the {menu} menu to close");

    private Task WaitForBadgeAsync(string menu, string name)
        => WaitForAsync(
            "document.querySelector('.verso-cell-" + menu + "-badge').firstChild.textContent.trim().startsWith("
            + JsonSerializer.Serialize(name) + ")",
            $"the {menu} badge to read {name}");

    // The badge's words without the arrow beside them.
    private async Task<string> BadgeTextAsync(string menu)
    {
        var result = await Page.EvaluateAsync<JsonElement>(
            "({ text: document.querySelector('.verso-cell-" + menu + "-badge').firstChild.textContent.trim() })");
        return result.GetProperty("text").GetString()!;
    }

    private async Task WaitForAsync(string condition, string description)
    {
        try
        {
            await Page.WaitForFunctionAsync<bool>("!!(" + condition + ")", timeout: UiTimeoutMs);
        }
        catch (Exception ex) when (ex is TimeoutException or MotusTimeoutException)
        {
            Assert.Fail($"Timed out waiting for {description}.");
        }
    }
}
