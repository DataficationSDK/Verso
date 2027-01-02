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

    // A loop F# refuses inside a quotation; see InsertText. It is passed to `ignore` so that in a
    // computation expression it stays an ordinary expression, never one of the builder's loops.
    private const string Ignore = "global.Microsoft.FSharp.Core.Operators.ignore";
    private const string Unquotable = "for _ = 0 downto 0 do";

    // A cell that touches a great many values would otherwise repeat every one of them at every
    // statement.
    private const int MaxCapturedPerStatement = 96;

    // Across the whole cell, for the same reason: a cell of many statements and many values would
    // otherwise be written out at a size that grows with the square of its length.
    internal const int MaxCapturedPerCell = 1000;

    private static readonly Regex InteractionModule = new(@"^FSI_\d+$");

    private static readonly Regex LineDirective = new(@"^[ \t]*#[ \t]*(line[ \t]+)?\d", RegexOptions.Multiline);
    private static readonly Regex PlainName = new(@"^[A-Za-z_][A-Za-z0-9_']*$");
    private static readonly Regex Int32Abbreviation = new(@"\bint32\b");
    // F# Interactive runs the declarations either side of a directive as separate groups, each
    // compiled and run before the next is compiled. A prepared cell that is one group stays one, and
    // only then does a compile error in it mean that nothing of it has run. #nowarn is the one
    // directive known not to split a cell.
    private static readonly HashSet<string> AllowedHashDirectives = new(StringComparer.Ordinal) { "nowarn" };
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

    // Where the cell uses a member that could turn a lambda it is given into a quotation or an
    // expression tree, and a property that could be given one by being set.
    private readonly List<Range> _quotingCalls = new();
    private readonly List<Range> _quotingProperties = new();
    private readonly List<TopDeclaration> _topDeclarations = new();
    private readonly List<Captured> _earlierInCell = new();
    private readonly HashSet<string> _sessionValueNames;

    private readonly SortedDictionary<(int Line, int Col), List<Insert>> _inserts = new();
    private readonly HashSet<(int Line, int Col)> _splits = new();
    private readonly List<Site> _sites = new();
    private readonly List<FSharpFunctionInfo> _functions = new();
    private int _enterCount;
    private int _nextMutableScope = 1;

    private readonly RewriteRules _rules;

    private FSharpCellRewriter(
        string code, IReadOnlyCollection<string> sessionValueNames, bool captureVariables, RewriteRules rules)
    {
        _rules = rules;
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
    /// <param name="rules">Which of the rules that keep checks out of quoted code apply; all by default.</param>
    /// <returns>
    /// The plan, which has no probes when the cell only declares things, and a
    /// <see cref="Plan.Refusal"/> when the cell holds something this rewriter does not handle.
    /// </returns>
    public static Plan Analyze(
        string code, FSharpParseFileResults parse, FSharpCheckFileResults check,
        IReadOnlyCollection<string> sessionValueNames, bool captureVariables, RewriteRules? rules = null)
    {
        if (parse.ParseTree is not ParsedInput.ImplFile { Item: var file })
            return Plan.Refused("the cell is not an implementation file");

        var refusal = CheckSupported(code, file, check);
        if (refusal is not null)
            return Plan.Refused(refusal);

        var rewriter = new FSharpCellRewriter(code, sessionValueNames, captureVariables, rules ?? RewriteRules.All);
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

        return null;
    }

    /// <summary>
    /// Whether a parameter or property of this type could be handed a lambda as a quotation or a
    /// LINQ expression tree rather than as code: an F# quotation, any LINQ expression, or a type
    /// variable, which a call can fill in with either. Options, arrays and byrefs are looked through.
    /// </summary>
    private static bool MightQuote(FSharpType type)
    {
        try
        {
            type = Strip(type);
            while (true)
            {
                if (type.IsGenericParameter) return true;
                if (!type.HasTypeDefinition) return false;

                var wrapper = type.TypeDefinition;
                var wrapperName = wrapper.TryFullName?.Value ?? "";
                if ((wrapper.IsArrayType || wrapper.IsByRef
                        || wrapperName is "Microsoft.FSharp.Core.FSharpOption`1" or "Microsoft.FSharp.Core.FSharpValueOption`1")
                    && type.GenericArguments.Count == 1)
                {
                    type = Strip(type.GenericArguments[0]);
                    continue;
                }
                break;
            }

            var entity = type.TypeDefinition;
            var name = entity.TryFullName?.Value ?? "";
            if (name.StartsWith("Microsoft.FSharp.Quotations.FSharpExpr", StringComparison.Ordinal)) return true;

            for (var current = entity; current is not null;)
            {
                if (current.TryFullName?.Value == "System.Linq.Expressions.Expression") return true;
                var baseType = current.BaseType;
                current = baseType is not null && baseType.Value.HasTypeDefinition ? baseType.Value.TypeDefinition : null;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Whether applying this member could turn a lambda among its arguments into data. F# does that
    /// only for a member (a method, a constructor, an indexer), never for a function a cell binds
    /// with <c>let</c>, and only where a parameter's type allows it. A member FCS cannot describe
    /// counts as one that could.
    /// </summary>
    private static bool CallMightQuote(FSharpMemberOrFunctionOrValue value)
    {
        try
        {
            if (!value.IsMember && !value.IsConstructor) return false;
            foreach (var group in value.CurriedParameterGroups)
            {
                foreach (var parameter in group)
                {
                    if (MightQuote(parameter.Type)) return true;
                }
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool FieldMightQuote(FSharpField field)
    {
        try
        {
            return MightQuote(field.FieldType);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Whether setting this property could turn a lambda into data: its own type is one that could.
    /// </summary>
    private static bool PropertyMightQuote(FSharpMemberOrFunctionOrValue value)
    {
        try
        {
            if (!value.IsProperty && !value.IsPropertySetterMethod && !value.IsPropertyGetterMethod) return false;
            return MightQuote(value.ReturnParameter.Type)
                || value.CurriedParameterGroups.SelectMany(g => g).Any(p => MightQuote(p.Type));
        }
        catch
        {
            return true;
        }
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

            if (!use.IsFromDefinition && use.Symbol is FSharpMemberOrFunctionOrValue member)
            {
                if (CallMightQuote(member)) _quotingCalls.Add(use.Range);
                if (PropertyMightQuote(member)) _quotingProperties.Add(use.Range);
            }

            // A field can be set by a named argument or by `<-` as a property can.
            if (!use.IsFromDefinition && use.Symbol is FSharpField field && FieldMightQuote(field))
                _quotingProperties.Add(use.Range);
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
                value.LogicalName, EmitName(value.LogicalName), TypeText(value, use), NullText(value), DeclaredAt: null);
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

            // A value with type parameters is instantiated where it is read, and one declared with
            // them is a function in disguise: reading it runs its body again.
            if (value.GenericParameters.Count > 0) return false;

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
                    if (nested.isRecursive || (_rules.QuotedDefinitions && HasAttribute(nested.moduleInfo.attributes, ReflectedDefinition)))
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

        var bodies = let.isRecursive ? inner with { Scope = BindRecursive(ctx, bindings, isStatic: true).Scope } : inner;
        foreach (var binding in bindings)
            VisitBinding(binding, bodies with { ModuleLevel = false }, ctx.Path + NameOf(binding.headPat));

        return after;
    }

    private void VisitTypes(SynModuleDecl.Types types, Ctx ctx)
    {
        foreach (var definition in types.typeDefns)
        {
            var info = definition.typeInfo;
            if (_rules.QuotedDefinitions && HasAttribute(info.attributes, ReflectedDefinition)) continue;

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

        // F# makes a value generic only when its right-hand side is a plain expression, such as
        // `[]` or `None`. A check written into it would leave the value fixed at the type its first
        // use gives it. The check ahead of the `let` stays; the right-hand side gets none, though
        // a lambda inside it still has its own.
        if (IsGenericValue(binding))
        {
            VisitExpr(rhs, ctx with { Frame = null }, hint: name);
            return;
        }

        if (StartsLine(rhs.Range.StartLine, rhs.Range.StartColumn))
            VisitBlock(rhs, ctx, forceFirst: false);
        else
            VisitExpr(rhs, ctx, hint: name);
    }

    private bool IsGenericValue(SynBinding binding)
    {
        foreach (var id in BoundNames(binding))
        {
            if (!_definitions.TryGetValue((id.idRange.StartLine, id.idRange.StartColumn), out var use)) continue;
            try
            {
                if (use.Symbol is FSharpMemberOrFunctionOrValue value && value.GenericParameters.Count > 0)
                    return true;
            }
            catch
            {
                // A symbol FCS cannot describe is treated as generic: the right-hand side is left alone.
                return true;
            }
        }
        return false;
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

        VisitFunctionBody(name, keyword, parameters, body, ctx, splittable, mutablesCapturable: true);
    }

    /// <summary>
    /// A body that runs as a call of its own: a function's, a lambda's, an arm of a
    /// <c>function</c>, or a computation expression's. Each call takes a new number on entry.
    /// </summary>
    /// <remarks>
    /// Its own code starts where <paramref name="start"/> does. What stands before that on the
    /// same line belongs to whatever the function is written in.
    /// </remarks>
    private void VisitFunctionBody(
        string name, Range start, List<Var> parameters, SynExpr body, Ctx outer,
        bool splittable, bool mutablesCapturable, string? builder = null)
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
        _functions.Add(new FSharpFunctionInfo(
            name, start.StartLine, start.StartColumn, body.Range.EndLine, body.Range.EndColumn, builder));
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

                    var bodies = letOrUse.IsRecursive ? BindRecursive(ctx, bindings, isStatic: false) : ctx;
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

            case SynExpr.App app when app.argExpr is not SynExpr.ComputationExpr && AppliesQuotingMember(app):
            case SynExpr.New created when AppliesQuotingMember(created):
            case SynExpr.LongIdentSet when SetsQuotingProperty(e):
            case SynExpr.Set when SetsQuotingProperty(e):
            case SynExpr.DotSet when SetsQuotingProperty(e):
                // F# may hand this member its lambda as a quotation or an expression tree: data
                // the member reads, which a check written into it would change. Nothing is written
                // anywhere inside; the statement holding it keeps the check ahead of it.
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
                var bodies = letOrUse.IsRecursive ? BindRecursive(ctx, letOrUse.Bindings, isStatic: false) : ctx;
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

    /// <summary>
    /// Whether an application applies a member that could quote what it is given: the member is
    /// the thing applied, or one of the named arguments sets a property that could be given a
    /// lambda as data.
    /// </summary>
    private bool AppliesQuotingMember(SynExpr application)
    {
        Range? member;
        SynExpr arguments;
        switch (application)
        {
            case SynExpr.App app:
                member = NameApplied(app.funcExpr);
                arguments = app.argExpr;
                break;
            case SynExpr.New created:
                member = created.targetType.Range;
                arguments = created.expr;
                break;
            default:
                return true;
        }

        if (_rules.QuotingCalls && member is not null && _quotingCalls.Any(use => Names(use, member.Value))) return true;
        if (!_rules.QuotingSetters) return false;

        // A named argument, `Name = value`, can set a property of what the call makes.
        foreach (var name in NamedArguments(arguments))
        {
            if (_quotingProperties.Any(use => use.StartLine == name.StartLine && use.StartColumn == name.StartColumn))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Where the name of the thing an application applies is written, or <c>null</c> when it is a
    /// lambda, which has none.
    /// </summary>
    /// <remarks>
    /// Only the name counts. The expression applied can hold calls of its own: in
    /// <c>xs |&gt; List.map (fun x -&gt; ...) |&gt; List.sum</c> the lambda is part of what the last
    /// pipe applies. A member used in there quotes nothing but its own arguments, and is asked
    /// about when the visit reaches it. Where the applied expression is of a shape not listed here,
    /// the whole of it stands for its name, which leaves a lambda alone rather than guessing.
    /// </remarks>
    private static Range? NameApplied(SynExpr applied)
    {
        while (true)
        {
            switch (applied)
            {
                case SynExpr.Paren paren:
                    applied = paren.expr;
                    continue;
                case SynExpr.Typed typed:
                    applied = typed.expr;
                    continue;
                case SynExpr.TypeApp typeApp:
                    applied = typeApp.expr;
                    continue;
                case SynExpr.App app:
                    // `M a b` applies what `M a` gives back, and M is still the member called.
                    applied = app.funcExpr;
                    continue;
                case SynExpr.DotGet dotGet:
                    return dotGet.longDotId.Range;
                case SynExpr.Lambda or SynExpr.MatchLambda:
                    return null;
                default:
                    return applied.Range;
            }
        }
    }

    /// <summary>
    /// Whether the use of a symbol is the one written at <paramref name="name"/>. A use is reported
    /// either at the name alone or, for some members called on the result of an expression, from
    /// the start of that expression to the end of the name.
    /// </summary>
    private static bool Names(Range use, Range name)
        => Within(use, name)
            || (Within(name, use) && use.EndLine == name.EndLine && use.EndColumn == name.EndColumn);

    private bool SetsQuotingProperty(SynExpr set)
    {
        if (!_rules.QuotingSetters) return false;

        // The object whose property is set, and the value it is given, can use members of their own.
        if (set is SynExpr.DotSet { longDotId: var property })
            return _quotingProperties.Concat(_quotingCalls).Any(use => Names(use, property.Range));

        var target = set switch
        {
            SynExpr.LongIdentSet longIdentSet => longIdentSet.longDotId.Range,
            SynExpr.Set plainSet => plainSet.targetExpr.Range,
            _ => set.Range,
        };
        return _quotingProperties.Any(use => Within(use, target)) || _quotingCalls.Any(use => Within(use, target));
    }

    /// <summary>The names on the left of <c>Name = value</c> among a call's arguments.</summary>
    private static IEnumerable<Range> NamedArguments(SynExpr arguments)
    {
        var items = arguments switch
        {
            SynExpr.Paren { expr: SynExpr.Tuple tuple } => tuple.exprs.ToList(),
            SynExpr.Paren paren => new List<SynExpr> { paren.expr },
            SynExpr.Tuple tuple => tuple.exprs.ToList(),
            _ => new List<SynExpr> { arguments },
        };
        foreach (var item in items)
        {
            if (item is SynExpr.App { funcExpr: SynExpr.App { isInfix: true, funcExpr: SynExpr.LongIdent op, argExpr: SynExpr.Ident name } }
                && op.longDotId.LongIdent[^1].idText == "op_Equality")
                yield return name.ident.idRange;
        }
    }

    private static bool Within(Range inner, Range outer)
        => (inner.StartLine > outer.StartLine || (inner.StartLine == outer.StartLine && inner.StartColumn >= outer.StartColumn))
            && (inner.EndLine < outer.EndLine || (inner.EndLine == outer.EndLine && inner.EndColumn <= outer.EndColumn));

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
        VisitFunctionBody(hint ?? "lambda", lambda.Range, parameters, body, ctx,
            splittable: false, mutablesCapturable: true);
    }

    private void VisitComputation(SynExpr.App app, SynExpr.ComputationExpr computation, Ctx ctx, string? hint)
    {
        // Only the builders F# itself provides are known to accept a plain statement in their
        // body without giving it a meaning of their own. Anything else is left exactly as written.
        if (app.funcExpr is not SynExpr.Ident { ident: var builderIdent })
            return;
        if (_rules.CoreBuildersOnly && (!CoreBuilders.Contains(builderIdent.idText) || !IsCoreBuilder(builderIdent)))
            return;

        var builder = builderIdent.idText;
        var owner = hint ?? (ctx.Function >= 0 ? _functions[ctx.Function].Name : null);
        var name = owner is null ? builder : owner + " (" + builder + ")";

        // A task body runs as one state machine, which may read a mutable it declares anywhere in
        // its body. The bodies of async and seq are built from closures, which may not.
        var mutablesCapturable = builder is "task" or "backgroundTask";

        // The builder before the braces is code of the function around it, which is what makes the
        // call the body then runs in.
        VisitFunctionBody(name, computation.expr.Range, new List<Var>(), computation.expr, ctx,
            splittable: false, mutablesCapturable, builder);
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
                VisitFunctionBody(name ?? "function", start, parameters, body, ctx, splittable,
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

        return Bind(ctx, BoundNames(binding), binding.isMutable, isStatic);
    }

    /// <summary>
    /// The names a binding declares. A value whose name starts with a capital, such as
    /// <c>let Tick = 0</c>, parses as a long identifier with no arguments, as a union case in a
    /// pattern would; it is a name here when the check found a definition at that place.
    /// </summary>
    private IEnumerable<Ident> BoundNames(SynBinding binding)
    {
        var head = binding.headPat;
        while (head is SynPat.Typed typed) head = typed.pat;
        while (head is SynPat.Paren paren) head = paren.pat;
        if (head is SynPat.LongIdent { argPats: SynArgPats.Pats { pats.IsEmpty: true } } longIdent
            && longIdent.longDotId.LongIdent.Length == 1)
        {
            var id = longIdent.longDotId.LongIdent.Head;
            return _definitions.ContainsKey((id.idRange.StartLine, id.idRange.StartColumn))
                ? new[] { id }
                : Array.Empty<Ident>();
        }

        return PatternNames(binding.headPat);
    }

    /// <summary>
    /// The scope inside the bodies of a <c>let rec</c> group: every name the group binds is in
    /// scope there, and none is shown. A value the group declares is still being made while those
    /// bodies run, and reading it to show it would fail where the cell itself does not read it.
    /// </summary>
    private Ctx BindRecursive(Ctx ctx, IEnumerable<SynBinding> bindings, bool isStatic)
    {
        var scope = ctx.Scope;
        foreach (var binding in bindings)
        {
            for (var v = BindNames(ctx with { Scope = null }, binding, isStatic).Scope; v is not null; v = v.Next)
                scope = v with { Capturable = false, Next = scope };
        }
        return ctx with { Scope = scope };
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
                || !Showable(v, symbol))
                continue;

            var expression = EmitName(v.Name);
            if (expression is null) continue;
            captured.Add(new Captured(v.Name, expression, TypeText(symbol, use), NullText(symbol), (v.Line, v.Col)));
        }

        var earlier = ctx.Function < 0 ? _earlierInCell : ctx.Top?.Earlier ?? _earlierInCell;
        foreach (var value in earlier)
        {
            if (captured.Count == MaxCapturedPerStatement) break;
            if (seen.Add(value.Name)) captured.Add(value);
        }

        return captured;
    }

    // Asked once per name rather than once per statement: a cell with many values asks about the
    // same ones at every statement.
    private bool Showable(Var v, FSharpMemberOrFunctionOrValue symbol)
    {
        if (!_showable.TryGetValue((v.Line, v.Col), out var showable))
            _showable[(v.Line, v.Col)] = showable = IsShowable(symbol, v.IsSelf);
        return showable;
    }

    private readonly Dictionary<(int Line, int Col), bool> _showable = new();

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

    private const string ReflectedDefinition = "Microsoft.FSharp.Core.ReflectedDefinitionAttribute";
    private const string Literal = "Microsoft.FSharp.Core.LiteralAttribute";

    private bool IsLiteral(SynBinding binding) => HasAttribute(binding.attributes, Literal);

    private bool IsReflected(SynBinding binding)
        => _rules.QuotedDefinitions && HasAttribute(binding.attributes, ReflectedDefinition);

    /// <summary>
    /// Whether one of the attributes is the given one. An attribute is recognised by what the check
    /// resolved it to, so one written through a type abbreviation counts, and by its written name
    /// as well, should the check not have resolved it.
    /// </summary>
    private bool HasAttribute(FSharpList<SynAttributeList> lists, string fullName)
    {
        var shortName = fullName[(fullName.LastIndexOf('.') + 1)..];
        foreach (var list in lists)
        {
            foreach (var attribute in list.Attributes)
            {
                var last = attribute.TypeName.LongIdent[^1].idText;
                if (last + "Attribute" == shortName || last == shortName) return true;
                if (ResolvesTo(attribute.TypeName.Range, fullName)) return true;
            }
        }
        return false;
    }

    private bool ResolvesTo(Range written, string fullName)
    {
        foreach (var uses in _usesAt.Values)
        {
            foreach (var use in uses)
            {
                if (!Within(use.Range, written) && !Within(written, use.Range)) continue;
                try
                {
                    var entity = use.Symbol switch
                    {
                        FSharpMemberOrFunctionOrValue { IsConstructor: true } constructor => constructor.DeclaringEntity?.Value,
                        FSharpEntity typeEntity => typeEntity,
                        _ => null,
                    };
                    while (entity is not null && entity.IsFSharpAbbreviation)
                    {
                        var abbreviated = Strip(entity.AbbreviatedType);
                        entity = abbreviated.HasTypeDefinition ? abbreviated.TypeDefinition : null;
                    }
                    if (entity?.TryFullName?.Value == fullName) return true;
                }
                catch
                {
                    // A symbol FCS cannot place is not the attribute.
                }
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
        // The values shown are bounded across the cell, the nearest first: a cell of many
        // statements gives each statement fewer.
        var perStatement = Math.Clamp(MaxCapturedPerCell / Math.Max(1, _sites.Count), 1, MaxCapturedPerStatement);
        foreach (var site in _sites)
        {
            if (site.Captured.Count > perStatement)
                site.Captured.RemoveRange(perStatement, site.Captured.Count - perStatement);
        }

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
        // Each physical line of the output, with the cell line F# Interactive should take it for,
        // and for a statement's check, which statement and where its captured names start.
        var physical = new List<(int Tag, string Text, int Site, List<int>? Columns)>();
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
                    physical.Add((line, text[..col].TrimEnd(), -1, null));
                    text = new string(' ', col) + text[col..];
                }

                var indent = new string(' ', col);
                foreach (var insert in pair.Value)
                {
                    var (inserted, columns) = InsertText(insert, handle);
                    physical.Add((line, indent + inserted, insert.Site, columns.Select(c => c + col).ToList()));
                }
            }
            physical.Add((line, text, -1, null));
        }

        var output = new StringBuilder();
        var lineMap = new List<int> { 0 };
        var written = new Dictionary<int, List<(int Line, int Col)>>();
        var insertedLines = new HashSet<int>();
        var expected = 1;
        for (var i = 0; i < physical.Count; i++)
        {
            var (tag, text, site, columns) = physical[i];
            if (tag != expected)
            {
                output.Append("# ").Append(tag).Append('\n');
                lineMap.Add(0);
            }
            output.Append(text);
            if (i < physical.Count - 1) output.Append('\n');
            lineMap.Add(tag);
            // Only an insertion carries a list of columns, empty for a call's entry.
            if (columns is not null)
                insertedLines.Add(lineMap.Count - 1);
            if (site >= 0 && columns is not null)
                written[site] = columns.Select(c => (lineMap.Count - 1, c)).ToList();
            expected = tag + 1;
        }

        LineMap = lineMap.ToArray();
        CapturesWritten = written;
        InsertedLines = insertedLines;
        return output.ToString();
    }

    /// <summary>
    /// For each statement's check in the text <see cref="Emit"/> wrote last, where each captured
    /// name was written, as the line of that text and the column.
    /// </summary>
    private Dictionary<int, List<(int Line, int Col)>> CapturesWritten { get; set; } = new();

    /// <summary>The lines of the text <see cref="Emit"/> wrote last that it inserted itself.</summary>
    private HashSet<int> InsertedLines { get; set; } = new();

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

    /// <summary>
    /// The text of an insertion, and where in it each captured name starts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing in it may resolve through a name a cell can define or open: no operator, and no
    /// unqualified function. A cell that defines its own <c>&amp;&amp;</c> or <c>box</c> would
    /// otherwise have its code run by every check. The text is keywords, literals, and names
    /// qualified from <c>global</c>.
    /// </para>
    /// <para>
    /// Each insertion also holds a descending <c>for</c> loop over one item, passed to <c>ignore</c>
    /// so that a computation expression reads it as an ordinary expression rather than one of the
    /// builder's own loops. F# cannot put one in
    /// a quotation, and says so when it checks the code, before any of it has run. That is the
    /// backstop for every way inserted text could land in code F# turns into data: a quotation, a
    /// <c>[&lt;ReflectedDefinition&gt;]</c> body, a lambda turned into a LINQ expression tree, or a
    /// builder that quotes its body. The rules that keep insertions out of those places are what
    /// let the rest of a cell stop; when one of them misses, the prepared text does not compile and
    /// the cell runs as written. Outside a quotation the loop runs its body once, and only on the
    /// way to a stop or, in a call's entry, while a run is being debugged.
    /// </para>
    /// </remarks>
    private (string Text, List<int> NameColumns) InsertText(Insert insert, int handle)
    {
        var columns = new List<int>();
        if (insert.Site < 0)
        {
            return ("let " + FrameName + " = if " + Probes + ".Armed then " + Ignore + " (" + Unquotable + " ()); "
                + Probes + ".Enter() else 0L", columns);
        }

        var site = _sites[insert.Site];
        var arguments = handle + ", " + insert.Site + ", " + site.Frame;
        var text = new StringBuilder()
            .Append("if ").Append(Probes).Append(".Armed then if ").Append(Probes).Append(".Hit(").Append(arguments)
            .Append(") then ").Append(Ignore).Append(" (").Append(Unquotable).Append(' ').Append(Probes).Append(".Pause(").Append(arguments).Append(", ");
        if (site.Captured.Count == 0)
        {
            text.Append("[||]");
        }
        else
        {
            text.Append("[| ");
            for (var i = 0; i < site.Captured.Count; i++)
            {
                if (i > 0) text.Append("; ");
                text.Append(Box).Append(' ');
                columns.Add(text.Length);
                text.Append(site.Captured[i].Expression);
            }
            text.Append(" |]");
        }
        text.Append("))");
        return (text.ToString(), columns);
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

        // The same code can still be typed differently. A value F# would make generic stops being
        // generic when its right-hand side is no longer a plain expression, and nothing in the
        // syntax says so. Every definition must come out with the type it has in the cell.
        var insertedLines = plan.Rewriter?.InsertedLines ?? new HashSet<int>();
        var originalTypes = DefinitionTypes(originalCheck, _ => false);
        var rewrittenTypes = DefinitionTypes(rewrittenCheck, insertedLines.Contains);
        for (var i = 0; i < Math.Max(originalTypes.Count, rewrittenTypes.Count); i++)
        {
            var a = i < originalTypes.Count ? originalTypes[i] : "(end)";
            var b = i < rewrittenTypes.Count ? rewrittenTypes[i] : "(end)";
            if (a != b)
                return "the prepared text types a definition differently: expected " + a + ", found " + b;
        }

        return null;
    }

    /// <summary>
    /// Every definition in a checked text, in the order written, with its inferred type and how
    /// many generic parameters it has. The rewriter's own definitions are left out.
    /// </summary>
    private static List<string> DefinitionTypes(FSharpCheckFileResults check, Func<int, bool> isInsertedLine)
    {
        var definitions = new List<(int Line, int Col, string Text)>();
        foreach (var use in check.GetAllUsesOfAllSymbolsInFile(FSharpOption<CancellationToken>.None))
        {
            if (!use.IsFromDefinition || use.Symbol is not FSharpMemberOrFunctionOrValue value) continue;
            if (value.LogicalName == FrameName || isInsertedLine(use.Range.StartLine)) continue;

            string text;
            try
            {
                text = value.LogicalName + " <" + value.GenericParameters.Count + "> : "
                    + value.FullType.Format(FSharpDisplayContext.Empty);
            }
            catch
            {
                text = value.LogicalName + " : ?";
            }
            definitions.Add((use.Range.StartLine, use.Range.StartColumn, text));
        }

        return definitions.OrderBy(d => d.Line).ThenBy(d => d.Col).Select(d => d.Text).ToList();
    }

    /// <summary>
    /// Finds the captured values whose name, where the check reads it, means something other than
    /// what the rewriter meant: a member such as a property that an <c>open</c> brought into scope
    /// (reading it would run it), a different declaration of the same name, or, for a value from an
    /// earlier cell, anything other than that cell's own top-level value.
    /// </summary>
    /// <returns>Each such value, as its statement and its place in that statement's list.</returns>
    public static List<(int Site, int Index)> FindMisreadCaptures(Plan plan, FSharpCheckFileResults rewrittenCheck)
    {
        var misread = new List<(int Site, int Index)>();
        var rewriter = plan.Rewriter;
        if (rewriter is null) return misread;

        var lineMap = rewriter.LineMap;
        int Map(int line) => line > 0 && line < lineMap.Length ? lineMap[line] : line;

        // Positions in a check of the prepared text are its own lines; declarations are matched to
        // the cell's through the line map.
        var usesAt = new Dictionary<(int Line, int Col), List<FSharpSymbolUse>>();
        var declarations = new Dictionary<(int Line, int Col), FSharpSymbol>();
        foreach (var use in rewrittenCheck.GetAllUsesOfAllSymbolsInFile(FSharpOption<CancellationToken>.None))
        {
            var at = (use.Range.StartLine, use.Range.StartColumn);
            if (!usesAt.TryGetValue(at, out var list))
                usesAt[at] = list = new List<FSharpSymbolUse>();
            list.Add(use);
            if (use.IsFromDefinition)
                declarations[(Map(use.Range.StartLine), use.Range.StartColumn)] = use.Symbol;
        }

        for (var site = 0; site < rewriter._sites.Count; site++)
        {
            var captured = rewriter._sites[site].Captured;
            if (!rewriter.CapturesWritten.TryGetValue(site, out var positions) || positions.Count != captured.Count)
            {
                for (var i = 0; i < captured.Count; i++) misread.Add((site, i));
                continue;
            }

            for (var i = 0; i < captured.Count; i++)
            {
                if (!ReadsWhatWasMeant(captured[i], positions[i], usesAt, declarations))
                    misread.Add((site, i));
            }
        }

        return misread;
    }

    private static bool ReadsWhatWasMeant(
        Captured captured, (int Line, int Col) written,
        Dictionary<(int Line, int Col), List<FSharpSymbolUse>> usesAt,
        Dictionary<(int Line, int Col), FSharpSymbol> declarations)
    {
        FSharpMemberOrFunctionOrValue? read = null;
        foreach (var col in new[] { written.Col, written.Col + 2 })
        {
            if (!usesAt.TryGetValue((written.Line, col), out var uses)) continue;
            read = uses.Select(u => u.Symbol).OfType<FSharpMemberOrFunctionOrValue>()
                .FirstOrDefault(v => v.LogicalName == captured.Name);
            if (read is not null) break;
        }

        if (read is null) return false;

        try
        {
            // Reading a member runs it.
            if (read.IsMember || read.IsProperty || read.IsEvent) return false;

            if (captured.DeclaredAt is { } declaredAt)
            {
                return declarations.TryGetValue(declaredAt, out var declared) && declared.IsEffectivelySameAs(read);
            }

            // A value an earlier cell declared at its top level, not one this cell declares, and
            // not one in a module that an open brought into scope.
            if (declarations.Values.Any(d => d.IsEffectivelySameAs(read))) return false;
            return read.DeclaringEntity is { } entity && InteractionModule.IsMatch(entity.Value.FullName);
        }
        catch
        {
            return false;
        }
    }

    // Compared as a multiset: a warning the prepared text draws twice where the cell draws it once
    // is a difference.
    private static List<string> Diagnostics(FSharpParseFileResults parse, FSharpCheckFileResults check)
        => parse.Diagnostics.Concat(check.Diagnostics)
            .Select(d => (d.Severity.IsError ? "Error" : "Warning") + " FS" + d.ErrorNumber + " ("
                + d.StartLine + "," + d.StartColumn + "-" + d.EndLine + "," + d.EndColumn + ") " + d.Message)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

    // ------------------------------------------------------------------ types

    /// <summary>
    /// The rules that keep inserted text out of code F# turns into data. All apply outside tests.
    /// A test turns one off to show that the backstop in <see cref="InsertText"/> holds without it.
    /// </summary>
    /// <param name="QuotingCalls">No insertion inside a call to a member that could quote its argument.</param>
    /// <param name="QuotingSetters">No insertion inside a named argument or a set of a property or field that could.</param>
    /// <param name="QuotedDefinitions">No insertion inside a <c>[&lt;ReflectedDefinition&gt;]</c> binding, member, type or module.</param>
    /// <param name="CoreBuildersOnly">Insertions in computation expressions of F#'s own builders only.</param>
    internal sealed record RewriteRules(
        bool QuotingCalls = true, bool QuotingSetters = true, bool QuotedDefinitions = true, bool CoreBuildersOnly = true)
    {
        public static readonly RewriteRules All = new();
    }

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

        /// <summary>
        /// The same plan without the captured values given, each as a statement and its place in
        /// that statement's list.
        /// </summary>
        public Plan WithoutCaptures(IReadOnlyCollection<(int Site, int Index)> dropped)
        {
            if (Rewriter is null) return this;
            foreach (var group in dropped.GroupBy(d => d.Site))
            {
                var captured = Rewriter._sites[group.Key].Captured;
                foreach (var index in group.Select(d => d.Index).OrderByDescending(i => i))
                    captured.RemoveAt(index);
            }
            return Rewriter.ToPlan();
        }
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

    /// <summary>
    /// A value a statement's check hands over at a stop.
    /// </summary>
    /// <param name="DeclaredAt">
    /// Where in the cell the name is declared, or <c>null</c> for a value from an earlier cell.
    /// </param>
    private sealed record Captured(
        string Name, string? Expression, string Type, string NullText, (int Line, int Col)? DeclaredAt);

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
