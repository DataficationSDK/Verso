using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using FSharp.Compiler.Syntax;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Range = FSharp.Compiler.Text.Range;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// Flattens an F# syntax tree into a list of its nodes, each with its kind, its fields and its
/// position, so that two parses can be compared node for node.
/// </summary>
/// <remarks>
/// <para>
/// This is how a rewritten cell is shown to mean what the original meant before it runs. With the
/// inserted checks and call entries taken out, the rewritten tree must be the original tree exactly:
/// the same kinds of node, nested the same way, with the same names and constants, at the same
/// lines and columns. Line directives make the lines agree, and the rewriter never moves a token
/// sideways, so any difference means an insertion changed how F# read the code around it.
/// </para>
/// <para>
/// The walk is generic: every field the F# compiler declares on a syntax node is visited, so a node
/// kind added in a later compiler is compared too rather than skipped. Trivia (keyword positions,
/// comments) and documentation are left out; they carry no meaning.
/// </para>
/// </remarks>
internal static class SyntaxShape
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Fields = new();

    private static readonly string[] ArmedPath = { "Debugging", "FSharpCellProbes", "Armed" };

    // The file and module nodes span the whole cell, and their extent can follow the first inserted
    // line rather than the first line of code. Their children are compared; their own extent is not.
    private static readonly HashSet<string> Roots = new(StringComparer.Ordinal)
    {
        nameof(ParsedInput), nameof(ParsedImplFileInput), nameof(SynModuleOrNamespace), nameof(QualifiedNameOfFile),
    };

    /// <summary>
    /// Lists a tree's nodes in order.
    /// </summary>
    /// <param name="tree">The parse tree.</param>
    /// <param name="skipInserted">
    /// Whether to leave out the checks and call entries the rewriter inserts, counting them instead.
    /// </param>
    /// <param name="mapLine">Turns a line the parser reports into the cell line it stands for.</param>
    /// <param name="probes">How many inserted checks were found, each standing as a statement of its own.</param>
    /// <param name="enters">How many inserted call entries were found, each opening a body.</param>
    public static List<string> Of(
        ParsedInput tree, bool skipInserted, Func<int, int> mapLine, out int probes, out int enters)
    {
        var walker = new Walker(skipInserted, mapLine);
        walker.Walk(tree);
        probes = walker.Probes;
        enters = walker.Enters;
        return walker.Output;
    }

    private sealed class Walker
    {
        private readonly bool _skipInserted;
        private readonly Func<int, int> _mapLine;

        public Walker(bool skipInserted, Func<int, int> mapLine)
        {
            _skipInserted = skipInserted;
            _mapLine = mapLine;
        }

        // A lambda's body is reachable twice, as written and as F# desugars it, so the inserted
        // nodes found are counted once each.
        private readonly HashSet<object> _probes = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<object> _enters = new(ReferenceEqualityComparer.Instance);

        public List<string> Output { get; } = new();
        public int Probes => _probes.Count;
        public int Enters => _enters.Count;

        public void Walk(object? node) => Walk(node, positionless: false);

        private void Walk(object? node, bool positionless)
        {
            switch (node)
            {
                case null:
                    Output.Add("-");
                    return;
                case string text:
                    Output.Add("\"" + text + "\"");
                    return;
                case Range when positionless:
                    return;
                case Ident ident when positionless:
                    Output.Add("id " + ident.idText);
                    return;
                case Range range:
                    Output.Add("@" + _mapLine(range.StartLine) + "," + range.StartColumn + "-" + _mapLine(range.EndLine) + "," + range.EndColumn);
                    return;
                case Ident ident:
                    Output.Add("id " + ident.idText + "@" + _mapLine(ident.idRange.StartLine) + "," + ident.idRange.StartColumn);
                    return;
                case SynExpr.Sequential sequential when _skipInserted && IsProbe(sequential.expr1):
                    _probes.Add(sequential.expr1);
                    Walk(sequential.expr2);
                    return;
                case SynExpr.LetOrUse letOrUse when _skipInserted && IsEnter(letOrUse.Item):
                    _enters.Add(letOrUse.Item);
                    Walk(letOrUse.Item.Body);
                    return;
            }

            var type = node.GetType();
            if (type.IsPrimitive || type.IsEnum || node is decimal)
            {
                Output.Add(Convert.ToString(node, CultureInfo.InvariantCulture) ?? "");
                return;
            }

            // The contents of a byte string, or of any constant the parser keeps as an array.
            if (node is Array array)
            {
                Output.Add("array " + array.Length);
                foreach (var item in array) Walk(item);
                return;
            }

            if (IsGeneric(type, typeof(FSharpOption<>)) || IsGeneric(type, typeof(FSharpValueOption<>)))
            {
                Walk(type.GetProperty("Value")!.GetValue(node));
                return;
            }

            if (node is ITuple tuple)
            {
                for (var i = 0; i < tuple.Length; i++)
                    Walk(tuple[i]);
                return;
            }

            if (node is IEnumerable items && type.Namespace?.StartsWith("Microsoft.FSharp.Collections", StringComparison.Ordinal) == true)
            {
                if (positionless)
                {
                    foreach (var item in items) Walk(item, positionless: true);
                    return;
                }

                var count = 0;
                var start = Output.Count;
                Output.Add("[");
                foreach (var item in items)
                {
                    if (_skipInserted && item is SynModuleDecl.Expr { expr: var expr } && IsProbe(expr))
                    {
                        _probes.Add(expr);
                        continue;
                    }
                    Walk(item);
                    count++;
                }
                Output[start] = "[" + count;
                Output.Add("]");
                return;
            }

            var ns = type.Namespace ?? "";
            if (ns.StartsWith("FSharp.Compiler.SyntaxTrivia", StringComparison.Ordinal)
                || ns.StartsWith("FSharp.Compiler.Xml", StringComparison.Ordinal))
            {
                // Keyword positions, comments and documentation carry no meaning.
                return;
            }

            if (!ns.StartsWith("FSharp.Compiler.Syntax", StringComparison.Ordinal))
            {
                // Something the walk does not know how to compare. Its kind at least must match.
                Output.Add("? " + type.FullName);
                return;
            }

            // Where the compiler puts the debugger's sequence points. The parser decides some of
            // them from the shape around a node (a `let` whose right-hand side is a block gets none
            // of its own), and they change nothing the code does.
            var caseOwner = type.DeclaringType is { } owner && owner.Namespace == ns ? owner : type;
            if (caseOwner.Name.StartsWith("DebugPointAt", StringComparison.Ordinal))
                return;

            var kind = type.DeclaringType is { } declaring && declaring.Namespace == ns
                ? declaring.Name + "." + type.Name
                : type.Name;
            Output.Add(kind);

            var root = Roots.Contains(type.DeclaringType?.Name ?? type.Name) || Roots.Contains(type.Name);
            foreach (var field in FieldsOf(type))
            {
                // Every identifier in the file, inserted ones included; the tree itself carries them.
                if (field.Name == "identifiers") continue;

                var value = field.GetValue(node);
                Walk(value, positionless: root && value is Range or Ident or FSharpList<Ident>);
            }
        }

        private static PropertyInfo[] FieldsOf(Type type) => Fields.GetOrAdd(type, t => t
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(p => (Property: p, Mapping: p.GetCustomAttribute<CompilationMappingAttribute>()))
            .Where(p => p.Mapping is not null && (p.Mapping.SourceConstructFlags & SourceConstructFlags.KindMask) == SourceConstructFlags.Field)
            .OrderBy(p => p.Mapping!.SequenceNumber)
            .Select(p => p.Property)
            .ToArray());

        private static bool IsGeneric(Type type, Type definition)
            => type.IsGenericType && type.GetGenericTypeDefinition() == definition;
    }

    /// <summary>
    /// Whether an expression is a check the rewriter inserted.
    /// </summary>
    internal static bool IsProbe(SynExpr e)
    {
        // `if FSharpCellProbes.Armed then if FSharpCellProbes.Hit(...) then ...`, neither with an else.
        if (e is not SynExpr.IfThenElse { elseExpr: null, ifExpr: SynExpr.LongIdent armed, thenExpr: SynExpr.IfThenElse { elseExpr: null } })
            return false;

        var ids = armed.longDotId.LongIdent.Select(id => id.idText).ToArray();
        return ids.Length >= ArmedPath.Length && ids.Skip(ids.Length - ArmedPath.Length).SequenceEqual(ArmedPath);
    }

    /// <summary>
    /// Whether a <c>let</c> is a call entry the rewriter inserted.
    /// </summary>
    internal static bool IsEnter(SynLetOrUse letOrUse)
        => letOrUse.Bindings.Length == 1
            && !letOrUse.IsBang
            && letOrUse.Bindings.Head.headPat is SynPat.Named { ident: var name }
            && name.ident.idText == FSharpCellRewriter.FrameName;
}
