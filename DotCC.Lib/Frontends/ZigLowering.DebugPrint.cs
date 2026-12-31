#nullable enable

using System.Collections.Generic;
using System.Text;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Curated <c>std.debug.print</c> (wall-plan W6) — the biggest remaining <c>std</c> idiom, and
/// the last brick of the monomorphization arc. <c>std.debug.print("{d} {s}\n", .{n, s})</c> writes a
/// formatted line to STDERR (exactly as real Zig does — <c>std.debug.print</c> is stderr, not stdout).
///
/// <para>No comptime reflection is needed (the AOT rule): the format string is a comptime literal, so it
/// is parsed AT LOWERING TIME and its <c>{…}</c> placeholders paired POSITIONALLY with the argument
/// tuple's elements — the tuple is right there in the call, its arity and element types already known.
/// Each placeholder is translated to the equivalent C <c>printf</c> conversion, and the whole thing
/// lowers to <c>fprintf(stderr, "&lt;C-fmt&gt;").Arg(…).Done()</c> over dotcc's existing printf-builder
/// (the "printf-builder precedent"). The runtime <c>PrintfBuilder</c> keeps a 64-bit argument's 64 bits, so
/// the C conversion needs no length modifier; it decides the sign, as C's does, so <c>{d}</c>/<c>{}</c>
/// is <c>%d</c> for a signed integer and <c>%u</c> for an unsigned one. <c>{x}</c> → <c>%x</c>,
/// <c>{c}</c> → <c>%c</c>, <c>{s}</c> → <c>%s</c>.</para>
///
/// <para>Curated subset (the rest is a loud, specific cut — <c>std</c> stays a curated-paths resolver):
/// the placeholders <c>{}</c>, <c>{d}</c>, <c>{s}</c>, <c>{c}</c>, <c>{x}</c>, <c>{X}</c> on integer /
/// string-pointer arguments; <c>{{</c> / <c>}}</c> escapes; a plain string-literal format. Cuts: a width /
/// alignment / named specifier (<c>{d:0>5}</c>, <c>{[name]}</c>), <c>{any}</c>, a float / bool / slice /
/// struct argument, and a non-literal format or non-<c>.{…}</c> argument tuple.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>What the lowering itself uses of the C library (<see cref="Symbol.IsCompilersOwn"/>). Marked
    /// <c>FromSystemHeader</c> so no declaration is emitted for it.</summary>
    private static Symbol LibrarySymbol(string name, SymKind kind, CType type) => new()
    {
        Name = name,
        TargetName = name,
        Kind = kind,
        Type = type,
        IsGlobal = true,
        FromSystemHeader = true,
        IsCompilersOwn = true,
    };

    /// <summary>libc's <c>stderr</c> stream (a <c>FILE*</c>), which the runtime's <c>fprintf</c> routes to
    /// <see cref="System.Console.Error"/>.</summary>
    private static readonly Symbol StderrSymbol = LibrarySymbol("stderr", SymKind.Var, new CType.Pointer(CType.Void));

    private static readonly Symbol FprintfSymbol = LibrarySymbol("fprintf", SymKind.Func,
        new CType.Func(CType.Int, new[] { new CType.Pointer(CType.Void), new CType.Pointer(CType.Char) }, Variadic: true));

    private static readonly Symbol MemcpySymbol = LibrarySymbol("memcpy", SymKind.Func,
        new CType.Func(new CType.Pointer(CType.Void), new[] { new CType.Pointer(CType.Void), new CType.Pointer(CType.Void), CType.ULong }, Variadic: false));

    /// <summary>Lower <c>std.debug.print(fmt, .{args})</c> (wall-plan W6; a registry row, the dispatcher checks the
    /// arity). Any other <c>std.debug</c> member (<c>assert</c>, <c>panic</c>, ...) has no row and is a clear cut.</summary>
    internal CExpr LowerDebugPrint(IReadOnlyList<Item> argItems)
    {
        // The format string must be a plain string literal (a comptime-const format is a V1 cut).
        if (argItems[0].Content is not Zig.StrLit fmtLit)
        {
            throw new IrUnsupportedException(
                "zig `std.debug.print`: the format string must be a string literal (wall-plan W6)");
        }
        // The arguments are the positional elements of the `.{…}` tuple literal — lowered here so the
        // format translation can pair each `{…}` placeholder with its argument's type.
        var argExprs = ExtractDebugPrintArgs(argItems[1]);

        // Translate the Zig format → a C printf format string, pairing placeholders with arg types.
        var cFmtLexeme = TranslateZigDebugFormat(Tok(fmtLit.Arg0), argExprs);
        var segs = new List<string> { cFmtLexeme };
        DotCC.EmitHelpers.EncodeStringLiteral(segs, out var byteLen);
        var fmtExpr = new LitStr(segs) { Type = new CType.Array(CType.Char, byteLen) };

        // `fprintf(stderr, fmt).Arg(a).Arg(b)….Done()` — the backend's printf-family fluent lowering
        // (fixed args: the stream + the format; the rest become `.Arg(…)` in order).
        var callArgs = new List<CExpr> { new VarRef(StderrSymbol) { Type = StderrSymbol.Type }, fmtExpr };
        callArgs.AddRange(argExprs);
        return new Call("fprintf", callArgs, ParamTypes: null, CalleeSym: FprintfSymbol) { Type = CType.Void };
    }

    /// <summary>Extract the argument tuple's positional elements (<c>.{a, b, …}</c>) and lower each. An
    /// empty <c>.{}</c> yields no arguments; a non-literal tuple or a named element is a V1 cut (the
    /// elements must be known syntactically to pair with the format placeholders).</summary>
    private List<CExpr> ExtractDebugPrintArgs(Item tupleItem)
    {
        IReadOnlyList<Item> elems;
        switch (tupleItem.Content)
        {
            case Zig.AnonStructInit a: elems = Flatten(a.Arg2); break;   // `.{ e0, e1, … }`
            case Zig.AnonStructInitEmpty: return new List<CExpr>();       // `.{}`
            default:
                throw new IrUnsupportedException(
                    "zig `std.debug.print`: the arguments must be an anonymous tuple literal `.{…}` (wall-plan W6)");
        }
        var result = new List<CExpr>(elems.Count);
        foreach (var e in elems)
        {
            if (e.Content is not Zig.FieldInitPositional pos)
            {
                throw new IrUnsupportedException(
                    "zig `std.debug.print`: the argument tuple must be positional (`.{a, b}`), not `.{ .field = … }`");
            }
            result.Add(LowerExpr(pos.Arg0));
        }
        return result;
    }

    /// <summary>Translate a Zig format string (the raw quoted lexeme) into a C <c>printf</c> format
    /// string (a re-quoted lexeme fed back through the shared string-literal encoder), pairing each
    /// <c>{…}</c> placeholder with the corresponding argument's type. The walk runs on the ESCAPED
    /// lexeme so backslash escapes (<c>\n</c>, <c>\xNN</c>, …) pass through untouched for the shared
    /// decoder; <c>{{</c>/<c>}}</c> fold to literal braces, a literal <c>%</c> is doubled to <c>%%</c>
    /// (printf-escaped), and the placeholder count must match the argument count (as real Zig
    /// enforces at comptime).</summary>
    private string TranslateZigDebugFormat(string rawLexeme, List<CExpr> args)
    {
        // A `\\`-prefixed multiline string as a format is a rare V1 cut; a normal `"…"` literal expands
        // its `\u{…}` escapes to `\xNN` first (same reshaping the ordinary StrLit path does).
        if (rawLexeme.StartsWith("\\", System.StringComparison.Ordinal))
        {
            throw new IrUnsupportedException(
                "zig `std.debug.print`: a multiline (`\\\\`) format string is not supported yet (wall-plan W6)");
        }
        var inner = UnquoteStringLiteral(NormalizeZigByteEscapes(rawLexeme));
        var sb = new StringBuilder(inner.Length + 8);
        int ai = 0;
        int i = 0;
        while (i < inner.Length)
        {
            char ch = inner[i];
            if (ch == '\\')
            {
                // An escape sequence — copy the backslash and its selector verbatim; the remaining
                // characters (hex/octal digits) are ordinary literals and copied on later iterations.
                sb.Append(ch);
                if (i + 1 < inner.Length) { sb.Append(inner[i + 1]); i += 2; } else { i++; }
                continue;
            }
            if (ch == '{')
            {
                if (i + 1 < inner.Length && inner[i + 1] == '{') { sb.Append('{'); i += 2; continue; }
                int close = inner.IndexOf('}', i + 1);
                if (close < 0)
                {
                    throw new IrUnsupportedException("zig `std.debug.print`: unmatched `{` in the format string");
                }
                var spec = inner.Substring(i + 1, close - (i + 1));
                if (ai >= args.Count)
                {
                    throw new IrUnsupportedException(
                        $"zig `std.debug.print`: more `{{…}}` placeholders than the {args.Count} argument(s) supplied");
                }
                // `{}` of a bool prints `true` / `false` (task #81): the argument becomes that string.
                if (spec.Trim() is "" or "any" && IsZigBoolValue(args[ai]))
                {
                    args[ai] = new CondExpr(args[ai], BoolWord("true"), BoolWord("false")) { Type = new CType.Pointer(CType.Char) };
                    sb.Append("%s");
                }
                else
                {
                    if (spec.Trim() == "s") { args[ai] = PrintedText(args[ai]); }
                    sb.Append(DebugConv(spec, args[ai].Type));
                }
                ai++;
                i = close + 1;
                continue;
            }
            if (ch == '}')
            {
                if (i + 1 < inner.Length && inner[i + 1] == '}') { sb.Append('}'); i += 2; continue; }
                throw new IrUnsupportedException(
                    "zig `std.debug.print`: unmatched `}` in the format string (use `}}` for a literal brace)");
            }
            if (ch == '%') { sb.Append("%%"); i++; continue; }   // printf-escape a literal percent
            sb.Append(ch);
            i++;
        }
        if (ai != args.Count)
        {
            throw new IrUnsupportedException(
                $"zig `std.debug.print`: {args.Count} argument(s) but {ai} `{{…}}` placeholder(s) — they must match");
        }
        return "\"" + sb + "\"";
    }

    /// <summary>The argument of a <c>{s}</c>, whose <c>%s</c> prints all the elements of a slice and the bytes up to the first
    /// NUL behind a pointer. A string literal without a NUL inside stays the pointer it is, one of several too, which needs
    /// no slice (the wat target has none). Any other array, or pointer to one, becomes the slice of its elements.</summary>
    private CExpr PrintedText(CExpr arg)
    {
        if (AsTextPointer(arg) is { } pointer) { return pointer; }
        return (arg.Type.Unqualified as CType.Array ?? PointedArray(arg).Type) is { Element: var cell, Count: not null } && IntegerTypeOf(cell) is { Bytes: 1 }
            ? CoerceToSlice(arg, new CType.Slice(cell.WithQuals(TypeQual.Const)))
            : arg;
    }

    /// <summary>A string literal, or a value every arm of which is one, as a pointer to text that ends at its first NUL; null
    /// for any other value, and for a literal with a NUL inside. A name for a literal is taken for one without, unless its
    /// text is known.</summary>
    private CExpr? AsTextPointer(CExpr arg)
    {
        switch (arg)
        {
            case LitStr literal: return DotCC.EmitHelpers.StringByteValues(literal.Segments).Contains(0) ? null : arg;
            case VarRef { Sym: var name } when IsStringLiteralValue(arg):
                return _constStringLocals.TryGetValue(name, out var text) && text.Contains('\0')
                    || _ir.ConstGlobalInits.TryGetValue(name, out var init) && init is LitStr && AsTextPointer(init) is null ? null : arg;
            case Paren p: return AsTextPointer(p.Inner);
            // A whole literal as a slice, which it is where strings of different lengths meet.
            case SliceNew { Ptr: var start, Len: LitInt { Value: { } length } } when StringArrayType(start)?.Count == length: return AsTextPointer(start);
            case CondExpr c when AsTextPointer(c.Then) is { } then && AsTextPointer(c.Else) is { } otherwise:
                return c with { Then = then, Else = otherwise, Type = TextPointerType };
            case SwitchExpr s when s.Arms.All(a => AsTextPointer(a.Value) is not null):
                return s with { Arms = s.Arms.Select(a => a with { Value = AsTextPointer(a.Value) ?? a.Value }).ToList(), Type = TextPointerType };
            default: return null;
        }
    }

    /// <summary>zig's <c>[*:0]const u8</c>.</summary>
    private static readonly CType TextPointerType = new CType.Pointer(CType.UChar.WithQuals(TypeQual.Const));

    /// <summary>True for a zig `bool` value: a `_Bool`-typed expression, or a comparison, a logical operator, or a bitwise
    /// one over two bools (typed C `int` in the IR, as C types them).</summary>
    private static bool IsZigBoolValue(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e.Type?.Unqualified is CType.Prim { Name: "_Bool" }
            || e is Binary { Op: BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge or BinOp.LogAnd or BinOp.LogOr }
            || e is Unary { Op: UnOp.LogNot }
            || e is Binary { Op: BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor, Left: var left, Right: var right } && IsZigBoolValue(left) && IsZigBoolValue(right);
    }

    /// <summary>The string literal <paramref name="word"/> (<c>true</c> / <c>false</c>) for a bool printed by <c>{}</c>.</summary>
    private static LitStr BoolWord(string word)
    {
        var segs = new List<string> { "\"" + word + "\"" };
        DotCC.EmitHelpers.EncodeStringLiteral(segs, out var byteLen);
        return new LitStr(segs) { Type = new CType.Array(CType.Char, byteLen) };
    }

    /// <summary>Map one Zig format placeholder spec (the text between the braces) + its argument's type
    /// to the equivalent C <c>printf</c> conversion. A 64-bit argument keeps its 64 bits, so no length
    /// modifier is needed, and the conversion decides the sign. The curated subset (wall-plan W6): <c>{}</c>/<c>{d}</c>
    /// (integer decimal, <c>%u</c> for an unsigned type), <c>{c}</c> (char), <c>{x}</c>/<c>{X}</c> (hex), <c>{s}</c> (string pointer).
    /// A width / alignment / named specifier, <c>{any}</c>, or a type the conversion doesn't fit is a
    /// loud, specific cut.</summary>
    private static string DebugConv(string spec, CType? argType)
    {
        spec = spec.Trim();
        if (spec.Contains(':') || spec.Contains('['))
        {
            throw new IrUnsupportedException(
                $"zig `std.debug.print`: the format specifier `{{{spec}}}` (width / alignment / named) is not supported yet (wall-plan W6)");
        }
        switch (spec)
        {
            case "":
            case "d": RequireInt(spec, argType); return argType?.Unqualified is CType.Prim { Signed: false } ? "%u" : "%d";
            case "c": RequireInt(spec, argType); return "%c";
            case "x": RequireInt(spec, argType); return "%x";
            case "X": RequireInt(spec, argType); return "%X";
            case "s": RequireStr(argType); return "%s";
            default:
                throw new IrUnsupportedException(
                    $"zig `std.debug.print`: the format placeholder `{{{spec}}}` is not supported yet — "
                    + "wall-plan W6 supports {}, {d}, {s}, {c}, {x}, {X}");
        }
    }

    /// <summary>Require an integer argument for an integer conversion (<c>{}</c>/<c>{d}</c>/<c>{c}</c>/
    /// <c>{x}</c>). A <c>bool</c> is excluded (Zig prints it as <c>true</c>/<c>false</c>, which C
    /// <c>%d</c> can't match); a float / slice / struct is a clear cut.</summary>
    private static void RequireInt(string spec, CType? argType)
    {
        if (argType?.Unqualified is CType.Prim { Name: not "_Bool" } p && p.IsInteger) { return; }
        var shown = spec.Length == 0 ? "{}" : $"{{{spec}}}";
        throw new IrUnsupportedException(
            $"zig `std.debug.print`: the `{shown}` placeholder needs an integer argument, got "
            + $"`{argType?.Describe() ?? "?"}` (float / bool / slice / struct formatting is not supported yet — wall-plan W6)");
    }

    /// <summary>Require a string argument for <c>{s}</c>: a NUL-terminated string pointer (a string literal /
    /// <c>[*:0]const u8</c> / <c>[*c]const u8</c>, a byte pointer or char array), or a byte SLICE (<c>[]const u8</c>),
    /// which the runtime builder prints as exactly <c>.len</c> bytes (its <c>Arg(ConstSlice&lt;byte&gt;)</c> overload), as
    /// zig's <c>{s}</c> does, never reading to a NUL.</summary>
    private static void RequireStr(CType? argType)
    {
        var t = argType?.Unqualified;
        bool ok = t switch
        {
            CType.Pointer ptr => IsByteSized(ptr.Pointee),
            CType.Array arr => IsByteSized(arr.Element),
            CType.Slice slice => IsByteSized(slice.Element),
            _ => false,
        };
        if (ok) { return; }
        throw new IrUnsupportedException(
            $"zig `std.debug.print`: the `{{s}}` placeholder needs a NUL-terminated string pointer "
            + $"(a string literal / `[*:0]const u8`) or a byte slice, got `{argType?.Describe() ?? "?"}`");
    }

    /// <summary>True for a one-byte integer element (a <c>char</c> / <c>u8</c> / <c>i8</c>) — the element
    /// of a C string, so a pointer/array of it decays to the <c>byte*</c> that <c>%s</c> expects.</summary>
    private static bool IsByteSized(CType elem)
        => elem.Unqualified is CType.Prim p && p.IsInteger && p.Bytes == 1;
}
