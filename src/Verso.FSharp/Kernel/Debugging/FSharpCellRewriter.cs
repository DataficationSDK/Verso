using System.Text;
using System.Text.RegularExpressions;
using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.Symbols;
using FSharp.Compiler.Syntax;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Range = FSharp.Compiler.Text.Range;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// Makes an F# cell pausable by writing a check ahead of each of its statements, and a numbered
/// entry at the start of each function body, into the cell's text.
/// </summary>
/// <remarks>
/// <para>
/// F# reads layout: a line's column decides what it belongs to. So nothing is ever inserted in
/// front of code on its own line, which would move that code to the right. Each check is a new line
/// of its own, written at the column of the statement it guards, and a <c># N</c> line directive
/// before the statement tells F# Interactive which of the cell's lines it is. Every original token
/// keeps its line and column, so compile errors, the lines in a stack trace, and the layout rules
/// all read the text as they read the cell.
/// </para>
/// <para>
/// A body that starts part way along a line, such as the <c>x * x</c> of <c>let square x = x * x</c>,
/// is moved down rather than over: the line is split after the <c>=</c>, <c>-&gt;</c>,
/// <c>then</c> or <c>else</c> before it, and the rest is padded so it starts at the column it had.
/// A split is made only there, only when that keyword's construct starts its own line, and only
/// when the body runs to the end of its line.
/// </para>
/// <para>
/// Checks go only where a statement may stand: in the body of a function, method, lambda, match
/// arm, branch, loop, or <c>try</c>, in a <c>task</c>, <c>backgroundTask</c>, <c>async</c> or
/// <c>seq</c> body, in a list or array comprehension, and between the cell's own declarations.
/// Anything this class does not recognise is left exactly as written. The text it produces is
/// checked against the cell (<see cref="Verify"/>) before it is ever run.
/// </para>
/// <para>
/// Functions get no <c>try</c>/<c>finally</c>. F# Interactive turns calls in tail position into tail
/// calls, and a deeply recursive cell relies on that; wrapping a body would make the same cell
/// overflow the stack while debugging. A call is numbered on entry instead, and needs nothing on exit.
/// </para>
/// </remarks>
internal sealed class FSharpCellRewriter
{
    internal const string FrameName = "__verso_f";
    private const string Probes = "global.Verso.FSharp.Kernel.Debugging.FSharpCellProbes";
    private const string Box = "global.Microsoft.FSharp.Core.Operators.box";
    private const string RootFrame = "0L";

    // A cell that touches a great many values would otherwise repeat every one of them at every
    // statement.
    private const int MaxCapturedPerStatement = 96;

    private static readonly Regex LineDirective = new(@"^[ \t]*#[ \t]*(line[ \t]+)?\d", RegexOptions.Multiline);
    private static readonly Regex PlainName = new(@"^[A-Za-z_][A-Za-z0-9_']*$");
    private static readonly Regex Int32Abbreviation = new(@"\bint32\b");
    private static readonly HashSet<string> AllowedHashDirectives = new(StringComparer.Ordinal) { "nowarn", "warnon", "time" };
    private static readonly HashSet<string> WarnsOnUse = new(StringComparer.Ordinal)
    {
        "ObsoleteAttribute", "ExperimentalAttribute", "CompilerMessageAttribute",
    };

    private static readonly HashSet<string> CoreBuilders = new(StringComparer.Ordinal) { "task", "backgroundTask", "async", "seq" };

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract", "and", "as", "assert", "base", "begin", "class", "default", "delegate", "do", "done",
        "downcast", "downto", "elif", "else", "end", "exception", "extern", "false", "finally", "fixed",
        "for", "fun", "function", "global", "if", "in", "inherit", "inline", "interface", "internal",
        "lazy", "let", "match", "member", "module", "mutable", "namespace", "new", "not", "null", "of",
        "open", "or", "override", "private", "public", "rec", "return", "select", "sig", "static",
        "struct", "then", "to", "true", "try", "type", "upcast", "use", "val", "void", "when", "while",
        "with", "yield", "const", "break", "checked", "component", "constraint", "continue", "event",
        "external", "include", "mixin", "parallel", "process", "protected", "pure", "sealed", "tailcall",
        "trait", "virtual",
    };

    private readonly string[] _lines;
    private readonly bool _captureVariables;
    private readonly Dictionary<(int Line, int Col), FSharpSymbolUse> _definitions = new();
    private readonly Dictionary<(int Line, int Col), List<FSharpSymbolUse>> _usesAt = new();
    private readonly List<TopDeclaration> _topDeclarations = new();
    private readonly List<Captured> _earlierInCell = new();
    private readonly HashSet<string> _sessionValueNames;

    private readonly SortedDictionary<(int Line, int Col), List<Insert>> _inserts = new();
    private readonly HashSet<(int Line, int Col)> _splits = new();
    private readonly List<Site> _sites = new();
    private readonly List<FSharpFunctionInfo> _functions = new();
    private int _enterCount;
    private int _nextMutableScope = 1;

    private FSharpCellRewriter(string code, IReadOnlyCollection<string> sessionValueNames, bool captureVariables)
    {
        _lines = code.Split('\n');
        _captureVariables = captureVariables;
        _sessionValueNames = new HashSet<string>(sessionValueNames, StringComparer.Ordinal);
    }

    /// <summary>
    /// Works out where a cell can stop.
    /// </summary>
    /// <param name="code">The cell's text, exactly as it will be run.</param>
    /// <param name="parse">The parse of that text as the session's next interaction.</param>
    /// <param name="check">The type check of that text against the session, for the variables' types.</param>
    /// <param name="sessionValueNames">The names of the values earlier cells left in the session.</param>
    /// <param name="captureVariables">Whether stops should report the variables in scope.</param>
    /// <returns>
    /// The plan, which has no probes when the cell only declares things, and a
    /// <see cref="Plan.Refusal"/> when the cell holds something this rewriter does not handle.
    /// </returns>
    public static Plan Analyze(
        string code, FSharpParseFileResults parse, FSharpCheckFileResults check,
        IReadOnlyCollection<string> sessionValueNames, bool captureVariables)
    {
        if (parse.ParseTree is not ParsedInput.ImplFile { Item: var file })
            return Plan.Refused("the cell is not an implementation file");

        var refusal = CheckSupported(code, file, check);
        if (refusal is not null)
            return Plan.Refused(refusal);

        var rewriter = new FSharpCellRewriter(code, sessionValueNames, captureVariables);
        rewriter.ReadSymbols(file.Contents.Head.decls, check);
        rewriter.Run(file.Contents.Head);
        return rewriter.ToPlan();
    }

    // ------------------------------------------------------------------ what is not handled

    private static string? CheckSupported(string code, ParsedImplFileInput file, FSharpCheckFileResults check)
    {
        if (file.Contents.Length != 1)
            return "the cell holds more than one module or namespace";

        // Names the rewriter writes into the text. A cell using them itself could be confused with
        // what was inserted.
        if (code.Contains("__verso", StringComparison.Ordinal))
            return "the cell uses a name reserved for the debugger";

        // Separates interactions, which F# Interactive runs one at a time.
        if (code.Contains(";;", StringComparison.Ordinal))
            return "the cell contains ';;'";

        // The cell would number its own lines, and the inserted directives would fight it.
        if (LineDirective.IsMatch(code))
            return "the cell contains a line directive";

        if (file.Trivia.ConditionalDirectives.Length > 0)
            return "the cell uses conditional compilation";

        foreach (var directive in file.HashDirectives)
        {
            if (!AllowedHashDirectives.Contains(directive.ident))
                return "the cell uses the #" + directive.ident + " directive";
        }

        var nested = FindUnsupportedDeclaration(file.Contents.Head.decls);
        if (nested is not null)
            return nested;

        // A method can ask for its argument as a quotation, which turns the code written in the
        // call into data the method reads. A check written into that code would change the data.
        foreach (var use in check.GetAllUsesOfAllSymbolsInFile(FSharpOption<CancellationToken>.None))
        {
            if (use.Symbol is not FSharpMemberOrFunctionOrValue member || use.IsFromDefinition) continue;
            try
            {
                foreach (var group in member.CurriedParameterGroups)
                {
                    foreach (var parameter in group)
                    {
                        if (parameter.Attributes.Any(a => a.AttributeType.LogicalName.StartsWith("ReflectedDefinition", StringComparison.Ordinal)))
                            return "the cell calls a method that quotes its argument";
                    }
                }
            }
            catch
            {
                // A symbol FCS cannot fully describe has no parameters to look at.
            }
        }

        return null;
    }

    private static string? FindUnsupportedDeclaration(FSharpList<SynModuleDecl> decls)
    {
        foreach (var decl in decls)
        {
            switch (decl)
            {
                case SynModuleDecl.HashDirective hash when !AllowedHashDirectives.Contains(hash.hashDirective.ident):
                    return "the cell uses the #" + hash.hashDirective.ident + " directive";
                case SynModuleDecl.Attributes:
                    return "the cell declares attributes for the whole module";
                case SynModuleDecl.NamespaceFragment:
                    return "the cell declares a namespace";
                case SynModuleDecl.NestedModule nestedModule:
                {
                    var inner = FindUnsupportedDeclaration(nestedModule.decls);
                    if (inner is not null) return inner;
                    break;
                }
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ symbols

    private void ReadSymbols(FSharpList<SynModuleDecl> decls, FSharpCheckFileResults check)
    {
        foreach (var decl in decls)
            _topDeclarations.Add(new TopDeclaration(decl.Range));

        var uses = check.GetAllUsesOfAllSymbolsInFile(FSharpOption<CancellationToken>.None).ToArray();
        foreach (var use in uses)
        {
            var position = (use.Range.StartLine, use.Range.StartColumn);
            if (use.IsFromDefinition && use.Symbol is FSharpMemberOrFunctionOrValue)
                _definitions[position] = use;

            if (!_usesAt.TryGetValue(position, out var here))
                _usesAt[position] = here = new List<FSharpSymbolUse>();
            here.Add(use);
        }

        if (!_captureVariables) return;

        foreach (var use in uses)
        {
            if (use.IsFromDefinition || use.Symbol is not FSharpMemberOrFunctionOrValue value) continue;

            var top = TopDeclarationAt(use.Range.StartLine, use.Range.StartColumn);
            if (top is null) continue;

            var declaredAt = DeclarationOf(value);
            if (declaredAt is { } position && _definitions.TryGetValue(position, out var definition)
                && definition.Symbol.IsEffectivelySameAs(value))
            {
                // A value this cell declares, mentioned here.
                top.Mentioned.Add(position);
                continue;
            }

            // A value an earlier cell left in the session, which this cell reads.
            if (!IsEarlierCellValue(value)) continue;

            var captured = new Captured(
                value.LogicalName, EmitName(value.LogicalName), TypeText(value, use), NullText(value));
            if (captured.Expression is null) continue;

            if (!top.Earlier.Any(c => c.Name == captured.Name)) top.Earlier.Add(captured);
            if (!_earlierInCell.Any(c => c.Name == captured.Name)) _earlierInCell.Add(captured);
        }
    }

    private bool IsEarlierCellValue(FSharpMemberOrFunctionOrValue value)
    {
        try
        {
            return value.IsModuleValueOrMember
                && !value.IsMember
                && !value.IsProperty
                && _sessionValueNames.Contains(value.LogicalName)
                && IsShowable(value, isSelf: false);
        }
        catch
        {
            return false;
        }
    }

    private static (int Line, int Col)? DeclarationOf(FSharpMemberOrFunctionOrValue value)
    {
        try
        {
            var location = value.DeclarationLocation;
            return (location.StartLine, location.StartColumn);
        }
        catch
        {
            return null;
        }
    }

    private TopDeclaration? TopDeclarationAt(int line, int col)
    {
        foreach (var top in _topDeclarations)
        {
            if (Contains(top.Range, line, col)) return top;
        }
        return null;
    }

    private static bool Contains(Range range, int line, int col)
    {
        if (line < range.StartLine || line > range.EndLine) return false;
        if (line == range.StartLine && col < range.StartColumn) return false;
        if (line == range.EndLine && col > range.EndColumn) return false;
        return true;
    }

    private static bool IsShowable(FSharpMemberOrFunctionOrValue value, bool isSelf)
    {
        try
        {
            if (value.IsCompilerGenerated) return false;

            // Reading a value marked obsolete or experimental draws a warning the cell did not.
            if (value.Attributes.Any(a => WarnsOnUse.Contains(a.AttributeType.LogicalName))) return false;

            var type = Strip(value.FullType);
            if (type.IsFunctionType) return false;
            // Tuples, anonymous records and generic parameters have no definition to look at.
            if (!type.HasTypeDefinition) return true;

            var entity = type.TypeDefinition;
            if (entity.IsByRef) return false;
            if (entity.Attributes.Any(a => a.AttributeType.LogicalName == "IsByRefLikeAttribute")) return false;

            // The self identifier of a struct is a reference into the struct, which cannot be boxed.
            if (isSelf && entity.IsValueType) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static FSharpType Strip(FSharpType type)
    {
        while (type.IsAbbreviation) type = type.AbbreviatedType;
        return type;
    }

    private static string TypeText(FSharpMemberOrFunctionOrValue value, FSharpSymbolUse use)
    {
        try
        {
            // A range loop's variable comes back as `int32`, the abbreviation the range operator
            // resolves through. It is the type F# code writes as `int`.
            return Int32Abbreviation.Replace(value.FullType.Format(use.DisplayContext), "int");
        }
        catch
        {
            return "";
        }
    }

    private static string NullText(FSharpMemberOrFunctionOrValue value)
    {
        try
        {
            var type = Strip(value.FullType);
            if (!type.HasTypeDefinition) return "null";
            var name = type.TypeDefinition.TryFullName;
            if (name is null) return "null";
            return name.Value switch
            {
                "Microsoft.FSharp.Core.FSharpOption`1" => "None",
                "Microsoft.FSharp.Core.Unit" => "()",
                _ => "null",
            };
        }
        catch
        {
            return "null";
        }
    }

    // ------------------------------------------------------------------ analysis

    private void Run(SynModuleOrNamespace root)
    {
        var ctx = new Ctx(
            Frame: RootFrame, Function: -1, Scope: null, MutableScope: 0, MutablesCapturable: true,
            ModuleLevel: true, Path: "", Top: null);
        VisitDeclarations(root.decls, ctx, topLevel: true);
    }

    private Ctx VisitDeclarations(FSharpList<SynModuleDecl> decls, Ctx ctx, bool topLevel)
    {
        var index = 0;
        foreach (var decl in decls)
        {
            // Inside a declaration of the cell, only what that declaration mentions is shown.
            var inner = topLevel ? ctx with { Top = _topDeclarations[index] } : ctx;
            index++;

            switch (decl)
            {
                case SynModuleDecl.Let let:
                    ctx = VisitModuleLet(let, ctx, inner);
                    break;

                case SynModuleDecl.Expr expr:
                    AddProbe(expr.expr.Range.StartLine, expr.expr.Range.StartColumn, expr.expr.Range.StartLine,
                        expr.expr.Range.EndLine, ctx);
                    VisitExpr(expr.expr, inner);
                    break;

                case SynModuleDecl.NestedModule nested:
                {
                    if (nested.isRecursive || HasAttribute(nested.moduleInfo.attributes, "ReflectedDefinition"))
                        break;

                    var name = string.Join(".", nested.moduleInfo.longId.Select(id => id.idText));
                    VisitDeclarations(nested.decls, inner with { Path = inner.Path + name + "." }, topLevel: false);
                    break;
                }

                case SynModuleDecl.Types types:
                    VisitTypes(types, inner);
                    break;

                // Opens, type abbreviations, exceptions and directives have nothing to stop at.
            }
        }

        return ctx;
    }

    private Ctx VisitModuleLet(SynModuleDecl.Let let, Ctx ctx, Ctx inner)
    {
        var bindings = let.bindings.ToList();
        var anyValue = bindings.Any(b => !IsFunction(b));
        var leftAlone = bindings.Any(b => b.isInline || IsLiteral(b) || IsReflected(b));

        // Stopping before a definition is pointless, so only a declaration of a value gets a check.
        // Attributes and a doc comment belong to the declaration, so the check goes above them and
        // reports the line of the `let` itself.
        if (anyValue && !let.isRecursive && !leftAlone)
        {
            var reported = bindings[0].trivia.LeadingKeyword.Range.StartLine;
            AddProbe(let.range.StartLine, let.range.StartColumn, reported, let.range.EndLine, ctx);
        }

        var after = ctx;
        foreach (var binding in bindings)
            after = BindNames(after, binding, isStatic: true);

        var bodies = let.isRecursive ? inner with { Scope = after.Scope } : inner;
        foreach (var binding in bindings)
            VisitBinding(binding, bodies with { ModuleLevel = false }, ctx.Path + NameOf(binding.headPat));

        return after;
    }

    private void VisitTypes(SynModuleDecl.Types types, Ctx ctx)
    {
        foreach (var definition in types.typeDefns)
        {
            var info = definition.typeInfo;
            if (HasAttribute(info.attributes, "ReflectedDefinition")) continue;

            var typeName = ctx.Path + string.Join(".", info.longId.Select(id => id.idText));
            var members = definition.members.ToList();
            if (definition.typeRepr is SynTypeDefnRepr.ObjectModel model)
                members.AddRange(model.members);

            foreach (var member in members)
            {
                // Methods only. Constructors, properties, class let bindings and interface
                // implementations sit in positions of their own and are left as written.
                if (member is not SynMemberDefn.Member { memberDefn: var binding }) continue;
                var flags = binding.valData.memberFlags;
                if (flags is null || !flags.Value.MemberKind.IsMember) continue;
                if (!IsFunction(binding) || binding.isInline || IsReflected(binding)) continue;

                VisitFunctionDefinition(binding, ctx with { ModuleLevel = false },
                    typeName + "." + NameOf(binding.headPat), isMember: true);
            }
        }
    }

    private void VisitBinding(SynBinding binding, Ctx ctx, string name)
    {
        if (binding.isInline || IsLiteral(binding) || IsReflected(binding)) return;

        if (IsFunction(binding))
        {
            VisitFunctionDefinition(binding, ctx, name, isMember: false);
            return;
        }

        // A value's right-hand side is a block only when it starts a line of its own. It is never
        // split: it runs once, where it stands.
        var rhs = Unwrap(binding.expr);
        if (StartsLine(rhs.Range.StartLine, rhs.Range.StartColumn))
            VisitBlock(rhs, ctx, forceFirst: false);
        else
            VisitExpr(rhs, ctx, hint: name);
    }

    private void VisitFunctionDefinition(SynBinding binding, Ctx ctx, string name, bool isMember)
    {
        var head = (SynPat.LongIdent)binding.headPat;
        var parameters = new List<Var>();

        if (isMember && head.longDotId.LongIdent.Length > 1)
        {
            var self = head.longDotId.LongIdent.Head;
            if (self.idText != "_" && self.idText != "__")
                parameters.Add(NewVar(self, mutable: false, isStatic: false, isSelf: true, ctx));
        }

        if (head.argPats is SynArgPats.Pats pats)
        {
            foreach (var pat in pats.pats)
                parameters.AddRange(PatternNames(pat).Select(id => NewVar(id, false, false, false, ctx)));
        }

        var body = Unwrap(binding.expr);
        var equals = binding.trivia.EqualsRange;
        var keyword = binding.trivia.LeadingKeyword.Range;
        var splittable = equals is not null
            && StartsLine(keyword.StartLine, keyword.StartColumn)
            && FollowsDirectly(equals.Value, body.Range)
            && EndsLine(body.Range);

        VisitFunctionBody(name, keyword.StartLine, parameters, body, ctx, splittable, mutablesCapturable: true);
    }

    /// <summary>
    /// A body that runs as a call of its own: a function's, a lambda's, an arm of a
    /// <c>function</c>, or a computation expression's. Each call takes a new number on entry.
    /// </summary>
    private void VisitFunctionBody(
        string name, int startLine, List<Var> parameters, SynExpr body, Ctx outer,
        bool splittable, bool mutablesCapturable)
    {
        var scope = outer.Scope;
        foreach (var parameter in parameters)
            scope = parameter.WithNext(scope);

        var inner = outer with
        {
            Frame = null,
            Scope = scope,
            MutableScope = _nextMutableScope++,
            MutablesCapturable = mutablesCapturable,
            ModuleLevel = false,
        };

        var ownLine = StartsLine(body.Range.StartLine, body.Range.StartColumn);
        if (!ownLine && !splittable)
        {
            // Nothing in this body can be stopped at, but a lambda inside it can still be.
            VisitExpr(body, inner);
            return;
        }

        var function = _functions.Count;
        _functions.Add(new FSharpFunctionInfo(name, startLine, body.Range.EndLine));
        inner = inner with { Frame = FrameName, Function = function };

        if (!ownLine)
            _splits.Add((body.Range.StartLine, body.Range.StartColumn));

        AddInsert(body.Range.StartLine, body.Range.StartColumn, Insert.Enter);
        _enterCount++;
        VisitBlock(body, inner, forceFirst: true);
    }

    /// <summary>
    /// A sequence of statements, each of which gets a check when it starts a line of its own. The
    /// first gets one even part way along a line when it follows a split.
    /// </summary>
    private void VisitBlock(SynExpr e, Ctx ctx, bool forceFirst)
    {
        var first = true;
        while (true)
        {
            switch (e)
            {
                case SynExpr.Sequential sequential:
                    Statement(sequential.expr1, ctx, first && forceFirst);
                    first = false;
                    e = sequential.expr2;
                    continue;

                case SynExpr.LetOrUse { Item: var letOrUse }:
                {
                    var bindings = letOrUse.Bindings.ToList();
                    var start = letOrUse.Range;
                    var anyValue = letOrUse.IsBang || bindings.Any(b => !IsFunction(b));
                    if (anyValue && (StartsLine(start.StartLine, start.StartColumn) || (first && forceFirst)))
                    {
                        var end = bindings.Count > 0 ? bindings[^1].RangeOfBindingWithRhs.EndLine : start.EndLine;
                        AddProbe(start.StartLine, start.StartColumn, start.StartLine, end, ctx);
                    }
                    first = false;

                    var after = ctx;
                    foreach (var binding in bindings)
                        after = BindNames(after, binding, isStatic: false);

                    var bodies = letOrUse.IsRecursive ? after : ctx;
                    foreach (var binding in bindings)
                    {
                        if (letOrUse.IsBang)
                            VisitExpr(binding.expr, bodies);
                        else
                            VisitBinding(binding, bodies, NameOf(binding.headPat));
                    }

                    ctx = after;
                    e = letOrUse.Body;
                    continue;
                }

                default:
                    Statement(e, ctx, first && forceFirst);
                    return;
            }
        }
    }

    private void Statement(SynExpr e, Ctx ctx, bool force)
    {
        if (!IsStatement(e)) return;

        var range = e.Range;
        if (StartsLine(range.StartLine, range.StartColumn) || force)
            AddProbe(range.StartLine, range.StartColumn, range.StartLine, range.EndLine, ctx);

        VisitExpr(e, ctx);
    }

    private static bool IsStatement(SynExpr e) => e is not (
        SynExpr.ImplicitZero or SynExpr.ArbitraryAfterError or SynExpr.FromParseError
        or SynExpr.DiscardAfterMissingQualificationAfterDot);

    /// <summary>
    /// Looks through an expression for the blocks inside it. Only the constructs listed here are
    /// looked into; anything else is left exactly as written, with nothing inserted anywhere inside it.
    /// </summary>
    private void VisitExpr(SynExpr e, Ctx ctx, string? hint = null)
    {
        switch (e)
        {
            case SynExpr.Paren paren:
                VisitExpr(paren.expr, ctx, hint);
                return;

            case SynExpr.Typed typed:
                VisitExpr(typed.expr, ctx, hint);
                return;

            case SynExpr.App app:
                if (app.argExpr is SynExpr.ComputationExpr computation)
                {
                    VisitComputation(app, computation, ctx, hint);
                    return;
                }
                VisitExpr(app.funcExpr, ctx);
                VisitExpr(app.argExpr, ctx);
                return;

            case SynExpr.Lambda lambda:
                VisitLambda(lambda, ctx, hint);
                return;

            case SynExpr.MatchLambda matchLambda:
                // `function | A -> ...`: exactly one arm runs per call, so each arm enters the call.
                VisitClauses(matchLambda.matchClauses, ctx, armsAreFunctions: true, hint ?? "function");
                return;

            case SynExpr.Match match:
                VisitExpr(match.expr, ctx);
                VisitClauses(match.clauses, ctx, armsAreFunctions: false, null);
                return;

            case SynExpr.MatchBang matchBang:
                VisitExpr(matchBang.expr, ctx);
                VisitClauses(matchBang.clauses, ctx, armsAreFunctions: false, null);
                return;

            case SynExpr.IfThenElse ifThenElse:
                VisitIf(ifThenElse, ctx);
                return;

            case SynExpr.For loop:
                VisitExpr(loop.identBody, ctx);
                VisitExpr(loop.toBody, ctx);
                VisitLoopBody(loop.doBody, Bind(ctx, new[] { loop.ident }, mutable: false, isStatic: false));
                return;

            case SynExpr.ForEach loop:
            {
                VisitExpr(loop.enumExpr, ctx);
                var inner = Bind(ctx, PatternNames(loop.pat), mutable: false, isStatic: false);

                // `for x in xs -> body` yields its body; it is an expression, not a statement.
                if (loop.seqExprOnly.Item)
                    VisitExpr(loop.bodyExpr, inner);
                else
                    VisitLoopBody(loop.bodyExpr, inner);
                return;
            }

            case SynExpr.While loop:
                VisitExpr(loop.whileExpr, ctx);
                VisitLoopBody(loop.doExpr, ctx);
                return;

            case SynExpr.WhileBang loop:
                VisitExpr(loop.whileExpr, ctx);
                VisitLoopBody(loop.doExpr, ctx);
                return;

            case SynExpr.TryWith tryWith:
                VisitBranch(tryWith.tryExpr, ctx, splittable: false);
                VisitClauses(tryWith.withCases, ctx, armsAreFunctions: false, null);
                return;

            case SynExpr.TryFinally tryFinally:
                VisitBranch(tryFinally.tryExpr, ctx, splittable: false);
                VisitBranch(tryFinally.finallyExpr, ctx, splittable: false);
                return;

            case SynExpr.LetOrUse { Item: var letOrUse }:
            {
                // In the middle of an expression rather than at the head of a block: nothing here
                // is a statement, but the functions it defines are still functions.
                var after = ctx;
                foreach (var binding in letOrUse.Bindings)
                    after = BindNames(after, binding, isStatic: false);
                var bodies = letOrUse.IsRecursive ? after : ctx;
                foreach (var binding in letOrUse.Bindings)
                {
                    if (letOrUse.IsBang)
                        VisitExpr(binding.expr, bodies);
                    else
                        VisitBinding(binding, bodies with { Frame = null }, NameOf(binding.headPat));
                }
                VisitExpr(letOrUse.Body, after with { Frame = null });
                return;
            }

            case SynExpr.Sequential sequential:
                VisitExpr(sequential.expr1, ctx);
                VisitExpr(sequential.expr2, ctx);
                return;

            case SynExpr.ArrayOrListComputed computed:
                VisitComprehension(computed.expr, ctx);
                return;

            case SynExpr.Tuple tuple:
                foreach (var item in tuple.exprs) VisitExpr(item, ctx);
                return;

            case SynExpr.ArrayOrList list:
                foreach (var item in list.exprs) VisitExpr(item, ctx);
                return;

            case SynExpr.New created:
                VisitExpr(created.expr, ctx);
                return;

            case SynExpr.DotGet dotGet:
                VisitExpr(dotGet.expr, ctx);
                return;

            case SynExpr.TypeApp typeApp:
                VisitExpr(typeApp.expr, ctx);
                return;

            case SynExpr.Upcast upcast:
                VisitExpr(upcast.expr, ctx);
                return;

            case SynExpr.Downcast downcast:
                VisitExpr(downcast.expr, ctx);
                return;

            case SynExpr.Do doExpr:
                VisitExpr(doExpr.expr, ctx);
                return;

            case SynExpr.YieldOrReturn yieldOrReturn:
                VisitExpr(yieldOrReturn.expr, ctx);
                return;

            case SynExpr.YieldOrReturnFrom yieldOrReturnFrom:
                VisitExpr(yieldOrReturnFrom.expr, ctx);
                return;

            case SynExpr.DoBang doBang:
                VisitExpr(doBang.expr, ctx);
                return;

            case SynExpr.LongIdentSet set:
                VisitExpr(set.expr, ctx);
                return;

            case SynExpr.Set set:
                VisitExpr(set.rhsExpr, ctx);
                return;

            case SynExpr.DotSet set:
                VisitExpr(set.rhsExpr, ctx);
                return;

            // Quotations are data the program reads, object expressions and lazy values sit in
            // positions of their own, and everything else either holds no block or is not
            // something this rewriter knows. None of them is looked into.
            default:
                return;
        }
    }

    private void VisitLambda(SynExpr.Lambda lambda, Ctx ctx, string? hint)
    {
        SynExpr body;
        var parameters = new List<Var>();
        if (lambda.parsedData is { } parsed)
        {
            body = parsed.Value.Item2;
            foreach (var pat in parsed.Value.Item1)
                parameters.AddRange(PatternNames(pat).Select(id => NewVar(id, false, false, false, ctx)));
        }
        else
        {
            body = lambda.body;
            foreach (var pat in lambda.args.pats)
            {
                var simple = pat;
                while (simple is SynSimplePat.Typed typed) simple = typed.pat;
                while (simple is SynSimplePat.Attrib attrib) simple = attrib.pat;
                if (simple is SynSimplePat.Id { isCompilerGenerated: false } id)
                    parameters.Add(NewVar(id.ident, false, false, false, ctx));
            }
        }

        // A lambda written on one line gets nothing, as a C# expression lambda does.
        VisitFunctionBody(hint ?? "lambda", lambda.Range.StartLine, parameters, body, ctx,
            splittable: false, mutablesCapturable: true);
    }

    private void VisitComputation(SynExpr.App app, SynExpr.ComputationExpr computation, Ctx ctx, string? hint)
    {
        // Only the builders F# itself provides are known to accept a plain statement in their
        // body without giving it a meaning of their own. Anything else is left exactly as written.
        if (app.funcExpr is not SynExpr.Ident { ident: var builderIdent } || !CoreBuilders.Contains(builderIdent.idText))
            return;
        if (!IsCoreBuilder(builderIdent))
            return;

        var builder = builderIdent.idText;
        var owner = hint ?? (ctx.Function >= 0 ? _functions[ctx.Function].Name : null);
        var name = owner is null ? builder : owner + " (" + builder + ")";

        // A task body runs as one state machine, which may read a mutable it declares anywhere in
        // its body. The bodies of async and seq are built from closures, which may not.
        var mutablesCapturable = builder is "task" or "backgroundTask";

        VisitFunctionBody(name, app.Range.StartLine, new List<Var>(), computation.expr, ctx,
            splittable: false, mutablesCapturable);
    }

    private bool IsCoreBuilder(Ident builder)
    {
        // The name alone is not enough: a cell can define a `task` of its own.
        if (!_usesAt.TryGetValue((builder.idRange.StartLine, builder.idRange.StartColumn), out var uses))
            return false;

        foreach (var use in uses)
        {
            try
            {
                if (use.Symbol is FSharpMemberOrFunctionOrValue value
                    && value.LogicalName == builder.idText
                    && value.Assembly.SimpleName == "FSharp.Core")
                    return true;
            }
            catch
            {
                // Not a symbol FCS can place; not the builder.
            }
        }
        return false;
    }

    private void VisitComprehension(SynExpr body, Ctx ctx)
    {
        // `[ for ... ]` and `[| for ... |]` run where they stand, so their statements belong to the
        // call they are in. A literal list written over several lines is data, not code, and is
        // left as written.
        if (body is not (SynExpr.ForEach or SynExpr.For or SynExpr.While))
            return;

        var inner = ctx with { MutableScope = _nextMutableScope++, MutablesCapturable = false };
        VisitExpr(body, inner);
    }

    private void VisitIf(SynExpr.IfThenElse ifThenElse, Ctx ctx)
    {
        var trivia = ifThenElse.trivia;
        VisitExpr(ifThenElse.ifExpr, ctx);

        // `elif c then x` on a line of its own: the `elif` cannot hold a check, so the branch is
        // split after `then`. A plain `if c then x` already has its statement's check.
        var thenSplittable = trivia.IsElif
            && StartsLine(trivia.IfKeyword.StartLine, trivia.IfKeyword.StartColumn)
            && FollowsDirectly(trivia.ThenKeyword, ifThenElse.thenExpr.Range)
            && EndsLine(ifThenElse.thenExpr.Range);
        VisitBranch(ifThenElse.thenExpr, ctx, thenSplittable);

        if (ifThenElse.elseExpr is null) return;
        var elseExpr = ifThenElse.elseExpr.Value;

        // An `elif`, or an `if` written straight after `else`, continues this `if`. It is never a
        // place for a check: a check in front of `elif` would end the `if` before it.
        if (elseExpr is SynExpr.IfThenElse nested
            && (nested.trivia.IsElif || !StartsLine(nested.Range.StartLine, nested.Range.StartColumn)))
        {
            VisitIf(nested, ctx);
            return;
        }

        var elseSplittable = trivia.ElseKeyword is { } elseKeyword
            && StartsLine(elseKeyword.Value.StartLine, elseKeyword.Value.StartColumn)
            && FollowsDirectly(elseKeyword.Value, elseExpr.Range)
            && EndsLine(elseExpr.Range);
        VisitBranch(elseExpr, ctx, elseSplittable);
    }

    private void VisitClauses(FSharpList<SynMatchClause> clauses, Ctx ctx, bool armsAreFunctions, string? name)
    {
        foreach (var clause in clauses)
        {
            var names = PatternNames(clause.pat).ToList();
            var body = clause.resultExpr;

            var start = clause.trivia.BarRange is { } bar ? bar.Value : clause.pat.Range;
            var splittable = clause.trivia.ArrowRange is { } arrow
                && StartsLine(start.StartLine, start.StartColumn)
                && FollowsDirectly(arrow.Value, body.Range)
                && EndsLine(body.Range);

            if (armsAreFunctions)
            {
                var parameters = names.Select(id => NewVar(id, false, false, false, ctx)).ToList();
                VisitFunctionBody(name ?? "function", start.StartLine, parameters, body, ctx, splittable,
                    mutablesCapturable: true);
            }
            else
            {
                VisitBranch(body, Bind(ctx, names, mutable: false, isStatic: false), splittable);
            }
        }
    }

    private void VisitLoopBody(SynExpr body, Ctx ctx)
    {
        if (StartsLine(body.Range.StartLine, body.Range.StartColumn))
            VisitBlock(body, ctx, forceFirst: false);
        else
            VisitExpr(body, ctx);
    }

    private void VisitBranch(SynExpr body, Ctx ctx, bool splittable)
    {
        var range = body.Range;
        if (StartsLine(range.StartLine, range.StartColumn))
        {
            VisitBlock(body, ctx, forceFirst: false);
        }
        else if (splittable && ctx.Frame is not null)
        {
            _splits.Add((range.StartLine, range.StartColumn));
            VisitBlock(body, ctx, forceFirst: true);
        }
        else
        {
            VisitExpr(body, ctx);
        }
    }

    // ------------------------------------------------------------------ names in scope

    private Ctx BindNames(Ctx ctx, SynBinding binding, bool isStatic)
    {
        if (IsFunction(binding))
        {
            // A function's name hides an outer value of the same name, but is not itself shown.
            var head = (SynPat.LongIdent)binding.headPat;
            var id = head.longDotId.LongIdent[^1];
            var hidden = NewVar(id, false, isStatic, false, ctx) with { Capturable = false };
            return ctx with { Scope = hidden.WithNext(ctx.Scope) };
        }

        return Bind(ctx, PatternNames(binding.headPat), binding.isMutable, isStatic);
    }

    private Ctx Bind(Ctx ctx, IEnumerable<Ident> names, bool mutable, bool isStatic)
    {
        var scope = ctx.Scope;
        foreach (var id in names)
            scope = NewVar(id, mutable, isStatic, false, ctx).WithNext(scope);
        return ctx with { Scope = scope };
    }

    private static Var NewVar(Ident id, bool mutable, bool isStatic, bool isSelf, Ctx ctx)
        => new(id.idText, id.idRange.StartLine, id.idRange.StartColumn, mutable, isStatic || ctx.ModuleLevel,
            isSelf, ctx.MutableScope, ctx.Function, Capturable: true, Next: null);

    /// <summary>
    /// The names a pattern binds. A pattern of a shape not listed here binds nothing as far as the
    /// debugger is concerned, which leaves its names out of the variables rather than guessing.
    /// </summary>
    private static IEnumerable<Ident> PatternNames(SynPat pat)
    {
        var found = new List<Ident>();
        Collect(pat, found);
        return found;

        static void Collect(SynPat pat, List<Ident> found)
        {
            switch (pat)
            {
                case SynPat.Named named:
                    found.Add(named.ident.ident);
                    return;
                case SynPat.Typed typed:
                    Collect(typed.pat, found);
                    return;
                case SynPat.Paren paren:
                    Collect(paren.pat, found);
                    return;
                case SynPat.Attrib attrib:
                    Collect(attrib.pat, found);
                    return;
                case SynPat.Tuple tuple:
                    foreach (var item in tuple.elementPats) Collect(item, found);
                    return;
                case SynPat.ArrayOrList list:
                    foreach (var item in list.elementPats) Collect(item, found);
                    return;
                case SynPat.ListCons cons:
                    Collect(cons.lhsPat, found);
                    Collect(cons.rhsPat, found);
                    return;
                case SynPat.Ands ands:
                    foreach (var item in ands.pats) Collect(item, found);
                    return;
                case SynPat.As asPat:
                    Collect(asPat.lhsPat, found);
                    Collect(asPat.rhsPat, found);
                    return;
                case SynPat.Or or:
                    // Both sides bind the same names.
                    Collect(or.lhsPat, found);
                    return;
                case SynPat.LongIdent { argPats: SynArgPats.Pats args }:
                    foreach (var item in args.pats) Collect(item, found);
                    return;
                case SynPat.OptionalVal optional:
                    found.Add(optional.ident);
                    return;
            }
        }
    }

    // ------------------------------------------------------------------ probes

    private void AddProbe(int line, int col, int reportedLine, int endLine, Ctx ctx)
    {
        if (ctx.Frame is null) return;

        // Only where a statement starts its own line, or right after a split this class made.
        if (!StartsLine(line, col) && !_splits.Contains((line, col))) return;
        if (_inserts.TryGetValue((line, col), out var existing) && existing.Any(i => i.Site >= 0)) return;

        var site = new Site(
            Line: reportedLine,
            StatementEndLine: Math.Max(endLine, reportedLine),
            CompiledLine: line,
            Function: ctx.Function,
            Frame: ctx.Frame,
            Captured: _captureVariables ? Capture(line, col, ctx) : new List<Captured>());

        var index = _sites.Count;
        _sites.Add(site);
        AddInsert(line, col, new Insert(index));
    }

    private void AddInsert(int line, int col, Insert insert)
    {
        if (!_inserts.TryGetValue((line, col), out var list))
            _inserts[(line, col)] = list = new List<Insert>();
        list.Add(insert);
    }

    private List<Captured> Capture(int line, int col, Ctx ctx)
    {
        var captured = new List<Captured>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Innermost first, so a shadowed name shows the value the code would read.
        for (var v = ctx.Scope; v is not null; v = v.Next)
        {
            if (captured.Count == MaxCapturedPerStatement) return captured;
            if (!seen.Add(v.Name) || !v.Capturable) continue;
            if (v.Line > line || (v.Line == line && v.Col >= col)) continue;

            // A mutable local can only be read by the code it belongs to. A closure, or the body of
            // an async or a sequence, cannot capture it.
            if (v.Mutable && !v.Static && (v.MutableScope != ctx.MutableScope || !ctx.MutablesCapturable)) continue;

            // Inside a function, the cell's own values are shown only when the declaration around
            // the stop mentions them, as for values from earlier cells.
            if (v.Static && ctx.Function >= 0 && v.Function < 0
                && (ctx.Top is null || !ctx.Top.Mentioned.Contains((v.Line, v.Col))))
                continue;

            if (!_definitions.TryGetValue((v.Line, v.Col), out var use)
                || use.Symbol is not FSharpMemberOrFunctionOrValue symbol
                || !IsShowable(symbol, v.IsSelf))
                continue;

            var expression = EmitName(v.Name);
            if (expression is null) continue;
            captured.Add(new Captured(v.Name, expression, TypeText(symbol, use), NullText(symbol)));
        }

        var earlier = ctx.Function < 0 ? _earlierInCell : ctx.Top?.Earlier ?? _earlierInCell;
        foreach (var value in earlier)
        {
            if (captured.Count == MaxCapturedPerStatement) break;
            if (seen.Add(value.Name)) captured.Add(value);
        }

        return captured;
    }

    private static string? EmitName(string name)
    {
        if (PlainName.IsMatch(name) && !Keywords.Contains(name)) return name;
        if (name.Contains("``", StringComparison.Ordinal) || name.Contains('\n')) return null;
        return "``" + name + "``";
    }

    // ------------------------------------------------------------------ layout

    private bool StartsLine(int line, int col)
    {
        if (line < 1 || line > _lines.Length) return false;
        var text = _lines[line - 1];
        if (col > text.Length) return false;
        for (var i = 0; i < col; i++)
        {
            if (text[i] != ' ') return false;
        }
        return true;
    }

    private bool EndsLine(Range range)
    {
        if (range.EndLine < 1 || range.EndLine > _lines.Length) return false;
        var text = _lines[range.EndLine - 1];
        if (range.EndColumn > text.Length) return false;
        var rest = text[range.EndColumn..].Trim();
        return rest.Length == 0 || rest.StartsWith("//", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether a body starts on the same line as the keyword before it, with only spaces between.
    /// </summary>
    private bool FollowsDirectly(Range keyword, Range body)
    {
        if (keyword.EndLine != body.StartLine || body.StartColumn < keyword.EndColumn) return false;
        var text = _lines[body.StartLine - 1];
        for (var i = keyword.EndColumn; i < body.StartColumn; i++)
        {
            if (text[i] != ' ') return false;
        }
        return true;
    }

    // ------------------------------------------------------------------ syntax helpers

    private static SynExpr Unwrap(SynExpr e) => e is SynExpr.Typed typed ? typed.expr : e;

    private static bool IsFunction(SynBinding binding)
        => binding.headPat is SynPat.LongIdent { argPats: SynArgPats.Pats pats } && !pats.pats.IsEmpty;

    private static bool IsLiteral(SynBinding binding) => HasAttribute(binding.attributes, "Literal");

    private static bool IsReflected(SynBinding binding) => HasAttribute(binding.attributes, "ReflectedDefinition");

    private static bool HasAttribute(FSharpList<SynAttributeList> lists, string name)
    {
        foreach (var list in lists)
        {
            foreach (var attribute in list.Attributes)
            {
                var last = attribute.TypeName.LongIdent[^1].idText;
                if (last == name || last == name + "Attribute") return true;
            }
        }
        return false;
    }

    private static string NameOf(SynPat pat) => pat switch
    {
        SynPat.LongIdent longIdent => DisplayName(longIdent.longDotId.LongIdent[^1].idText),
        SynPat.Named named => named.ident.ident.idText,
        SynPat.Paren paren => NameOf(paren.pat),
        SynPat.Typed typed => NameOf(typed.pat),
        _ => "",
    };

    private static string DisplayName(string name)
        => name.StartsWith("|", StringComparison.Ordinal) ? "(" + name + ")" : name;

    // ------------------------------------------------------------------ the plan

    private Plan ToPlan()
    {
        var probes = new FSharpProbeInfo[_sites.Count];
        for (var i = 0; i < _sites.Count; i++)
        {
            var site = _sites[i];

            // A statement holding others answers to its own first line only, so a breakpoint on a
            // later line reaches the statement written there.
            var holdsOthers = _sites.Any(other => other.Line > site.Line && other.Line <= site.StatementEndLine);
            probes[i] = new FSharpProbeInfo(
                site.Line,
                holdsOthers ? site.Line : site.StatementEndLine,
                site.CompiledLine,
                site.Function,
                site.Captured.Select(c => c.Name).ToArray(),
                site.Captured.Select(c => c.Type).ToArray(),
                site.Captured.Select(c => c.NullText).ToArray());
        }

        return new Plan(this, probes, _functions.ToArray(), _enterCount, Refusal: null);
    }

    /// <summary>
    /// Writes the cell out with its checks, for the unit whose handle is given.
    /// </summary>
    private string Emit(int handle)
    {
        // Each physical line of the output, with the cell line F# Interactive should take it for.
        var physical = new List<(int Tag, string Text)>();
        for (var i = 0; i < _lines.Length; i++)
        {
            var line = i + 1;
            var text = _lines[i];
            foreach (var pair in _inserts.Where(kv => kv.Key.Line == line))
            {
                var col = pair.Key.Col;
                if (text.Length < col) text = text.PadRight(col);

                if (!IsBlank(text, col))
                {
                    // A split: the code before the body stays where it is, and the body moves down
                    // to a line of its own at the column it had.
                    physical.Add((line, text[..col].TrimEnd()));
                    text = new string(' ', col) + text[col..];
                }

                var indent = new string(' ', col);
                foreach (var insert in pair.Value)
                    physical.Add((line, indent + InsertText(insert, handle)));
            }
            physical.Add((line, text));
        }

        var output = new StringBuilder();
        var lineMap = new List<int> { 0 };
        var expected = 1;
        for (var i = 0; i < physical.Count; i++)
        {
            var (tag, text) = physical[i];
            if (tag != expected)
            {
                output.Append("# ").Append(tag).Append('\n');
                lineMap.Add(0);
            }
            output.Append(text);
            if (i < physical.Count - 1) output.Append('\n');
            lineMap.Add(tag);
            expected = tag + 1;
        }

        LineMap = lineMap.ToArray();
        return output.ToString();
    }

    /// <summary>
    /// For each line of the text <see cref="Emit"/> wrote last, counting from 1, the cell line F#
    /// Interactive takes it for; 0 for a directive line. The compiler applies the directives to
    /// what it reports (errors, warnings, debug information), but the syntax tree it hands back
    /// keeps the lines as written, so <see cref="Verify"/> reads the tree through this map.
    /// </summary>
    private int[] LineMap { get; set; } = Array.Empty<int>();

    private static bool IsBlank(string text, int col)
    {
        for (var i = 0; i < col; i++)
        {
            if (text[i] != ' ') return false;
        }
        return true;
    }

    private string InsertText(Insert insert, int handle)
    {
        if (insert.Site < 0)
            return "let " + FrameName + " = if " + Probes + ".Armed then " + Probes + ".Enter() else 0L";

        var site = _sites[insert.Site];
        var values = site.Captured.Count == 0
            ? "[||]"
            : "[| " + string.Join("; ", site.Captured.Select(c => Box + " " + c.Expression)) + " |]";
        var arguments = handle + ", " + insert.Site + ", " + site.Frame;
        return "if " + Probes + ".Armed && " + Probes + ".Hit(" + arguments + ") then "
            + Probes + ".Pause(" + arguments + ", " + values + ")";
    }

    // ------------------------------------------------------------------ verification

    /// <summary>
    /// Checks the rewritten text against the cell before it runs. It must compile with exactly the
    /// cell's warnings, and its syntax tree, with the inserted checks taken out, must be the cell's
    /// own node for node, at the same lines and columns. Anything else means an insertion changed
    /// how F# reads the code around it.
    /// </summary>
    /// <returns><c>null</c> when the text can run in place of the cell, otherwise why it cannot.</returns>
    public static string? Verify(
        Plan plan,
        FSharpParseFileResults originalParse, FSharpCheckFileResults originalCheck,
        FSharpParseFileResults rewrittenParse, FSharpCheckFileResults rewrittenCheck)
    {
        var lineMap = plan.Rewriter?.LineMap ?? Array.Empty<int>();
        int Map(int line) => line > 0 && line < lineMap.Length ? lineMap[line] : line;

        // Diagnostics come back with the line directives applied; the syntax tree does not.
        var rewrittenDiagnostics = Diagnostics(rewrittenParse, rewrittenCheck);
        if (rewrittenDiagnostics.Any(d => d.StartsWith("Error", StringComparison.Ordinal)))
            return "the prepared text does not compile: " + rewrittenDiagnostics.First(d => d.StartsWith("Error", StringComparison.Ordinal));

        if (!Diagnostics(originalParse, originalCheck).SequenceEqual(rewrittenDiagnostics))
            return "the prepared text draws different warnings";

        var original = SyntaxShape.Of(originalParse.ParseTree, skipInserted: false, line => line, out _, out _);
        var rewritten = SyntaxShape.Of(rewrittenParse.ParseTree, skipInserted: true, Map, out var probes, out var enters);
        if (probes != plan.Probes.Length || enters != plan.EnterCount)
            return "an inserted check did not land as a statement of its own";

        for (var i = 0; i < Math.Max(original.Count, rewritten.Count); i++)
        {
            var a = i < original.Count ? original[i] : "(end)";
            var b = i < rewritten.Count ? rewritten[i] : "(end)";
            if (a != b)
                return "the prepared text reads differently: expected " + a + ", found " + b;
        }

        return null;
    }

    private static List<string> Diagnostics(FSharpParseFileResults parse, FSharpCheckFileResults check)
        => parse.Diagnostics.Concat(check.Diagnostics)
            .Select(d => (d.Severity.IsError ? "Error" : "Warning") + " FS" + d.ErrorNumber + " ("
                + d.StartLine + "," + d.StartColumn + "-" + d.EndLine + "," + d.EndColumn + ") " + d.Message)
            .Distinct()
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

    // ------------------------------------------------------------------ types

    /// <summary>
    /// Where a cell can stop, ready to be written out once the handle its code will use is known.
    /// </summary>
    internal sealed record Plan(
        FSharpCellRewriter? Rewriter, FSharpProbeInfo[] Probes, FSharpFunctionInfo[] Functions,
        int EnterCount, string? Refusal)
    {
        public static Plan Refused(string reason)
            => new(null, Array.Empty<FSharpProbeInfo>(), Array.Empty<FSharpFunctionInfo>(), 0, reason);

        public string Emit(int handle)
            => Rewriter?.Emit(handle) ?? throw new InvalidOperationException("A refused cell has nothing to write.");
    }

    private sealed record Ctx(
        string? Frame, int Function, Var? Scope, int MutableScope, bool MutablesCapturable,
        bool ModuleLevel, string Path, TopDeclaration? Top);

    private sealed record Var(
        string Name, int Line, int Col, bool Mutable, bool Static, bool IsSelf, int MutableScope,
        int Function, bool Capturable, Var? Next)
    {
        public Var WithNext(Var? next) => this with { Next = next };
    }

    private sealed record Captured(string Name, string? Expression, string Type, string NullText);

    private sealed record Site(
        int Line, int StatementEndLine, int CompiledLine, int Function, string Frame, List<Captured> Captured);

    /// <summary>An insertion: a statement's check when <paramref name="Site"/> is set, a call's entry when it is -1.</summary>
    private readonly record struct Insert(int Site)
    {
        public static readonly Insert Enter = new(-1);
    }

    private sealed class TopDeclaration
    {
        public TopDeclaration(Range range) => Range = range;

        public Range Range { get; }

        /// <summary>Where the values of this cell that the declaration mentions are declared.</summary>
        public HashSet<(int Line, int Col)> Mentioned { get; } = new();

        /// <summary>Values from earlier cells that the declaration reads.</summary>
        public List<Captured> Earlier { get; } = new();
    }
}
