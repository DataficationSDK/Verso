using System.Text.Json;
using System.Text.RegularExpressions;

namespace Verso.FSharp.Tests.Kernel.Debugging;

/// <summary>
/// Every F# cell this repository ships, in its sample notebooks and in its documentation, run as
/// written and prepared for debugging, side by side. These are the cells a user is most likely to
/// try first.
/// </summary>
[TestClass]
[DoNotParallelize] // Console.Out is process-wide
public sealed class RepositoryCellsTests
{
    private static readonly Regex FencedFSharp = new(@"```fsharp\r?\n(.*?)```", RegexOptions.Singleline);

    [TestMethod]
    public void EveryFSharpCellInTheRepository_RewritesToTheSameBehaviour()
    {
        var root = RepositoryRoot();
        var notebooks = Notebooks(root).ToList();
        Assert.IsTrue(notebooks.Count >= 5, "The repository's F# samples were not found.");

        var report = new List<string>();
        var cellCount = 0;
        var prepared = 0;
        var stops = 0;
        foreach (var (name, cells) in notebooks)
        {
            using var harness = new EquivalenceHarness();
            harness.RunAll(name, cells);
            cellCount += cells.Count;
            prepared += harness.Prepared.Count;
            stops += harness.Stops.Count;

            report.AddRange(harness.Differences);

            // A repository cell the debugger cannot prepare is a gap worth knowing about. None is
            // expected: each is reviewed before it is accepted here.
            report.AddRange(harness.Refused.Select(r => "refused " + r));
        }

        Console.WriteLine($"{cellCount} cells in {notebooks.Count} notebooks: {prepared} prepared, " +
            $"{report.Count(r => r.StartsWith("refused", StringComparison.Ordinal))} refused, {stops} stops.");
        Assert.IsTrue(cellCount >= 30, $"Only {cellCount} cells were found.");

        // Most of them have something to stop at; the rest only declare types or do not compile
        // on their own, as some documentation snippets do not.
        Assert.IsTrue(prepared >= 25, $"Only {prepared} of {cellCount} cells were prepared.");
        Assert.IsTrue(stops >= 150, $"Only {stops} stops were made.");
        Assert.AreEqual("", string.Join("\n", report));
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Verso.sln")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Could not find the repository root.");
    }

    private static IEnumerable<(string Name, List<string> Cells)> Notebooks(string root)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "samples"), "*.verso", SearchOption.AllDirectories))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var defaultKernel = document.RootElement.TryGetProperty("metadata", out var metadata)
                && metadata.TryGetProperty("defaultKernel", out var kernel) ? kernel.GetString() : null;

            var cells = new List<string>();
            foreach (var cell in document.RootElement.GetProperty("cells").EnumerateArray())
            {
                if (cell.GetProperty("type").GetString() != "code") continue;
                var language = cell.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String
                    ? l.GetString() : defaultKernel;
                if (language == "fsharp") cells.Add(cell.GetProperty("source").GetString() ?? "");
            }

            if (cells.Count == 0) continue;

            // The parameters sample reads values the notebook declares; an ordinary run is given them.
            if (file.Contains("parameters", StringComparison.Ordinal))
                cells.Insert(0, "let category = \"Electronics\"\nlet minPrice = 10.0\nlet maxResults = 5L\nlet inStockOnly = true");

            yield return (Path.GetRelativePath(root, file), Runnable(cells));
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "samples"), "*.ipynb", SearchOption.AllDirectories))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var cells = new List<string>();
            foreach (var cell in document.RootElement.GetProperty("cells").EnumerateArray())
            {
                if (cell.GetProperty("cell_type").GetString() != "code") continue;
                var raw = cell.GetProperty("source");
                var source = raw.ValueKind == JsonValueKind.Array
                    ? string.Concat(raw.EnumerateArray().Select(s => s.GetString()))
                    : raw.GetString() ?? "";
                var isFSharp = source.StartsWith("#!fsharp", StringComparison.Ordinal)
                    || (cell.TryGetProperty("metadata", out var metadata)
                        && metadata.ToString().Contains("\"fsharp\"", StringComparison.Ordinal));
                if (!isFSharp) continue;

                // The import takes the language line off, as Verso does.
                if (source.StartsWith("#!fsharp", StringComparison.Ordinal))
                    source = source[(source.IndexOf('\n') + 1)..];
                cells.Add(source);
            }

            if (cells.Count > 0) yield return (Path.GetRelativePath(root, file), Runnable(cells));
        }

        var markdown = Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories)
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f)))
            .Where(f => !f.Relative.Split(Path.DirectorySeparatorChar)
                .Any(part => part.StartsWith('.') || part is "node_modules" or "bin" or "obj"))
            .Select(f => f.Full);
        foreach (var file in markdown)
        {
            var cells = FencedFSharp.Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value).ToList();
            if (cells.Count > 0) yield return (Path.GetRelativePath(root, file), Runnable(cells));
        }
    }

    // A cell that downloads a package needs the network, and a magic command is not F#.
    private static List<string> Runnable(List<string> cells)
        => cells.Where(c => !c.Contains("#r \"nuget:", StringComparison.Ordinal)
                && !c.TrimStart().StartsWith("#!", StringComparison.Ordinal))
            .ToList();
}
