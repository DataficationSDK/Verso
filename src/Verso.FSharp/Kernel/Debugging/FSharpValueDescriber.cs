using System.Collections;
using System.Globalization;
using System.Text;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Microsoft.FSharp.Reflection;

namespace Verso.FSharp.Kernel.Debugging;

/// <summary>
/// Reduces a value to a short line of text for the Variables list at a stop, in the way F# writes
/// values, without changing the value and without unbounded work.
/// </summary>
/// <remarks>
/// <para>
/// F#'s own <c>%A</c> formatting is not used. It walks the first items of a lazy sequence, which
/// would run it, and its cost grows with the value. Everything here stops building as soon as the
/// text is long enough to be cut, so a huge string or list costs no more than a small one.
/// </para>
/// <para>
/// Records, unions and tuples are taken apart through F# reflection, which reads the fields the
/// compiler generated and runs none of the cell's own code. Anything else is shown through its
/// <c>ToString</c>, which can run code a cell wrote; the controller makes sure that code cannot stop.
/// What a value holds, the items of a list or the fields of a record, is never shown that way:
/// an item that is not itself a plain value or an F# structure is named rather than shown.
/// </para>
/// </remarks>
internal static class FSharpValueDescriber
{
    // The same limits as the other kernels' values: the Debug panel shows a value's first lines
    // and the whole of it when pointed at.
    private const int MaxLength = 1000;
    private const int MaxItems = 20;
    private const int MaxFields = 5;
    private const int MaxDepth = 2;

    /// <summary>
    /// Describes a value.
    /// </summary>
    /// <param name="value">The value, boxed.</param>
    /// <param name="nullText">
    /// How a null reads for the declared type: <c>None</c> for an option, <c>()</c> for unit, and
    /// <c>null</c> otherwise. F# represents the first two as null at run time.
    /// </param>
    public static string Describe(object? value, string nullText = "null")
    {
        var text = new StringBuilder();
        try
        {
            Append(text, value, nullText, 0);
        }
        catch
        {
            text.Clear();
            text.Append('{').Append(value?.GetType().Name ?? "null").Append('}');
        }

        return text.Length > MaxLength ? text.ToString(0, MaxLength - 3) + "..." : text.ToString();
    }

    private static bool Full(StringBuilder text) => text.Length > MaxLength;

    private static void Append(StringBuilder text, object? value, string nullText, int depth)
    {
        if (Full(text)) return;

        switch (value)
        {
            case null:
                text.Append(nullText);
                return;
            case string s:
                // Cut before quoting, so a very long string is never copied whole.
                text.Append('"').Append(s, 0, Math.Min(s.Length, MaxLength)).Append('"');
                return;
            case char c:
                text.Append('\'').Append(c).Append('\'');
                return;
            case bool b:
                text.Append(b ? "true" : "false");
                return;
            case Unit:
                text.Append("()");
                return;
            case Exception ex when depth == 0:
                text.Append(ex.GetType().Name).Append(": ").Append(Cut(ex.Message));
                return;
            case Delegate:
                text.Append('{').Append(value.GetType().Name).Append('}');
                return;
            case Task task:
                text.Append(FriendlyName(value.GetType())).Append(" (").Append(task.Status).Append(')');
                return;
        }

        var type = value.GetType();

        if (IsGeneric(type, typeof(Lazy<>)))
        {
            AppendLazy(text, value, type, depth);
            return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "Microsoft.FSharp.Control.FSharpAsync`1")
        {
            text.Append('{').Append(FriendlyName(type)).Append('}');
            return;
        }

        if (value is IFormattable formattable && (type.IsPrimitive || value is decimal))
        {
            text.Append(formattable.ToString(null, CultureInfo.CurrentCulture));
            return;
        }

        if (IsGeneric(type, typeof(FSharpList<>)))
        {
            AppendItems(text, (IEnumerable)value, "[", "]", depth, NullTextFor(type.GetGenericArguments()[0]));
            return;
        }

        if (type.IsArray)
        {
            AppendItems(text, (IEnumerable)value, "[|", "|]", depth, NullTextFor(type.GetElementType()));
            return;
        }

        if (IsGeneric(type, typeof(FSharpMap<,>)))
        {
            AppendItems(text, (IEnumerable)value, "map [", "]", depth, "null");
            return;
        }

        if (IsGeneric(type, typeof(FSharpSet<>)))
        {
            AppendItems(text, (IEnumerable)value, "set [", "]", depth, NullTextFor(type.GetGenericArguments()[0]));
            return;
        }

        if (depth < MaxDepth && TryAppendFSharpStructure(text, value, type, depth))
            return;

        // A union case with no fields is only a name, however deep it sits. F# stores some as an
        // instance of a class of its own, whose name is not the case's.
        if (TryAppendCaseWithoutFields(text, value, type))
            return;

        // What a value holds is shown only as far as that runs none of the cell's code. The value
        // itself is shown through its ToString or Count, as the C# kernel shows one; an item or a
        // field that would need the same is named instead.
        if (depth > 0)
        {
            // A date, a time span or a GUID is the runtime's own and formats without running
            // anything of the cell's.
            if (value is IFormattable plain && type.IsValueType && !type.IsGenericType
                && type.Assembly == typeof(object).Assembly)
            {
                text.Append(Cut(plain.ToString(null, CultureInfo.CurrentCulture)));
                return;
            }

            text.Append('{').Append(FriendlyName(type)).Append('}');
            return;
        }

        if (value is ICollection collection)
        {
            text.Append("Count = ").Append(collection.Count.ToString(CultureInfo.CurrentCulture));
            return;
        }

        if (value is IEnumerable)
        {
            // A sequence that is not already a collection is named rather than run: running it to
            // show it could have effects, and a sequence that can be read only once would leave
            // the cell with nothing to read.
            text.Append('{').Append(FriendlyName(type)).Append('}');
            return;
        }

        if (value is IFormattable other)
        {
            text.Append(Cut(other.ToString(null, CultureInfo.CurrentCulture)));
            return;
        }

        // A class that does not say how to show itself is named, rather than shown as the name
        // F# Interactive gave the type it compiled.
        var shown = value.ToString() ?? "";
        if (shown == type.ToString())
            text.Append('{').Append(FriendlyName(type)).Append('}');
        else
            text.Append(Cut(shown));
    }

    private static void AppendLazy(StringBuilder text, object value, Type type, int depth)
    {
        // Showing a lazy value must not force it.
        if (type.GetProperty("IsValueCreated")?.GetValue(value) is true)
            Append(text, type.GetProperty("Value")?.GetValue(value), "null", depth + 1);
        else
            text.Append(value.ToString());
    }

    private static void AppendItems(StringBuilder text, IEnumerable items, string open, string close, int depth, string nullText)
    {
        text.Append(open);
        var count = 0;
        var enumerator = items.GetEnumerator();
        try
        {
            while (enumerator.MoveNext())
            {
                if (count == MaxItems || Full(text))
                {
                    text.Append("; ...");
                    break;
                }

                if (count > 0) text.Append("; ");
                var item = enumerator.Current;
                if (item is DictionaryEntry entry)
                    item = (entry.Key, entry.Value);
                AppendItem(text, item, depth + 1, nullText);
                count++;
            }
        }
        finally
        {
            (enumerator as IDisposable)?.Dispose();
        }
        text.Append(close);
    }

    private static void AppendItem(StringBuilder text, object? item, int depth, string nullText)
    {
        if (item is null)
        {
            text.Append(nullText);
            return;
        }

        var type = item.GetType();
        if (IsGeneric(type, typeof(KeyValuePair<,>)))
        {
            text.Append('(');
            Append(text, type.GetProperty("Key")!.GetValue(item), "null", depth);
            text.Append(", ");
            Append(text, type.GetProperty("Value")!.GetValue(item), "null", depth);
            text.Append(')');
            return;
        }

        // Too deep to show, except for a union case that is nothing but its name.
        if (depth > MaxDepth && !type.IsPrimitive && item is not string)
        {
            if (!TryAppendCaseWithoutFields(text, item, type))
                text.Append("...");
            return;
        }

        Append(text, item, nullText, depth);
    }

    private static bool TryAppendFSharpStructure(StringBuilder text, object value, Type type, int depth)
    {
        if (FSharpType.IsTuple(type))
        {
            var fields = FSharpValue.GetTupleFields(value);
            text.Append('(');
            AppendFields(text, fields, FSharpType.GetTupleElements(type), null, ", ", depth);
            text.Append(')');
            return true;
        }

        if (FSharpType.IsRecord(type, FSharpOption<System.Reflection.BindingFlags>.Some(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)))
        {
            var info = FSharpType.GetRecordFields(type, FSharpOption<System.Reflection.BindingFlags>.Some(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
            var fields = FSharpValue.GetRecordFields(value, FSharpOption<System.Reflection.BindingFlags>.Some(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));
            var anonymous = type.Name.Contains("AnonymousType", StringComparison.Ordinal);
            text.Append(anonymous ? "{| " : "{ ");
            AppendFields(text, fields, info.Select(f => f.PropertyType).ToArray(), info.Select(f => f.Name).ToArray(), "; ", depth);
            text.Append(anonymous ? " |}" : " }");
            return true;
        }

        if (FSharpType.IsUnion(type, FSharpOption<System.Reflection.BindingFlags>.Some(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)))
        {
            var (caseInfo, fields) = FSharpValue.GetUnionFields(value, type, FSharpOption<System.Reflection.BindingFlags>.Some(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)).ToValueTuple();
            text.Append(caseInfo.Name);
            if (fields.Length == 0) return true;

            text.Append(' ');
            var wrap = fields.Length > 1 || NeedsParentheses(fields[0]);
            if (wrap) text.Append('(');
            AppendFields(text, fields, caseInfo.GetFields().Select(f => f.PropertyType).ToArray(), null, ", ", depth);
            if (wrap) text.Append(')');
            return true;
        }

        return false;
    }

    private static bool TryAppendCaseWithoutFields(StringBuilder text, object value, Type type)
    {
        var flags = FSharpOption<System.Reflection.BindingFlags>.Some(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        if (!FSharpType.IsUnion(type, flags)) return false;

        var (caseInfo, fields) = FSharpValue.GetUnionFields(value, type, flags).ToValueTuple();
        if (fields.Length > 0) return false;
        text.Append(caseInfo.Name);
        return true;
    }

    /// <summary>How a null reads for a value of this type: F# keeps <c>None</c> and <c>()</c> as null.</summary>
    private static string NullTextFor(Type? type)
    {
        if (type is null) return "null";
        if (IsGeneric(type, typeof(FSharpOption<>))) return "None";
        if (type == typeof(Unit)) return "()";
        return "null";
    }

    private static bool NeedsParentheses(object? field)
    {
        if (field is null) return false;
        var type = field.GetType();
        return FSharpType.IsUnion(type, FSharpOption<System.Reflection.BindingFlags>.None)
            && FSharpValue.GetUnionFields(field, type, FSharpOption<System.Reflection.BindingFlags>.None).Item2.Length > 0;
    }

    private static void AppendFields(
        StringBuilder text, object[] fields, Type[] types, string[]? names, string separator, int depth)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (i == MaxFields || Full(text))
            {
                text.Append(separator).Append("...");
                return;
            }

            if (i > 0) text.Append(separator);
            if (names is not null) text.Append(names[i]).Append(" = ");

            var field = fields[i];
            var nullText = i < types.Length ? NullTextFor(types[i]) : "null";
            if (depth + 1 > MaxDepth && field is not null && !field.GetType().IsPrimitive && field is not string
                && !TryAppendCaseWithoutFields(text, field, field.GetType()))
                text.Append("...");
            else
                Append(text, field, nullText, depth + 1);
        }
    }

    private static string Cut(string text) => text.Length > MaxLength ? text[..MaxLength] : text;

    private static bool IsGeneric(Type type, Type definition)
        => type.IsGenericType && type.GetGenericTypeDefinition() == definition;

    private static string FriendlyName(Type type)
    {
        if (!type.IsGenericType) return type.Name;
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];
        return name + "<" + string.Join(", ", type.GetGenericArguments().Select(FriendlyName)) + ">";
    }
}
