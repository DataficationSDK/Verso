using Verso.Abstractions;

namespace Verso.FSharp.Tests.Kernel.Debugging;

/// <summary>
/// The rewriter's promise: a cell prepared for debugging does exactly what it does as written.
/// Every test runs its cells twice, in fresh F# Interactive sessions, and compares the values, the
/// printed output, the <c>val</c> lines, the errors and what is left bound in the session. The
/// debugged side single-steps every statement, so every inserted check stops and describes its
/// variables along the way.
/// </summary>
[TestClass]
[DoNotParallelize] // Console.Out is process-wide
public sealed class FSharpCellRewriterTests
{
    internal static string Cell(params string[] lines) => string.Join("\n", lines);

    private static EquivalenceHarness RunNotebook(params string[] cells)
    {
        var harness = new EquivalenceHarness();
        harness.RunAll("notebook", cells);
        return harness;
    }

    private static void AssertEquivalent(EquivalenceHarness harness, bool allowRefusals = false)
    {
        Assert.AreEqual("", string.Join("\n", harness.Differences), harness.Log.ToString());
        if (!allowRefusals)
            Assert.AreEqual("", string.Join("\n", harness.Refused), "Cells the debugger did not prepare.");
    }

    private static int[] StoppedLines(EquivalenceHarness harness, int cellIndex = -1)
    {
        var cells = harness.Stops.Select(s => s.Cell).Distinct().ToList();
        var cell = cellIndex < 0 ? cells[^1] : cells[cellIndex];
        return harness.Stops.Where(s => s.Cell == cell).Select(s => s.Stop.Frames[0].Line).ToArray();
    }

    [TestMethod]
    public void NestedLetInIndentedFunction_KeepsValueLinesAndVariables()
    {
        using var harness = RunNotebook(Cell(
            "let compute x =",
            "    let doubled = x * 2",
            "    let shifted =",
            "        let tmp = doubled + 1",
            "        tmp * 10",
            "    doubled + shifted",
            "let answer = compute 5",
            "answer"));

        AssertEquivalent(harness);
        var lines = StoppedLines(harness);
        CollectionAssert.IsSubsetOf(new[] { 2, 3, 4, 5, 6, 7, 8 }, lines);

        var inShifted = harness.Stops.First(s => s.Stop.Frames[0].Line == 6).Stop;
        Assert.AreEqual("compute", inShifted.Frames[0].Name);
        CollectionAssert.AreEqual(new[] { "shifted", "doubled", "x" },
            inShifted.Frames[0].Variables.Select(v => v.Name).ToArray());
        Assert.AreEqual("110", inShifted.Frames[0].Variables[0].Value);
        Assert.AreEqual("int", inShifted.Frames[0].Variables[0].TypeName);
    }
}
