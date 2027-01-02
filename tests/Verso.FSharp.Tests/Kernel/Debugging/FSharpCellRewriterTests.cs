using Verso.Abstractions;
using Verso.FSharp.Kernel;
using Verso.FSharp.Kernel.Debugging;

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

    [TestMethod]
    public void MatchArmsAfterTheArrowAndOnTheirOwnLines()
    {
        using var harness = RunNotebook(Cell(
            "let describe n =",
            "    match n with",
            "    | 0 -> \"zero\"",
            "    | n when n < 0 ->",
            "        let abs = -n",
            "        sprintf \"minus %d\" abs",
            "    | _ -> \"positive\" // a comment after the arm",
            "[ describe 0; describe -3; describe 7 ]"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 2, 3, 5, 6, 7 }, StoppedLines(harness));
    }

    [TestMethod]
    public void ArmsUndentedUnderAMidLineMatch()
    {
        using var harness = RunNotebook(Cell(
            "let f x = match x with",
            "          | 0 -> \"zero\"",
            "          | _ ->",
            "            let s = string x",
            "            s",
            "f 3, f 0"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 1, 2, 4, 5, 6 }, StoppedLines(harness));
    }

    [TestMethod]
    public void ElifChain_IsNeverSplitAtTheKeyword()
    {
        using var harness = RunNotebook(Cell(
            "let classify x =",
            "    if x > 10 then",
            "        \"big\"",
            "    elif x > 5 then \"medium\"",
            "    elif x > 0 then",
            "        \"small\"",
            "    else if x = 0 then \"zero\"",
            "    else",
            "        \"negative\"",
            "[ classify 20; classify 7; classify 3; classify 0; classify -1 ]"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 2, 3, 4, 6, 9 }, StoppedLines(harness));
    }

    [TestMethod]
    public void OneLineIfThenElse_HasOneProbe()
    {
        using var harness = RunNotebook(Cell(
            "let sign x =",
            "    let s = if x < 0 then -1 else 1",
            "    s",
            "sign -4"));

        AssertEquivalent(harness);
        CollectionAssert.AreEqual(new[] { 4, 2, 3 }, StoppedLines(harness));
    }

    [TestMethod]
    public void PipelineWithAMultiLineLambda_StopsPerElement()
    {
        using var harness = RunNotebook(Cell(
            "let total =",
            "    [1 .. 4]",
            "    |> List.filter (fun x -> x % 2 = 0)",
            "    |> List.map (fun x ->",
            "        let sq = x * x",
            "        sq + 1)",
            "    |> List.sum",
            "total"));

        AssertEquivalent(harness);
        var inLambda = harness.Stops.Where(s => s.Stop.Frames[0].Line == 6).Select(s => s.Stop).ToList();
        Assert.AreEqual(2, inLambda.Count, "Once for each even number.");
        Assert.AreEqual("lambda", inLambda[0].Frames[0].Name);
        CollectionAssert.AreEqual(new[] { "sq", "x" }, inLambda[0].Frames[0].Variables.Select(v => v.Name).ToArray());
        Assert.AreEqual("4", inLambda[0].Frames[0].Variables[0].Value);
    }

    [TestMethod]
    public void TaskBody_StopsBeforeAndAfterAnAwait()
    {
        using var harness = RunNotebook(Cell(
            "let work (n: int) = task {",
            "    let a = n + 1",
            "    do! System.Threading.Tasks.Task.Delay(10)",
            "    let b = a * 2",
            "    return b",
            "}",
            "let result = (work 4).Result",
            "result"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 1, 2, 3, 4, 5, 7, 8 }, StoppedLines(harness));
        var afterAwait = harness.Stops.Single(s => s.Stop.Frames[0].Line == 4).Stop;
        Assert.AreEqual("work (task)", afterAwait.Frames[0].Name);
        Assert.AreEqual("5", afterAwait.Frames[0].Variables.Single(v => v.Name == "a").Value);
    }

    [TestMethod]
    public void AsyncAndSeqBodies_WithYieldBangAndMatchBang()
    {
        using var harness = RunNotebook(Cell(
            "let mutable count = 0",
            "let nums = seq {",
            "    yield 1",
            "    yield! [2; 3]",
            "    for i in 4 .. 5 ->",
            "        i * 10",
            "}",
            "let r = async {",
            "    let! v = async { return 5 }",
            "    count <- count + v",
            "    return v + count",
            "}",
            "let t = task {",
            "    let! a = task { return 1 }",
            "    match! task { return a + 1 } with",
            "    | 2 ->",
            "        return \"two\"",
            "    | _ ->",
            "        return \"other\"",
            "}",
            "(Seq.toList nums, r |> Async.RunSynchronously, t.Result, count)"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 3, 4, 5, 9, 10, 11, 14, 15, 17 }, StoppedLines(harness));
    }

    [TestMethod]
    public void ListComprehensionWithImplicitYields_YieldsTheSameItems()
    {
        using var harness = RunNotebook(Cell(
            "let evens = [ for i in 1 .. 6 do",
            "                if i % 2 = 0 then",
            "                    let j = i * 10",
            "                    j ]",
            "let arr = [|",
            "    for i in 1 .. 3 do",
            "        printfn \"item %d\" i",
            "        yield i * i",
            "|]",
            "let literal = [ 1",
            "                2 ]",
            "evens, arr, literal"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 2, 3, 4, 7, 8 }, StoppedLines(harness));
    }

    [TestMethod]
    public void ClosureOverAnOuterValueAndAnEarlierCellsValue()
    {
        using var harness = RunNotebook(
            "let answer = 120",
            Cell(
                "let factor = 3",
                "let scale =",
                "    let offset = 1",
                "    fun x ->",
                "        let y = x * factor",
                "        y + offset",
                "scale 4 + answer"));

        AssertEquivalent(harness);
        var inClosure = harness.Stops.Last(s => s.Stop.Frames[0].Line == 6).Stop;
        var names = inClosure.Frames[0].Variables.Select(v => v.Name).ToArray();
        CollectionAssert.IsSubsetOf(new[] { "y", "x", "offset", "factor" }, names);

        var last = harness.Stops.Last(s => s.Stop.Frames[0].Line == 7).Stop;
        Assert.AreEqual("120", last.Frames[0].Variables.Single(v => v.Name == "answer").Value);
    }

    [TestMethod]
    public void LastLineExpression_StillBindsIt()
    {
        using var harness = RunNotebook(
            Cell("let a = 1", "let b = a + 1", "a + b"),
            "it * 2");

        AssertEquivalent(harness);
    }

    [TestMethod]
    public void DeclarationsOnlyCell_IsLeftAlone()
    {
        using var harness = RunNotebook(
            Cell(
                "type Shape =",
                "    | Circle of float",
                "    | Square of float",
                "open System.Text",
                "type Point = { X: int; Y: int }",
                "type Area = Shape -> float",
                "exception Oops of string"),
            "(Square 2.0), { X = 1; Y = 2 }");

        AssertEquivalent(harness);
        StringAssert.DoesNotMatch(harness.Log.ToString(), new System.Text.RegularExpressions.Regex("notebook cell 1\\b"));
    }

    [TestMethod]
    public void LiteralBinding_IsNotTouched()
    {
        using var harness = RunNotebook(Cell(
            "[<Literal>]",
            "let K = 5",
            "[<System.Obsolete(\"x\")>]",
            "let J = 2",
            "let x, y = K, 3",
            "do printfn \"%d\" (x + y)",
            "match 5 with",
            "| K -> \"k\"",
            "| _ -> \"other\""));

        AssertEquivalent(harness);
        Assert.IsFalse(harness.Stops.Any(s => s.Stop.Frames[0].Line == 2), "A literal is a constant, not a statement.");
    }

    [TestMethod]
    public void AttributeAboveLet_ProbeGoesAboveAndReportsTheLetLine()
    {
        using var harness = new EquivalenceHarness { StepEverything = false };
        var stops = harness.Run("cell", Cell(
            "/// The answer.",
            "[<System.Obsolete(\"use another\")>]",
            "let J = 2",
            "J + 1"), breakpoints: new[] { 3 });

        AssertEquivalent(harness);
        Assert.AreEqual(1, stops.Count);
        Assert.AreEqual(3, stops[0].Frames[0].Line);
    }

    [TestMethod]
    public void InlineFunction_QuotationAndReflectedDefinition_AreLeftAlone()
    {
        using var harness = RunNotebook(Cell(
            "let q = <@ fun x ->",
            "            let y = x + 1",
            "            y @>",
            "let inline twice x =",
            "    let y = x + x",
            "    y",
            "[<ReflectedDefinition>]",
            "let rd x =",
            "    let z = x * 2",
            "    z",
            "(twice 2, rd 3, q.Type.Name, (<@ rd 1 @>).ToString())"));

        AssertEquivalent(harness);
        var lines = StoppedLines(harness);
        foreach (var inside in new[] { 2, 3, 5, 6, 9, 10 })
            CollectionAssert.DoesNotContain(lines, inside);
    }

    [TestMethod]
    public void CommentsMultiLineStringsAndUnitsOfMeasure_AreUntouched()
    {
        using var harness = RunNotebook(Cell(
            "#nowarn \"40\"",
            "[<Measure>] type m",
            "let dist = 3.0<m>",
            "",
            "// a comment",
            "let msg =",
            "    $\"\"\"distance",
            "{dist} m\"\"\"",
            "(* block",
            "   comment *)",
            "let verbatim = @\"a",
            "  b\"",
            "let triple = \"\"\"",
            "let x = 1",
            "\"\"\"",
            "msg.Length + verbatim.Length + triple.Length"));

        AssertEquivalent(harness);
    }

    [TestMethod]
    public void ClassMembersStructMembersModulesAndActivePatterns()
    {
        using var harness = RunNotebook(Cell(
            "let (|Even|Odd|) n =",
            "    if n % 2 = 0 then Even else Odd",
            "type Counter(start: int) =",
            "    let mutable total = start",
            "    do printfn \"made %d\" start",
            "    member _.Total = total",
            "    member this.Next(step) =",
            "        let n = start + step",
            "        total <- total + n",
            "        this.Total",
            "    override this.ToString() = sprintf \"Counter %d\" total",
            "    static member Make(x) =",
            "        Counter(x)",
            "[<Struct>]",
            "type P =",
            "    val X: int",
            "    new(x) = { X = x }",
            "    member p.Twice() =",
            "        let t = p.X * 2",
            "        t",
            "module Helpers =",
            "    let k = 5",
            "    let triple x =",
            "        let t = x * 3",
            "        t + k",
            "let name = function",
            "    | Even -> \"even\"",
            "    | Odd ->",
            "        \"odd\"",
            "let disp = { new System.IDisposable with",
            "               member _.Dispose() =",
            "                   printfn \"disposed\" }",
            "disp.Dispose()",
            "(name 3, Counter(1).Next(2), (Counter.Make 4).ToString(), P(4).Twice(), Helpers.triple 2)"));

        AssertEquivalent(harness);
        var stops = harness.Stops.Select(s => s.Stop.Frames[0]).ToList();
        Assert.IsTrue(stops.Any(f => f.Name == "Counter.Next" && f.Line == 8));
        Assert.IsTrue(stops.Any(f => f.Name == "P.Twice" && f.Line == 19));
        Assert.IsTrue(stops.Any(f => f.Name == "Helpers.triple" && f.Line == 24));
        Assert.IsTrue(stops.Any(f => f.Name == "name" && f.Line == 29));

        // The self identifier of a class is shown; the one of a struct cannot be boxed and is not.
        Assert.IsTrue(stops.First(f => f.Name == "Counter.Next").Variables.Any(v => v.Name == "this"));
        Assert.IsFalse(stops.First(f => f.Name == "P.Twice").Variables.Any(v => v.Name == "p"));

        // Constructors, properties, class let bindings and object expression members are left as written.
        foreach (var line in new[] { 4, 5, 6, 17, 31, 32 })
            Assert.IsFalse(stops.Any(f => f.Line == line), $"Stopped on line {line}");
    }

    [TestMethod]
    public void TryWithFinallyAndUse()
    {
        using var harness = RunNotebook(Cell(
            "let safe () =",
            "    try",
            "        use r = new System.IO.StringReader(\"x\")",
            "        let c = r.Read()",
            "        failwith \"x\"",
            "    with ex ->",
            "        let m = ex.Message",
            "        m",
            "let guarded () =",
            "    try",
            "        try",
            "            1 / 0",
            "        with",
            "        | :? System.DivideByZeroException as e -> -1",
            "        | _ -> -2",
            "    finally",
            "        printfn \"done\"",
            "use top = new System.IO.StringReader(\"abc\")",
            "(safe (), guarded (), top.Read())"));

        AssertEquivalent(harness);
        var handler = harness.Stops.First(s => s.Stop.Frames[0].Line == 8).Stop;
        Assert.AreEqual("\"x\"", handler.Frames[0].Variables.Single(v => v.Name == "m").Value);
        Assert.IsTrue(handler.Frames[0].Variables.Any(v => v.Name == "ex"));
    }

    [TestMethod]
    public void FunctionKeyword_EachArmEntersTheFrame()
    {
        using var harness = RunNotebook(Cell(
            "let name = function",
            "    | 0 -> \"zero\"",
            "    | n ->",
            "        let s = string n",
            "        s",
            "[ name 0; name 5 ] |> List.map (function",
            "    | \"zero\" -> 0",
            "    | other -> other.Length)"));

        AssertEquivalent(harness);
        // The last arm's body is followed by the closing parenthesis on its line, so it is not
        // split and has no stop of its own.
        var lines = StoppedLines(harness).Distinct().OrderBy(l => l).ToArray();
        CollectionAssert.AreEqual(new[] { 1, 2, 4, 5, 6, 7 }, lines, string.Join(",", lines));
        Assert.AreEqual("name", harness.Stops.First(s => s.Stop.Frames[0].Line == 4).Stop.Frames[0].Name);
    }

    [TestMethod]
    public void DeepMutualRecursion_StillRunsInConstantStack()
    {
        // Single-stepping a million calls would take a while, so the cells run under a debugging
        // run with every check active but no breakpoint.
        using var harness = new EquivalenceHarness { StepEverything = false };
        harness.Run("cell", Cell(
            "let rec isEven n =",
            "    if n = 0 then true",
            "    else isOdd (n - 1)",
            "and isOdd n =",
            "    if n = 0 then false",
            "    else isEven (n - 1)",
            "isEven 1000000"));
        harness.Run("cell 2", "isOdd 1000001");
        AssertEquivalent(harness);
    }

    [TestMethod]
    public void SelfRecursiveLoop_StaysALoop()
    {
        using var harness = new EquivalenceHarness { StepEverything = false };
        harness.Run("cell", Cell(
            "let rec loop n acc =",
            "    if n = 0L then acc",
            "    else loop (n - 1L) (acc + n)",
            "loop 10_000_000L 0L"));
        AssertEquivalent(harness);
    }

    [TestMethod]
    public void CompileErrorInTheCell_ReportsTheSameError()
    {
        using var harness = RunNotebook(
            Cell("let ok = 1", "let f x =", "    let y: int = x + \"s\"", "    y"),
            Cell("let a = 1", "let b = a +", "b"));

        AssertEquivalent(harness);
        Assert.AreEqual(0, harness.Stops.Count);
    }

    [TestMethod]
    public void RuntimeException_ReportsTheSameLines()
    {
        using var harness = RunNotebook(
            Cell(
                "let boom () =",
                "    let x = 1",
                "    if x = 1 then failwith \"bang\"",
                "    x",
                "let kept = 5",
                "boom () + 1"),
            "kept");

        AssertEquivalent(harness);
    }

    [TestMethod]
    public void Variables_ShadowedGenericMutableByrefSpanAndFunctionValues()
    {
        using var harness = RunNotebook(Cell(
            "let twice (x: 'T) =",
            "    let x = [x; x]",
            "    x",
            "let spans () =",
            "    let arr = [| 1; 2; 3 |]",
            "    let sp = System.Span<int>(arr)",
            "    let mutable total = 0",
            "    for v in arr do",
            "        total <- total + v",
            "    let f = fun () ->",
            "        let k = arr.Length",
            "        k",
            "    sp.Length + total + f ()",
            "let inc (x: byref<int>) =",
            "    x <- x + 1",
            "let mutable cell = 1",
            "inc &cell",
            "let opt : int option = None",
            "let u = ()",
            "(twice \"a\", spans (), cell, opt, u)"));

        AssertEquivalent(harness);
        var frames = harness.Stops.Select(s => s.Stop.Frames[0]).ToList();

        var inTwice = frames.First(f => f.Name == "twice" && f.Line == 3);
        Assert.AreEqual(1, inTwice.Variables.Count(v => v.Name == "x"), "Only the innermost x.");
        Assert.AreEqual("'T list", inTwice.Variables.Single(v => v.Name == "x").TypeName);

        var inLoop = frames.First(f => f.Line == 9);
        CollectionAssert.Contains(inLoop.Variables.Select(v => v.Name).ToArray(), "total");
        CollectionAssert.DoesNotContain(inLoop.Variables.Select(v => v.Name).ToArray(), "sp");

        var inClosure = frames.First(f => f.Line == 12);
        CollectionAssert.DoesNotContain(inClosure.Variables.Select(v => v.Name).ToArray(), "total");
        CollectionAssert.DoesNotContain(inClosure.Variables.Select(v => v.Name).ToArray(), "f");

        var inInc = frames.First(f => f.Line == 15);
        CollectionAssert.DoesNotContain(inInc.Variables.Select(v => v.Name).ToArray(), "x");

        var atEnd = frames.Last(f => f.Line == 20);
        Assert.AreEqual("None", atEnd.Variables.Single(v => v.Name == "opt").Value);
        Assert.AreEqual("int option", atEnd.Variables.Single(v => v.Name == "opt").TypeName);
        Assert.AreEqual("()", atEnd.Variables.Single(v => v.Name == "u").Value);
    }

    [TestMethod]
    public void QueryAndOtherBuilders_AreLeftAlone()
    {
        using var harness = RunNotebook(Cell(
            "type MaybeBuilder() =",
            "    member _.Bind(x, f) = Option.bind f x",
            "    member _.Return(x) = Some x",
            "    member _.Zero() = None",
            "let maybe = MaybeBuilder()",
            "let m = maybe {",
            "    let! a = Some 1",
            "    let! b = Some 2",
            "    return a + b",
            "}",
            "let q = query {",
            "    for x in [1; 2; 3] do",
            "    where (x > 1)",
            "    select (x * 10)",
            "}",
            "let task = maybe",
            "let shadowed = task {",
            "    let! c = Some 3",
            "    return c",
            "}",
            "(m, List.ofSeq q, shadowed)"));

        AssertEquivalent(harness);
        var lines = StoppedLines(harness);
        foreach (var inside in new[] { 7, 8, 9, 12, 13, 14, 18, 19 })
            CollectionAssert.DoesNotContain(lines, inside);
    }

    [TestMethod]
    public void LoopsAndMutableAccumulators()
    {
        using var harness = RunNotebook(Cell(
            "let mutable acc = 0",
            "for i in 1 .. 3 do",
            "    acc <- acc + i * i",
            "for j = 10 downto 8 do",
            "    acc <- acc - j",
            "while acc > 10 do",
            "    acc <- acc - 10",
            "for (a, b) in [ (1, 2); (3, 4) ] do",
            "    printfn \"%d\" (a + b)",
            "for i in 1 .. 2 do printfn \"one line %d\" i",
            "acc"));

        AssertEquivalent(harness);
        Assert.AreEqual(3, harness.Stops.Count(s => s.Stop.Frames[0].Line == 3), "Once per iteration.");
        var inTuple = harness.Stops.First(s => s.Stop.Frames[0].Line == 9).Stop;
        CollectionAssert.IsSubsetOf(new[] { "a", "b" }, inTuple.Frames[0].Variables.Select(v => v.Name).ToArray());
    }

    [TestMethod]
    public void SingleLineFunctionBodies_AreSplitAfterTheEquals()
    {
        using var harness = RunNotebook(Cell(
            "let square x = x * x",
            "let add a b = a +",
            "              b",
            "let pipeline xs = xs",
            "                  |> List.map square",
            "                  |> List.sum",
            "let work n = task {",
            "    return n + 1",
            "}",
            "type T() =",
            "    member this.Inc(x) = x + 1",
            "(square 3, add 1 2, pipeline [1; 2], (work 1).Result, T().Inc(4))"));

        AssertEquivalent(harness);
        Assert.AreEqual("square", harness.Stops.First(s => s.Stop.Frames[0].Line == 1).Stop.Frames[0].Name);
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Line == 4 && s.Stop.Frames[0].Name == "pipeline"));
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Line == 11 && s.Stop.Frames[0].Name == "T.Inc"));
    }

    [TestMethod]
    public void TopLevelBlocksAndNestedModules()
    {
        using var harness = RunNotebook(Cell(
            "module Inner =",
            "    let k = 5",
            "    let calc () =",
            "        let r = k * 2",
            "        r",
            "let shifted =",
            "    let tmp = 10",
            "    tmp * 10",
            "if shifted > 50 then",
            "    printfn \"big\"",
            "else",
            "    printfn \"small\"",
            "match Inner.calc () with",
            "| 10 -> printfn \"ten\"",
            "| other ->",
            "    printfn \"%d\" other",
            "Inner.calc () + shifted"));

        AssertEquivalent(harness);
        CollectionAssert.IsSubsetOf(new[] { 2, 4, 5, 6, 7, 8, 9, 10, 13, 14, 17 }, StoppedLines(harness));
    }

    [TestMethod]
    public void AGenericValue_StaysGeneric()
    {
        // F# generalizes a value only when its right-hand side is a plain expression. A check
        // inside it would leave the session holding the value at whatever type its first use gave
        // it, and a later cell that uses it at another type would no longer compile.
        using var harness = RunNotebook(
            Cell("let empty =", "    []", "let n = 1 :: empty", "n"),
            "\"a\" :: empty",
            Cell("let nothing =", "    None", "let some = Option.defaultValue 3 nothing", "some"),
            "Option.defaultValue \"x\" nothing",
            Cell("let ident =", "    id", "let three = ident 3", "three"),
            "ident \"y\"",
            Cell("type Holder<'T> = { Items: 'T list }", "let emptyHolder =", "    { Items = [] }",
                "let ints = { emptyHolder with Items = [1] }", "ints"),
            "{ emptyHolder with Items = [\"z\"] }");

        AssertEquivalent(harness);

        // Still debuggable: the check ahead of each `let` stays.
        CollectionAssert.IsSubsetOf(new[] { 1, 3, 4 }, StoppedLines(harness, 0));
    }

    [TestMethod]
    public void ACellsOwnOperatorsAndFunctions_AreNeverCalledByTheChecks()
    {
        using var harness = RunNotebook(
            Cell(
                "let (&&) (a: bool) (b: bool) =",
                "    printfn \"my and\"",
                "    a || b",
                "let box (x: 'a) =",
                "    printfn \"my box\"",
                "    obj ()",
                "let not (b: bool) =",
                "    printfn \"my not\"",
                "    b",
                "let ignore _ =",
                "    printfn \"my ignore\"",
                "let id x =",
                "    printfn \"my id\"",
                "    x",
                "let (|>) x f =",
                "    printfn \"my pipe\"",
                "    f x",
                "let (+) (a: int) (b: int) =",
                "    printfn \"my plus\"",
                "    a - b",
                "let k = 1",
                "let j = k + 1",
                "j"),
            Cell("let later = j * 2", "later"));

        AssertEquivalent(harness);

        // The cell's own + was called, and stepped into, as an ordinary run calls it.
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Name == "op_Addition" || s.Stop.Frames[0].Line == 19),
            string.Join(" | ", harness.Stops.Select(s => s.Stop.Frames[0].Name + "@" + s.Stop.Frames[0].Line)));
    }

    private const string Expressions = "open System\nopen System.Linq.Expressions\n";

    /// <summary>
    /// Runs each cell after the earlier ones, side by side, and asserts that every one was prepared
    /// rather than refused, behaved the same, and that nothing was inserted inside a call that could
    /// turn its argument into a quotation or an expression tree.
    /// </summary>
    private static EquivalenceHarness RunQuoting(params string[] cells)
    {
        var harness = RunNotebook(cells);
        AssertEquivalent(harness);
        return harness;
    }

    [TestMethod]
    public void ALambdaQuotedByAMethodTheCellDefines_IsLeftAsWritten()
    {
        using var harness = RunQuoting(
            Cell(
                "type Q =",
                "    static member Q([<ReflectedDefinition>] e: Quotations.Expr<int -> int>) = e.ToString()",
                "let before = 1",
                "Q.Q(fun x ->",
                "    x + 1)"),
            Cell(
                "let quoted = Q.Q(fun x ->",
                "    x + 2)",
                "quoted"));

        // The statements around the call still stop; nothing inside it does. (A stop in Q's own
        // body, which the second cell steps into, belongs to the first cell.)
        CollectionAssert.Contains(LinesStoppedInTheirOwnCell(harness, 0), 3);
        CollectionAssert.DoesNotContain(LinesStoppedInTheirOwnCell(harness, 0), 5);
        CollectionAssert.DoesNotContain(LinesStoppedInTheirOwnCell(harness, 1), 2);
    }

    private static int[] LinesStoppedInTheirOwnCell(EquivalenceHarness harness, int cellIndex)
    {
        var cell = harness.Stops.Select(s => s.Cell).Distinct().ToList()[cellIndex];
        return harness.Stops.Where(s => s.Cell == cell && s.Stop.Frames[0].CellId == cell)
            .Select(s => s.Stop.Frames[0].Line).ToArray();
    }

    [TestMethod]
    public void ALambdaTurnedIntoAnExpressionTree_IsLeftAsWritten()
    {
        using var harness = RunQuoting(
            Cell(
                "open System.Linq",
                "let q =",
                "    [1; 2; 3].AsQueryable().Where(fun x ->",
                "        x > 1)",
                "(q |> Seq.toList, q.Expression.ToString())"),
            Cell(
                "type Show =",
                "    static member Of(e: System.Linq.Expressions.Expression<System.Func<int, int>>) = e.ToString()",
                "Show.Of(fun x ->",
                "    x + 1)"));

        CollectionAssert.Contains(StoppedLines(harness, 0), 5);
        CollectionAssert.DoesNotContain(StoppedLines(harness, 0), 4);
        CollectionAssert.DoesNotContain(StoppedLines(harness, 1), 4);
    }

    [TestMethod]
    public void ExpressionTreesReachedOtherwiseThanThroughADeclaredParameter_AreLeftAsWritten()
    {
        using var harness = RunQuoting(
            Cell(Expressions + "type Holder2() =",
                "    member val E : Expression<Func<int,int>> = null with get, set",
                "let h2 = Holder2(E = (fun x ->",
                "    x + 1))",
                "h2.E.ToString()"),
            Cell(Expressions + "type G =",
                "    static member Id<'T>(x: 'T) = x",
                "let e = G.Id<Expression<Func<int,int>>>(fun x ->",
                "    x + 1)",
                "e.ToString()"),
            Cell(Expressions + "type P =",
                "    static member Many([<ParamArray>] es: Expression<Func<int,int>>[]) = es.Length",
                "P.Many((fun x ->",
                "    x + 1), (fun y -> y))"),
            Cell(Expressions + "type O =",
                "    static member M(?e: Expression<Func<int,int>>) = e.IsSome",
                "O.M(e = (fun x ->",
                "    x + 1))"),
            Cell(Expressions + "type C(e: Expression<Func<int,int>>) =",
                "    member _.S = e.ToString()",
                "C(fun x ->",
                "    x + 1).S"),
            Cell(Expressions + "type W<'T>() =",
                "    member _.Put(x: 'T) = x.ToString()",
                "W<Expression<Func<int,int>>>().Put(fun x ->",
                "    x + 1)"),
            Cell(Expressions + "type I() =",
                "    member _.Item with get (e: Expression<Func<int,int>>) = e.ToString()",
                "I().[fun x ->",
                "    x + 1]"),
            Cell(Expressions + "let h3 = Holder2()",
                "h3.E <- (fun x ->",
                "    x + 1)",
                "h3.E.ToString()"));

        Assert.IsTrue(harness.Stops.Count > 0);
    }

    [TestMethod]
    public void ANamedArgumentThatSetsAField_IsLeftAsWritten()
    {
        using var harness = RunQuoting(
            Cell(Expressions + "type FH() =",
                "    [<DefaultValue>] val mutable E : Expression<Func<int,int>>",
                "let before = 1",
                "let fh = FH(E = (fun x ->",
                "    x + 1))",
                "fh.E.ToString()"),
            Cell(Expressions + "type Made() =",
                "    [<DefaultValue>] val mutable E : Expression<Func<int,int>>",
                "type Make =",
                "    static member New(n: int) = Made()",
                "let m = Make.New(1, E = (fun x ->",
                "    x + 2))",
                "m.E.ToString()"),
            Cell(Expressions + "type FG<'T>() =",
                "    [<DefaultValue>] val mutable V : 'T",
                "let g = FG<Expression<Func<int,int>>>(V = (fun x ->",
                "    x + 3))",
                "g.V.ToString()"));

        // The rest of each cell still stops.
        CollectionAssert.Contains(LinesStoppedInTheirOwnCell(harness, 0), 5);
        CollectionAssert.Contains(LinesStoppedInTheirOwnCell(harness, 0), 8);
        CollectionAssert.DoesNotContain(LinesStoppedInTheirOwnCell(harness, 0), 7);
    }

    [TestMethod]
    public void ReflectedDefinitionThroughAnAlias_IsLeftAsWritten()
    {
        const string Read = "Quotations.Expr.TryGetReflectedDefinition(typeof<Marker>.DeclaringType.GetMethod(\"{0}\")) |> Option.map string";
        using var harness = RunQuoting(
            Cell(
                "type RD = ReflectedDefinitionAttribute",
                "type Marker = class end",
                "[<RD>]",
                "let f x =",
                "    let y = x + 1",
                "    y * 2",
                "let before = f 1",
                string.Format(Read, "f")),
            Cell(
                "type RD2 = ReflectedDefinitionAttribute",
                "[<RD2>]",
                "module Reflected =",
                "    type Marker = class end",
                "    let g x =",
                "        let z = x * 3",
                "        z",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Reflected.Marker>.DeclaringType.GetMethod(\"g\")) |> Option.map string"),
            Cell(
                "[<RD>]",
                "type Shape() =",
                "    member _.Area(w: int) =",
                "        let a = w * w",
                "        a",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Shape>.GetMethod(\"Area\")) |> Option.map string"),
            Cell(
                "type Shape2() =",
                "    [<RD>]",
                "    member _.Area(w: int) =",
                "        let a = w + w",
                "        a",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Shape2>.GetMethod(\"Area\")) |> Option.map string"));

        CollectionAssert.Contains(LinesStoppedInTheirOwnCell(harness, 0), 7);
    }

    [TestMethod]
    public void ALiteralThroughAnAlias_IsLeftAlone()
    {
        using var harness = RunQuoting(Cell(
            "type L = LiteralAttribute",
            "[<L>]",
            "let K =",
            "    5",
            "let k = K + 1",
            "k"));

        CollectionAssert.Contains(StoppedLines(harness), 5);
    }

    [TestMethod]
    public void ABuilderThatQuotesItsBody_EndsAsAPlainRun()
    {
        // `async` made into a quotation by an extension. Its body cannot hold a check, so the cell
        // runs as written, with a note, and ends as a plain run does.
        var quoteAsync = Cell("type Microsoft.FSharp.Control.AsyncBuilder with", "    member _.Quote(e: Quotations.Expr<'T>) = e");
        var quoted = Cell("let q =", "    async {", "        let a = 1", "        return a + 1 }", "string q");

        using var sameCell = RunNotebook(quoteAsync + "\n" + quoted);
        AssertEquivalent(sameCell, allowRefusals: true);
        Assert.AreEqual(1, sameCell.Refused.Count, string.Join("\n", sameCell.Refused));

        using var earlierCell = RunNotebook(quoteAsync, quoted);
        AssertEquivalent(earlierCell, allowRefusals: true);
        Assert.AreEqual(1, earlierCell.Refused.Count, string.Join("\n", earlierCell.Refused));

        using var opened = RunNotebook(
            Cell("module Ext =", "    type Microsoft.FSharp.Control.AsyncBuilder with", "        member _.Quote(e: Quotations.Expr<'T>) = e"),
            "open Ext\n" + quoted);
        AssertEquivalent(opened, allowRefusals: true);
        Assert.AreEqual(1, opened.Refused.Count, string.Join("\n", opened.Refused));
    }

    /// <summary>
    /// Runs the cells with one of the rewriter's rules turned off, so that only the backstop
    /// stands between a check and code F# turns into data. Every such cell must end as a plain
    /// run does, run as written because its prepared text did not compile.
    /// </summary>
    private static void AssertTheBackstopHolds(FSharpCellRewriter.RewriteRules rules, params string[] cells)
    {
        using var harness = new EquivalenceHarness { Rules = rules };
        harness.RunAll("cell", cells);

        Assert.AreEqual("", string.Join("\n", harness.Differences), harness.Log.ToString());
        Assert.IsTrue(harness.Refused.Count > 0, "With the rule off, a check reached quoted code.");
        foreach (var refused in harness.Refused)
            StringAssert.Contains(refused, "FS453", "Refused by the backstop, not by something else.");
    }

    [TestMethod]
    public void TheBackstop_HoldsWithoutTheRuleForCallsThatMayQuote()
    {
        var rules = FSharpCellRewriter.RewriteRules.All with { QuotingCalls = false };
        AssertTheBackstopHolds(rules,
            Cell("type Q =", "    static member Q([<ReflectedDefinition>] e: Quotations.Expr<int -> int>) = e.ToString()",
                "Q.Q(fun x ->", "    x + 1)"));
        AssertTheBackstopHolds(rules,
            Cell("open System.Linq", "let q =", "    [1; 2; 3].AsQueryable().Where(fun x ->", "        x > 1)",
                "(q |> Seq.toList, q.Expression.ToString())"));
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type G =", "    static member Id<'T>(x: 'T) = x",
                "let e = G.Id<Expression<Func<int,int>>>(fun x ->", "    x + 1)", "e.ToString()"));
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type P =", "    static member Many([<ParamArray>] es: Expression<Func<int,int>>[]) = es.Length",
                "P.Many((fun x ->", "    x + 1), (fun y -> y))"));
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type C(e: Expression<Func<int,int>>) =", "    member _.S = e.ToString()",
                "C(fun x ->", "    x + 1).S"));
    }

    [TestMethod]
    public void TheBackstop_HoldsWithoutTheRuleForPropertiesAndFields()
    {
        var rules = FSharpCellRewriter.RewriteRules.All with { QuotingSetters = false };
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type Holder2() =", "    member val E : Expression<Func<int,int>> = null with get, set",
                "let h2 = Holder2(E = (fun x ->", "    x + 1))", "h2.E.ToString()"));
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type FH() =", "    [<DefaultValue>] val mutable E : Expression<Func<int,int>>",
                "let fh = FH(E = (fun x ->", "    x + 1))", "fh.E.ToString()"));
        AssertTheBackstopHolds(rules,
            Cell(Expressions + "type H3() =", "    member val E : Expression<Func<int,int>> = null with get, set",
                "let h3 = H3()", "h3.E <- (fun x ->", "    x + 1)", "h3.E.ToString()"));
    }

    [TestMethod]
    public void TheBackstop_HoldsWithoutTheRuleForReflectedDefinitions()
    {
        var rules = FSharpCellRewriter.RewriteRules.All with { QuotedDefinitions = false };
        AssertTheBackstopHolds(rules,
            Cell("type Marker = class end", "[<ReflectedDefinition>]", "let rd x =", "    let z = x * 2", "    z",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Marker>.DeclaringType.GetMethod(\"rd\")) |> Option.map string"));
        AssertTheBackstopHolds(rules,
            Cell("[<ReflectedDefinition>]", "type Shape() =", "    member _.Area(w: int) =", "        let a = w * w", "        a",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Shape>.GetMethod(\"Area\")) |> Option.map string"));
        AssertTheBackstopHolds(rules,
            Cell("[<ReflectedDefinition>]", "module Reflected =", "    type Marker = class end", "    let g x =",
                "        let z = x * 3", "        z",
                "Quotations.Expr.TryGetReflectedDefinition(typeof<Reflected.Marker>.DeclaringType.GetMethod(\"g\")) |> Option.map string"));
    }

    [TestMethod]
    public void TheBackstop_HoldsWithoutTheRuleForBuilders()
    {
        var rules = FSharpCellRewriter.RewriteRules.All with { CoreBuildersOnly = false };

        // A query refuses a statement among its operators for a reason of its own, before the
        // quotation is reached; either way nothing has run and the cell ends as a plain run does.
        using (var query = new EquivalenceHarness { Rules = rules })
        {
            query.Run("query", Cell("let q = query {", "    for x in [1; 2; 3] do", "    where (x > 1)", "    select (x * 10)", "}", "List.ofSeq q"));
            Assert.AreEqual("", string.Join("\n", query.Differences));
            Assert.AreEqual(1, query.Refused.Count);
        }

        AssertTheBackstopHolds(rules,
            Cell("type Quoting() =",
                "    member _.Return(x) = x",
                "    member _.Zero() = ()",
                "    member _.Combine(a: unit, b) = b",
                "    member _.Delay(f) = f ()",
                "    member _.Quote(e: Quotations.Expr<'T>) = e",
                "let quoting = Quoting()",
                "let quoted = quoting {",
                "    let a = 1",
                "    return a + 1 }",
                "string quoted"));
    }

    [TestMethod]
    public void WhenTheBackstopRefusesACell_NothingOfItHasRunBefore()
    {
        // The side effect sits ahead of the quoted code in the same cell. The prepared text is
        // refused by the check made before running, so the cell runs once, as written.
        using var harness = new EquivalenceHarness { Rules = FSharpCellRewriter.RewriteRules.All with { QuotedDefinitions = false } };
        harness.RunAll("cell",
            new[]
            {
                "let mutable runs = 0",
                Cell(
                    "runs <- runs + 1",
                    "printfn \"side effect %d\" runs",
                    "[<ReflectedDefinition>]",
                    "let rd x =",
                    "    let z = x * 2",
                    "    z",
                    "rd 3"),
                "runs",
            });

        Assert.AreEqual("", string.Join("\n", harness.Differences), harness.Log.ToString());
        Assert.AreEqual(1, harness.Refused.Count);
        StringAssert.Contains(harness.Refused[0], "FS453");
    }

    [TestMethod]
    public void TheInsertedText_DrawsNoWarningAtAnyWarningSetting()
    {
        var cells = new[]
        {
            Cell("let compute x =", "    let doubled = x * 2", "    let shifted =", "        let tmp = doubled + 1", "        tmp * 10",
                "    doubled + shifted", "let answer = compute 5", "answer"),
            Cell("let work (n: int) = task {", "    let a = n + 1", "    do! System.Threading.Tasks.Task.Delay(1)", "    return a * 2", "}",
                "(work 4).Result"),
            Cell("let nums = seq {", "    for i in 1 .. 3 do", "        yield i * 10", "}", "let evens = [ for i in 1 .. 6 do",
                "                if i % 2 = 0 then", "                    i ]", "(List.ofSeq nums, evens)"),
            Cell("let describe n =", "    match n with", "    | 0 -> \"zero\"", "    | _ ->", "        let s = string n", "        s",
                "let safe () =", "    try", "        failwith \"x\"", "    with ex ->", "        ex.Message", "(describe 3, safe ())"),
        };

        foreach (var level in new[] { 0, 3, 4, 5 })
        {
            var args = FSharpKernelOptions.DefaultArgs.Concat(new[] { "--warnon:1182" }).ToList();
            using var harness = new EquivalenceHarness(new FSharpKernelOptions { WarningLevel = level, FsiArgs = args });
            harness.RunAll($"level {level}", cells);
            AssertEquivalent(harness);
            Assert.AreEqual(cells.Length, harness.Prepared.Count, $"Every cell is prepared at warning level {level}.");
        }
    }

    [TestMethod]
    public void OneQuotingCall_LeavesTheRestOfTheCellStopping()
    {
        using var harness = RunQuoting(Cell(
            "open System.Linq",
            "let data = [1..10].AsQueryable()",
            "let evens = data.Where(fun x -> x % 2 = 0) |> Seq.toList",
            "let total =",
            "    evens |> List.sum",
            "total"));

        CollectionAssert.IsSubsetOf(new[] { 2, 3, 4, 5, 6 }, StoppedLines(harness));
    }

    [TestMethod]
    public void ALambdaThatCallsAMemberThatMayQuote_KeepsItsOwnStops()
    {
        // Serialize takes a value of any type, so a lambda handed to it directly could be quoted.
        // A lambda that only calls it, in the middle of a larger application, is code.
        using var harness = RunQuoting(
            Cell(
                "let xs = [ 1; 2 ]",
                "xs |> List.map (fun x ->",
                "    let json = System.Text.Json.JsonSerializer.Serialize(x)",
                "    json.Length)",
                "|> List.sum"),
            Cell(
                "List.fold (fun acc (x: int) ->",
                "    let json = System.Text.Json.JsonSerializer.Serialize(x)",
                "    acc + json) \"\" [ 1; 2 ]"),
            Cell(
                "System.Text.Json.JsonSerializer.Deserialize<int list>(\"[1,2]\")",
                "|> List.map (fun x ->",
                "    let y = x + 1",
                "    y * 2)"),
            Cell(
                "let job = new System.Threading.Tasks.Task<string>(fun () ->",
                "    let json = System.Text.Json.JsonSerializer.Serialize(5)",
                "    json)",
                "job.RunSynchronously()",
                "job.Result"),
            Cell(
                "type Holder() =",
                "    member val F : System.Func<int, string> = null with get, set",
                "let holder = Holder()",
                "let get () = holder",
                "get().F <- (fun x ->",
                "    let json = System.Text.Json.JsonSerializer.Serialize(x)",
                "    json)",
                "holder.F.Invoke 5"));

        CollectionAssert.IsSubsetOf(new[] { 3, 4 }, StoppedLines(harness, 0));
        CollectionAssert.IsSubsetOf(new[] { 2, 3 }, StoppedLines(harness, 1));
        CollectionAssert.IsSubsetOf(new[] { 3, 4 }, StoppedLines(harness, 2));
        CollectionAssert.IsSubsetOf(new[] { 2, 3 }, StoppedLines(harness, 3));
        CollectionAssert.IsSubsetOf(new[] { 6, 7 }, StoppedLines(harness, 4));
    }

    [TestMethod]
    public void AMemberThatQuotes_IsFoundHoweverItIsReached()
    {
        // The member that quotes is called on the result of an expression, at the end of a chain,
        // ahead of a pipe, through parentheses, with `new`, or by setting a property of a result.
        using var harness = RunQuoting(
            Cell(
                "open System.Linq",
                "let q =",
                "    [1; 2; 3].AsQueryable().Where(fun x ->",
                "        x > 1).Select(fun x ->",
                "        x * 2)",
                "q |> Seq.toList |> List.map (fun x ->",
                "    let y = x + 1",
                "    y)",
                "q.Expression.ToString()"),
            Cell(
                "[1; 2; 3].AsQueryable().Where(fun x ->",
                "    x > 1)",
                "|> Seq.toList"),
            Cell(
                "[1; 2].AsQueryable().Select<int, int>(fun x ->",
                "    x + 1).Expression.ToString()"),
            Cell(Expressions + "type G() =",
                "    member _.Id<'T>(x: 'T) = x",
                "let make () = G()",
                "let e = make().Id<Expression<Func<int,int>>>(fun x ->",
                "    x + 1)",
                "e.ToString()"),
            Cell(Expressions + "type C<'T>(e: Expression<Func<int,int>>) =",
                "    member _.S = e.ToString()",
                "let c = new C<int>(fun x ->",
                "    x + 1)",
                "c.S"),
            Cell(Expressions + "type H() =",
                "    member val E : Expression<Func<int,int>> = null with get, set",
                "let h = H()",
                "let get () = h",
                "get().E <- (fun x ->",
                "    x + 1)",
                "h.E.ToString()"),
            Cell(
                "type Q =",
                "    static member Of([<ReflectedDefinition>] e: Quotations.Expr<int -> int>) = e.ToString()",
                "(Q.Of) (fun x ->",
                "    x + 1)"));

        CollectionAssert.DoesNotContain(StoppedLines(harness, 0), 4);
        CollectionAssert.DoesNotContain(StoppedLines(harness, 0), 5);
        CollectionAssert.IsSubsetOf(new[] { 7, 8 }, StoppedLines(harness, 0));
        CollectionAssert.DoesNotContain(StoppedLines(harness, 1), 2);
    }

    [TestMethod]
    public void OrdinaryMemberCalls_KeepTheStopsInsideTheirLambdas()
    {
        using var harness = RunQuoting(
            Cell(
                "let ran = System.Threading.Tasks.Task.Run(fun () ->",
                "    let a = 1",
                "    a + 1)",
                "ran.Result"),
            Cell(
                "let hits = System.Collections.Concurrent.ConcurrentBag<int>()",
                "System.Threading.Tasks.Parallel.For(0, 3, fun i ->",
                "    let doubled = i * 2",
                "    hits.Add doubled) |> ignore",
                "hits.Count"),
            Cell(
                "let xs = System.Collections.Generic.List<int>([1; 2])",
                "let mutable sum = 0",
                "xs.ForEach(fun x ->",
                "    let y = x * 10",
                "    sum <- sum + y)",
                "sum"),
            Cell(
                "Async.RunSynchronously(async {",
                "    let a = 20",
                "    return a + 1 })"));

        CollectionAssert.Contains(StoppedLines(harness, 0), 2);
        CollectionAssert.Contains(StoppedLines(harness, 1), 3);
        CollectionAssert.Contains(StoppedLines(harness, 2), 4);
        CollectionAssert.Contains(StoppedLines(harness, 3), 2);
    }

    [TestMethod]
    public void AGenericValue_IsNeverReadToBeShown()
    {
        // Reading a value that takes type parameters runs its body again.
        using var harness = new EquivalenceHarness { StepEverything = false };
        var stops = harness.Run("made", Cell(
            "let made<'T> : 'T list =",
            "    printfn \"made\"",
            "    []",
            "let a : int list = made",
            "let b = 2",
            "b"), breakpoints: new[] { 6 });
        harness.Run("armed", Cell(
            "let mutable armed = false",
            "let boom<'T> : 'T list =",
            "    if armed then failwith \"boom\"",
            "    []",
            "let a2 : int list = boom",
            "armed <- true",
            "let b2 = 2",
            "b2"), breakpoints: new[] { 8 });
        harness.Run("generalized", Cell("let empty = []", "let c = 3", "c"), breakpoints: new[] { 3 });

        AssertEquivalent(harness);
        var names = harness.Stops.SelectMany(s => s.Stop.Frames[0].Variables.Select(v => v.Name)).ToList();
        CollectionAssert.DoesNotContain(names, "made");
        CollectionAssert.DoesNotContain(names, "boom");
        CollectionAssert.DoesNotContain(names, "empty");
        CollectionAssert.Contains(names, "a");
    }

    [TestMethod]
    public void ARecursiveValue_IsNotReadBeforeItIsReady()
    {
        using var harness = RunNotebook(
            Cell(
                "let rec v : int = f 0",
                "and f n =",
                "    printfn \"in f\"",
                "    if n > 0 then v else 42",
                "v"),
            Cell(
                "let g () =",
                "    let rec h n =",
                "        printfn \"in h\"",
                "        if n > 0 then List.length w else 7",
                "    and w : int list = [ h 0 ]",
                "    w",
                "g ()"));

        AssertEquivalent(harness);

        // Inside the group's own bodies the value is not ready to be read; after it, it is.
        Assert.IsFalse(harness.Stops.Any(s => s.Stop.Frames[0].Line == 3 && s.Stop.Frames[0].Variables.Any(v => v.Name == "v")));
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Line == 5 && s.Stop.Frames[0].Variables.Any(v => v.Name == "v" && v.Value == "42")));
        var stops = string.Join(" | ", harness.Stops.Select(s => s.Stop.Frames[0].Line + ":" + string.Join(",", s.Stop.Frames[0].Variables.Select(v => v.Name + "=" + v.Value))));
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Name == "h" && s.Stop.Frames[0].Line == 4), stops);
        Assert.IsFalse(harness.Stops.Any(s => s.Stop.Frames[0].Name == "h" && s.Stop.Frames[0].Variables.Any(v => v.Name == "w")), stops);
        Assert.IsTrue(harness.Stops.Any(s => s.Stop.Frames[0].Line == 6 && s.Stop.Frames[0].Variables.Any(v => v.Name == "w" && v.Value == "[7]")), stops);
    }

    [TestMethod]
    public void ACapturedName_NeverRunsAMemberOfTheSameName()
    {
        using var harness = RunNotebook(
            Cell("type Noisy =", "    static member Tick = (printfn \"Tick read\"; 7)", "let Tick = 0"),
            Cell("printfn \"%d\" Tick", "open type Noisy", "let q = 2", "q"));

        AssertEquivalent(harness);
    }

    [TestMethod]
    public void AValueHiddenByAnOpen_IsLeftOutOfTheVariables()
    {
        using var harness = new EquivalenceHarness { StepEverything = false };
        harness.Run("defining", Cell("module M =", "    let answer = 99", "let answer = 1"));
        var stops = harness.Run("reading", Cell("let before = answer", "open M", "let after = answer", "after"),
            breakpoints: new[] { 4 });

        AssertEquivalent(harness);
        var names = stops.Single().Frames[0].Variables.Select(v => v.Name).ToArray();
        CollectionAssert.Contains(names, "before");
        CollectionAssert.Contains(names, "after");
        CollectionAssert.DoesNotContain(names, "answer", "`answer` no longer means the value from the earlier cell here.");
        Assert.AreEqual(0, harness.Notes.Count, string.Join("\n", harness.Notes));
    }

    [TestMethod]
    public void OpenAtTheTopOfACell_KeepsItsVariables()
    {
        using var harness = new EquivalenceHarness { StepEverything = false };
        harness.Run("defining", "let answer = 41");
        var stops = harness.Run("reading", Cell("open System", "let a = answer + 1", "let b = Math.Max(a, 2)", "b"),
            breakpoints: new[] { 4 });

        AssertEquivalent(harness);
        Assert.AreEqual(0, harness.Notes.Count, string.Join("\n", harness.Notes));
        CollectionAssert.AreEqual(new[] { "b", "a", "answer" }, stops.Single().Frames[0].Variables.Select(v => v.Name).ToArray());
    }

    [TestMethod]
    public void ACellWithManyValues_IsPreparedToABoundedSize()
    {
        // Every statement of the cell's own code could show every value declared above it, and
        // every value from earlier cells it reads. Written out for each statement, that grows with
        // the square of the cell's length.
        using var harness = new EquivalenceHarness { StepEverything = false };
        harness.Run("earlier", string.Join("\n", Enumerable.Range(1, 120).Select(i => $"let e{i} = {i}")));

        var lines = Enumerable.Range(1, 400).Select(i => $"let v{i} = {i} + e{1 + i % 120}").ToList();
        lines.Add("let total () =");
        lines.AddRange(Enumerable.Range(1, 100).Select(i => $"    let w{i} = v{i} + {i}"));
        lines.Add("    w1 + w100");
        lines.Add("total ()");
        var cell = string.Join("\n", lines);
        harness.Run("large", cell);

        AssertEquivalent(harness);
        var (_, text, probes) = harness.Prepared.Single(p => p.Label == "large");
        var captured = probes.Sum(p => p.Names.Length);
        Assert.IsTrue(captured <= FSharpCellRewriter.MaxCapturedPerCell, $"{captured} values captured in all.");
        Assert.IsTrue(probes.All(p => p.Names.Length > 0), "Every statement still shows something.");
        Assert.IsTrue(text.Length < 25 * cell.Length, $"The prepared text is {text.Length} characters for a cell of {cell.Length}.");
    }

    [TestMethod]
    public void UnsupportedCells_SayWhy()
    {
        using var harness = new EquivalenceHarness();
        harness.Run("semicolons", "let a = 1;;\nlet b = a + 1\nb");
        harness.Run("line directive", "# 10\nlet c = 1\nc");
        harness.Run("conditional", "#if INTERACTIVE\nlet d = 1\n#else\nlet d = 2\n#endif\nd");
        harness.Run("reserved name", "let __verso_x = 1\n__verso_x + 1");
        harness.Run("time", "let e = 1\n#time \"off\"\nlet f = e + 1\nf");

        Assert.AreEqual("", string.Join("\n", harness.Differences));
        CollectionAssert.AreEqual(
            new[]
            {
                "semicolons: the cell contains ';;'",
                "line directive: the cell contains a line directive",
                "conditional: the cell uses conditional compilation",
                "reserved name: the cell uses a name reserved for the debugger",
                "time: the cell uses the #time directive",
            },
            harness.Refused);
    }
}
