#nullable enable

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Expressions: the <c>LowerExpr</c> dispatcher, <c>LowerExprSink</c> and every
/// value-position lowering helper (calls, concat/repeat, catch/orelse helpers, coercions).
/// <c>LowerExpr</c> routes each node kind to a category method in its own partial file:
/// <c>ZigLowering.Exprs.Literals.cs</c> (literals), <c>.Names.cs</c> (identifiers and field
/// access), <c>.Access.cs</c> (deref, subscript, slices, unwrap), <c>.Operators.cs</c>
/// (operators, comptime, concat/repeat), <c>.ControlFlow.cs</c> (value if/switch, labeled
/// blocks, orelse/catch) and <c>.Builtins.cs</c> (builtins and asm).
/// One concern of the <see cref="ZigLowering"/> binder; class doc + shared state live
/// in the main file.</summary>
internal sealed partial class ZigLowering
{
    // ---- expressions -----------------------------------------------------

    /// <summary>Routes an expression node to its category method (see the <c>ZigLowering.Exprs.*.cs</c> files);
    /// calls and struct initializers delegate straight to their lowering.</summary>
    private CExpr LowerExpr(Item expr)
    {
        var (buffer, before, memory) = (_hoist, _hoist?.Size ?? default, OpenMemory());
        return Run(memory, buffer, before, AtItsTurn(buffer, before, LowerExprCore(expr)));
    }

    /// <summary>See <see cref="LowerExpr"/>.</summary>
    private CExpr LowerExprCore(Item expr)
    {
        if (_placeRoot is var (root, constant) && ReferenceEquals(root, expr)) { return new VarRef(constant) { Type = constant.Type, IsLValue = true }; }
        if (TakeReadArgument(expr) is { } ready) { return Remember(expr, ready); }
        switch (expr.Content)
        {
            case Zig.IntLit or Zig.FloatLit or Zig.TrueLit or Zig.FalseLit or Zig.CharLit or Zig.StrLit or Zig.NullLit or Zig.UndefinedLit or Zig.VoidArg or Zig.VoidValue or Zig.EnumLit or Zig.ErrorLit or Zig.ErrorSet or Zig.ErrSetMerge:
                return LowerLiteralExpr(expr);
            case Zig.Ident id:
                return NamedValue(LowerIdentExpr(id));
            case Zig.Field fld:
                return Remember(expr, NamedValue(LowerFieldExpr(expr, fld)));
            case Zig.Index or Zig.Deref or Zig.Unwrap:
                return Remember(expr, LowerAccessExpr(expr));
            case Zig.SliceRange or Zig.SliceOpen or Zig.SliceRangeSentinel or Zig.SliceOpenSentinel:
                return LowerAccessExpr(expr);
            case Zig.Add or Zig.Sub or Zig.Mul or Zig.AddWrap or Zig.SubWrap or Zig.MulWrap or Zig.AddSat or Zig.SubSat or Zig.MulSat or Zig.ShlSat or Zig.DivOp or Zig.ModOp or Zig.CmpEq or Zig.CmpNe or Zig.CmpLt or Zig.CmpGt or Zig.CmpLe or Zig.CmpGe or Zig.BoolOr or Zig.BoolAnd or Zig.BitAnd or Zig.BitXor or Zig.BitOr or Zig.Shl or Zig.Shr or Zig.PreNeg or Zig.PreNegWrap or Zig.PreBitNot or Zig.PreNot or Zig.PreAddrOf or Zig.PreTry or Zig.PreComptime or Zig.Concat or Zig.Repeat:
                return Remember(expr, LowerOperatorExpr(expr));
            case Zig.SwitchExprEmpty or Zig.Grouped or Zig.IfElseExpr or Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch or Zig.WhileValue or Zig.ForValue or Zig.InlineForValue or Zig.LabeledLoopExpr or Zig.OrElse or Zig.CatchOp or Zig.CatchCapture or Zig.OrElseArm or Zig.CatchArm or Zig.CatchCaptureArm or Zig.ReturnExpr or Zig.FbBreak or Zig.FbBreakLabel or Zig.FbBreakLabelValue or Zig.FbBreakValue or Zig.FbContinue or Zig.FbContinueLabel or Zig.FbContinueLabelValue:
                return LowerControlFlowExpr(expr);
            case Zig.BuiltinCall or Zig.AsmExpr:
                return LowerBuiltinExpr(expr);
            // A `.{…}` with no sink: a POSITIONAL list is an inferred tuple literal (`const t =
            // .{a, b};`); a NAMED list still needs a struct result type, so LowerStructInit errors
            // there as before (Milestone G routes both through the one method).
            case Zig.AnonStructInit:
            case Zig.AnonStructInitEmpty:
                return LowerStructInit(expr, null);

            // Typed struct literal `Type{ .field = … }` (Zig's CurlySuffixExpr). The struct type
            // is named explicitly, so — unlike `.{…}` — it needs no sink and is valid anywhere.
            case Zig.TypedStructInit t:       // CurlySuffix -> Type '{' FieldInits? '}'
                return LowerTypedStructInit(t.Arg0, Flatten(t.Arg2));
            // `struct { fn f(…) … }.f` in value position: the closure idiom's method as a function value.
            case Zig.StructMemberExpr sme:
            {
                var method = ReifyClosureExpr(expr, sme);
                return FunctionValue(method);
            }

            // call of a named function (bare-identifier callee).
            case Zig.CallArgs { Arg2: not null } c:   return Remember(expr, LowerCall(c.Arg0, c.Arg2));
            case Zig.CallArgs { Arg2: null } c: return Remember(expr, LowerCall(c.Arg0, null));

            default: throw new IrUnsupportedException("zig expression: " + (expr.Content?.GetType().Name ?? "null"));
        }
    }

    // The cap on a `**` repeat count / a folded literal element count — a guard so a pathological
    // `"x" ** 1_000_000_000` can't blow up the segment/element list (well beyond any real use).
    private const long MaxRepeat = 1 << 16;

    /// <summary>Lower a Zig comptime concat <c>a ++ b</c>. V1 folds the LITERAL case:
    /// <list type="bullet">
    /// <item>two STRING literals → a single string literal whose raw quoted segments are the operands'
    /// segments concatenated — exactly C's adjacent-string-literal concatenation, reusing the identical
    /// decode/encode path (<see cref="DotCC.EmitHelpers"/>), so escapes / UTF-8 / the trailing NUL are
    /// handled once and the bytes are identical;</item>
    /// <item>two TYPED ARRAY literals of the same element type (<c>[_]u8{1,2} ++ [_]u8{3}</c>) → one array
    /// literal over the merged positional elements, re-fed through the shared <see cref="BuildArrayInit"/>
    /// (so the result is byte-identical to writing the merged literal directly).</item>
    /// </list>
    /// A non-literal operand (a comptime const, <c>@typeName</c>, a sink-needing anon <c>.{…}</c>, or a
    /// mismatched element type) still needs the comptime aggregate engine (road-to-zig-std S5–S6) and is a
    /// loud cut.</summary>
    private CExpr LowerConcat(Item leftItem, Item rightItem)
    {
        // String fold — each operand resolved to a comptime STRING value (a literal, a `const` bound to
        // one, or a nested `++`/`**` fold), then segments concatenated.
        if (TryFoldStringConcat(leftItem, rightItem) is { } str) { return str; }
        // Array-shaped fold — each operand is a typed `[N]T{…}` literal, a `const` bound to one, or an
        // anon `.{…}` (element type BORROWED from the other, typed operand). The merged positional items
        // re-feed the one BuildArrayInit the plain `[_]T{…}` uses.
        var lIsArr = TryArrayOperand(leftItem, out var lElem, out var lItems);
        var rIsArr = TryArrayOperand(rightItem, out var rElem, out var rItems);
        if (lIsArr && rIsArr)
        {
            if ((lElem ?? rElem) is not { } known)
            {
                throw new IrUnsupportedException(
                    "zig `a ++ b`: both operands are untyped anon `.{…}` — the common element/tuple type needs the "
                    + "comptime aggregate engine (road-to-zig-std S5); give one operand an explicit `[_]T{…}` type");
            }
            var elem = CommonType(lElem ?? known, rElem ?? known) ?? throw new IrUnsupportedException(
                $"zig `a ++ b`: array element types differ ({lElem?.Describe()} vs {rElem?.Describe()})");
            var merged = new List<Item>(lItems.Count + rItems.Count);
            merged.AddRange(lItems);
            merged.AddRange(rItems);
            return BuildArrayInit(merged, new CType.Array(elem, null));   // inferred length = element count
        }
        // Two array VALUES of comptime-known length (std.unicode's `break :first a ++ b ++ c` over `@splat` locals, task
        // #82): a new array of both lengths, element by element.
        CType.Array? leftProbe = null, rightProbe = null;
        using (EnterThrowawayHoist())
        {
            try { leftProbe = ArrayOperand(leftItem).Type; rightProbe = ArrayOperand(rightItem).Type; }
            catch (IrUnsupportedException) { leftProbe = null; }
        }
        if (leftProbe is { Count: int ln } la && rightProbe is { Count: int rn } ra
            && CommonType(la.Element, ra.Element) is { } element && ln + rn <= MaxRepeat)
        {
            var left = ArrayOperand(leftItem).Value;
            var right = ArrayOperand(rightItem).Value;
            var joined = new CType.Array(element, ln + rn) { Sentinel = JoinedSentinel(la.Sentinel, ra.Sentinel) };
            return new StackArray(joined.FlatElement, Terminated(joined,
                ElementsOf("a ++ b", [left, right], ln * (int)RowFlatCount(la), rn * (int)RowFlatCount(ra)))) { Type = joined };
        }
        throw new IrUnsupportedException(
            "zig `a ++ b`: only string / array-literal concatenation (incl. a `const` bound to a comptime string/array, "
            + "and an anon `.{…}` borrowing a typed operand's element type) is lowered (road-to-zig-std S9/S5); an "
            + "`@typeName`-of-user-type or a non-literal operand needs the fuller comptime aggregate engine (S5–S6)");
    }

    /// <summary>An operand of <c>++</c> that is an array value, with its type; a slice cut to a known length (<c>s[i..][0..2].*</c>)
    /// is one too. The type is null for anything else.</summary>
    private (CExpr Value, CType.Array? Type) ArrayOperand(Item operand)
    {
        var value = LowerSpliced(operand, null);
        if (value is SliceNew { Len: var len, Type.Unqualified: CType.Slice { Element: var element } } && _ir.ConstEval(len) is { } known and >= 0 and <= MaxRepeat)
        {
            value = AtArray(value, new CType.Array(element.Unqualified, (int)known));
        }
        return (value, value.Type?.Unqualified as CType.Array);
    }

    /// <summary>Fold <c>a ++ b</c> when both operands are comptime STRING values (a string literal, a
    /// <c>const</c> bound to one, or a nested string <c>++</c>/<c>**</c>): concatenate the raw quoted
    /// segments (C adjacent-string-literal concatenation, reusing the shared encode path so escapes /
    /// UTF-8 / NUL are handled once). Returns null when either operand is not a comptime string: the
    /// caller then tries the array-literal fold or the loud cut.</summary>
    private CExpr? TryFoldStringConcat(Item leftItem, Item rightItem)
    {
        // Under a written `comptime` a call is an operand like any other (std's `comptime (a.slice() ++ name)`).
        var tier = WrittenComptime ? ComptimeTier.Lowering : ComptimeTier.Syntactic;
        if (AsBytes(TryEvalComptime(leftItem, tier)) is not { } left || AsBytes(TryEvalComptime(rightItem, tier)) is not { } right
            || AsLitStr(StringValue(left.Concat(right))) is not { } text)
        {
            return null;
        }
        return IsStringArrayOperand(leftItem, out var a) && IsStringArrayOperand(rightItem, out var b)
            ? StringArrayValue(text, JoinedSentinel(a, b)) : text;
    }

    /// <summary>Is an operand of <c>++</c> or <c>**</c> an array holding text (<c>"ab".*</c>), with <paramref name="sentinel"/>,
    /// and not a pointer to one, as a string literal is? zig gives a pointer when either operand is one (GH #480). The operands
    /// of a nested <c>++</c> or <c>**</c> answer for it: lowering it here would fold a chain again at each of its levels.</summary>
    private bool IsStringArrayOperand(Item operand, out CType.SliceSentinel? sentinel)
    {
        sentinel = null;
        switch (operand.Content)
        {
            case Zig.Grouped g:
                return IsStringArrayOperand(g.Arg1, out sentinel);
            case Zig.Repeat r:
                return IsStringArrayOperand(r.Arg0, out sentinel);
            case Zig.Concat c:
                if (!IsStringArrayOperand(c.Arg0, out var left) || !IsStringArrayOperand(c.Arg2, out var right)) { return false; }
                sentinel = JoinedSentinel(left, right);
                return true;
        }
        using var _ = EnterThrowawayHoist();
        CExpr value;
        try { value = LowerExpr(operand); }
        catch (IrUnsupportedException) { return false; }
        var array = _stringArrayConstants.Contains(value) ? StringArrayType(value)
            : IsStringLiteralValue(value) ? null : value.Type?.Unqualified as CType.Array;
        sentinel = array?.Sentinel;
        return array is not null;
    }

    /// <summary>The array that the literal <paramref name="text"/> points at, as <c>"abc".*</c> is, with <paramref name="sentinel"/>.
    /// Null when that is not the literal's NUL.</summary>
    private CExpr? StringArrayValue(LitStr text, CType.SliceSentinel? sentinel)
        => StringArrayType(text) is { } array && (sentinel is null || sentinel == array.Sentinel)
            ? new Unary(UnOp.Deref, text) { Type = array with { Sentinel = sentinel }, IsLValue = true } : null;

    /// <summary>Does the initializer of a constant spell an array holding text, not the pointer to one that a literal is:
    /// <c>"abc".*</c>, <c>s.*</c>, or the <c>++</c> or <c>**</c> of such arrays? The spelling alone answers, since nothing may
    /// be lowered where constants are recorded.</summary>
    private bool IsStringArray(Item value) => value.Content switch
    {
        Zig.Grouped g => IsStringArray(g.Arg1),
        Zig.Deref { Arg0.Content: Zig.StrLit or Zig.Ident } => true,
        Zig.Concat c => IsStringArray(c.Arg0) && IsStringArray(c.Arg2),
        Zig.Repeat r => IsStringArray(r.Arg0),
        Zig.Ident id => _comptimeValues.TryGetValue(Tok(id.Arg0), out var known) && _stringArrayConstants.Contains(known),
        _ => false,
    };

    /// <summary>Lower a Zig comptime repeat <c>a ** n</c> with a comptime-integer count. V1 folds the
    /// LITERAL case, symmetric with <see cref="LowerConcat"/>: a STRING literal repeats its raw segments
    /// (<c>"x" ** 3</c> → the pooled literal <c>"xxx"</c>); a TYPED ARRAY literal repeats its positional
    /// elements through the shared <see cref="BuildArrayInit"/>. <c>n == 0</c> is a loud cut for arrays (an
    /// empty array literal is unsupported) and yields the empty string literal for strings. A non-literal
    /// operand, a non-constant count, or a negative / oversized count is a loud cut (the general case needs
    /// the comptime aggregate engine, S5–S6).</summary>
    private CExpr LowerRepeat(Item leftItem, Item countItem)
    {
        // The count resolves to a comptime integer (a literal or a `const` bound to one).
        if (ComptimeFoldedLong(countItem) is not { } n || n < 0 || n > MaxRepeat)
        {
            throw new IrUnsupportedException(
                $"zig `a ** n`: the repeat count must be a comptime integer in [0, {MaxRepeat}]"
                + " (a non-constant count needs the comptime aggregate engine, S5–S6)");
        }
        // String fold — the operand resolved to a comptime string value, segments repeated.
        if (AsLitStr(TryEvalComptime(leftItem)) is LitStr ls)
        {
            var segs = new List<string>(ls.Segments.Count * (int)n);
            for (var i = 0; i < n; i++) { segs.AddRange(ls.Segments); }
            DotCC.EmitHelpers.EncodeStringLiteral(segs, out var byteLen);
            var repeated = new LitStr(segs) { Type = new CType.Array(CType.Char, byteLen) };
            return IsStringArrayOperand(leftItem, out var unit) && StringArrayValue(repeated, unit) is { } array ? array : repeated;
        }
        // Array-literal fold — a typed `[N]T{…}` or a `const` bound to one (an anon `.{…} ** n` has no
        // element type to borrow, so it stays a loud cut below).
        if (TryArrayOperand(leftItem, out var elem, out var items) && elem is not null)
        {
            var merged = new List<Item>(items.Count * (int)n);
            for (var i = 0; i < n; i++) { merged.AddRange(items); }
            return BuildArrayInit(merged, new CType.Array(elem, null));   // n == 0 → empty → BuildArrayInit loud-cuts
        }
        throw new IrUnsupportedException(
            "zig `a ** n`: only string / typed-array-literal repeat (incl. a `const` bound to a comptime string/array) "
            + "is lowered (road-to-zig-std S9); an untyped anon `.{…}` operand or a non-literal operand needs the fuller "
            + "comptime aggregate engine (S5–S6)");
    }

    /// <summary><c>a or b</c> / <c>a and b</c> whose LEFT side is a settled comptime question: zig never analyses the
    /// right side when the left decides the result (std.math.cast's <c>(is_comptime or maxInt(@TypeOf(x)) &gt; …)</c>,
    /// where <c>maxInt(comptime_int)</c> would not compile), so it is not lowered at all. Otherwise the ordinary
    /// runtime operator.</summary>
    private CExpr ShortCircuit(BinOp op, Item left, Item right)
    {
        var answered = TryFoldComptimeCondition(left);
        if (answered is { } settled && settled == (op == BinOp.LogOr))
        {
            return new LitBool(settled) { Type = CType.Bool };
        }
        // Under a written `comptime` the left side has a value whatever it is made of. Where it does not decide, the whole is
        // the right side.
        CExpr? lowered = null;
        if (WrittenComptime)
        {
            if (answered is not null) { return LowerExpr(right); }
            lowered = LowerExpr(left);
            if (KnownUnderComptime(lowered) is LitBool { Value: var known })
            {
                return known == (op == BinOp.LogOr) ? new LitBool(known) { Type = CType.Bool } : LowerExpr(right);
            }
        }
        // A left side that is always false (`and`) or always true (`or`) though not wholly comptime-known, because a
        // conjunct of it settles the value while another is a runtime call (std.mem's `use_vectors and !inValgrind() and …
        // and (@typeInfo(T) == .int or …) and isPowerOfTwo(@bitSizeOf(T))` over a struct T, task #108): the right side
        // never runs, so the value is the left side's, its runtime parts still evaluated.
        if (SettlesShortCircuit(left, op == BinOp.LogOr))
        {
            return lowered ?? LowerExpr(left);
        }
        return Bin(op, left, right, lowered);
    }

    /// <summary>True when <paramref name="e"/> always evaluates to <paramref name="value"/>: it folds to it at compile time,
    /// or it is an <c>and</c> (for false) / <c>or</c> (for true) chain one of whose operands does.</summary>
    private bool SettlesShortCircuit(Item e, bool value)
    {
        while (e.Content is Zig.Grouped g) { e = g.Arg1; }
        if (TryFoldComptimeCondition(e) is { } folded) { return folded == value; }
        // A comptime call (`std.math.isPowerOfTwo(@bitSizeOf(T))`) settles through the interpreter; its lowering is discarded.
        if (e.Content is Zig.CallArgs)
        {
            CExpr call;
            using (EnterThrowawayHoist()) { call = LowerExpr(e); }
            if (Foresee(call) is IrModule.CtBool { Value: var called }) { return called == value; }
            return false;
        }
        return (value ? e.Content as Zig.BoolOr is { } o ? (o.Arg0, o.Arg2) : ((Item, Item)?)null
                      : e.Content as Zig.BoolAnd is { } a ? (a.Arg0, a.Arg2) : null) is var (l, r)
            && (SettlesShortCircuit(l, value) || SettlesShortCircuit(r, value));
    }

    /// <summary>The comptime string a field path rooted at a comptime aggregate holds, spliced to a string literal;
    /// null when the root is not one (checked before anything lowers, so this stays cheap and side-effect free
    /// for every other field) or the value is not a byte slice.</summary>
    private LitStr? TryComptimeAggregateString(Item expr)
    {
        var root = expr;
        while (root.Content is Zig.Field or Zig.Grouped)
        {
            root = root.Content is Zig.Field rf ? rf.Arg0 : ((Zig.Grouped)root.Content).Arg1;
        }
        if (root.Content is not Zig.Ident rid || _symbols.Resolve(Tok(rid.Arg0)) is not { } rootSym
            || !_ir.ComptimeGlobals.ContainsKey(rootSym))
        {
            return null;
        }
        CExpr lowered;
        using (EnterThrowawayHoist()) { lowered = LowerExpr(expr); }
        return AsLitStr(_ir.EvalComptimeValue(lowered));
    }

    /// <summary>Each <c>comptime var</c> holding a comptime STRING (std.Io.Writer.print's
    /// <c>comptime var literal: []const u8 = "";</c>), by symbol → its current value, updated by assignments
    /// at lowering time (<see cref="TryAssignComptimeVar"/>) and substituted where it is read.</summary>
    private readonly Dictionary<Symbol, LitStr> _comptimeStringVars = new();

    private LitStr? TryComptimeByteList(Item fieldInits)
    {
        var bytes = new List<int>();
        foreach (var element in Flatten(fieldInits))
        {
            if (element.Content is not Zig.FieldInitPositional pos) { return null; }
            CExpr lowered;
            using (EnterThrowawayHoist())
            {
                try { lowered = LowerExpr(pos.Arg0); }
                catch (IrUnsupportedException) { return null; }
            }
            var value = ComptimeLong(lowered);
            if (value is not { } b || b is < 0 or > 255) { return null; }
            bytes.Add((int)b);
        }
        return bytes.Count > 0 ? ComptimeStringFromBytes(bytes) : null;
    }

    private static LitStr ComptimeStringFromBytes(IEnumerable<int> bytes)
    {
        // Printable ASCII is spelled as itself (an emitted program reads "foobar"); any other byte is a hex escape, and a
        // raw character after one starts a new quoted segment, since a hex escape would swallow a following hex digit.
        var segs = new List<string>();
        var sb = new System.Text.StringBuilder("\"");
        var afterEscape = false;
        foreach (var b in bytes)
        {
            if (b is >= 0x20 and <= 0x7E && b != '"' && b != '\\')
            {
                if (afterEscape)
                {
                    segs.Add(sb.Append('"').ToString());
                    sb.Clear().Append('"');
                    afterEscape = false;
                }
                sb.Append((char)b);
            }
            else
            {
                sb.Append("\\x").Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                afterEscape = true;
            }
        }
        segs.Add(sb.Append('"').ToString());
        DotCC.EmitHelpers.EncodeStringLiteral(segs, out var byteLen);
        return new LitStr(segs) { Type = new CType.Array(CType.Char, byteLen) };
    }

    /// <summary>Evaluate <c>@typeName(T)</c> to a comptime string value, or null if it is not that
    /// builtin or the type is not spellable (see <see cref="ZigTypeSpelling"/>). Non-throwing — the
    /// comptime-value path (<see cref="EvalComptimeValue"/>) needs a null-return, not the loud cut
    /// <see cref="LowerBuiltinCall"/> raises, so an unspellable operand falls through to the loud cut
    /// there or the caller's own.</summary>
    private LitStr? TryEvalTypeNameBuiltin(Zig.BuiltinCall b)
    {
        if (Tok(b.Arg0) != "@typeName") { return null; }
        var args = Flatten(b.Arg2);
        return args.Count == 1 && ZigTypeSpelling(args[0]) is { } spelling ? ZigStringLiteral(spelling) : null;
    }

    /// <summary>Recognize an ARRAY-SHAPED operand of a comptime <c>++</c>/<c>**</c> fold and yield its
    /// <paramref name="element"/> type + RAW positional element items (re-lowered by
    /// <see cref="BuildArrayInit"/> at the merged extent). Three forms:
    /// <list type="bullet">
    /// <item>a DIRECT typed array literal <c>[N]T{…}</c> / <c>[_]T{…}</c> — <paramref name="element"/> is
    /// its element type;</item>
    /// <item>a bare name bound to an array-literal <c>const</c> (<see cref="_comptimeArrayConsts"/>) —
    /// same, lowering the recorded element-type item now (body-lowering time, safe);</item>
    /// <item>an anon <c>.{…}</c> — items only, with <paramref name="element"/> <c>null</c> (the type is
    /// BORROWED from the other, typed operand by the caller; two untyped anons are a loud cut).</item>
    /// </list>
    /// Also unwraps a <c>(grouped)</c> operand. Returns false for any non-array operand (a string
    /// literal, a non-literal expression) — those take the string path or the loud cut.</summary>
    private bool TryArrayOperand(Item item, out CType? element, out IReadOnlyList<Item> posItems)
    {
        // `(expr)` — unwrap so a parenthesized array operand composes.
        if (item.Content is Zig.Grouped g) { return TryArrayOperand(g.Arg1, out element, out posItems); }
        // A DIRECT typed array literal `[N]T{…}` / `[_]T{…}`.
        if (item.Content is Zig.TypedStructInit { Arg0.Content: Zig.TyArray ta } tsi)
        {
            element = LowerDataType(ta.Arg3);
            posItems = Flatten(tsi.Arg2);
            return true;
        }
        // A `const` bound to an array literal (road-to-zig-std S5) — the raw items were recorded WITHOUT
        // lowering; lower the element TYPE now (body-lowering time, safe) and re-feed BuildArrayInit.
        if (item.Content is Zig.Ident id && _comptimeArrayConsts.TryGetValue(Tok(id.Arg0), out var rec))
        {
            element = LowerDataType(rec.ElemTypeItem);
            posItems = rec.Items;
            return true;
        }
        // An anon `.{…}` — the element type is inferred from the OTHER operand (null here); the items
        // lower at that borrowed element type via BuildArrayInit. (A named `.field =` element is rejected
        // there — an array literal is all-positional.)
        if (item.Content is Zig.AnonStructInit anon)
        {
            element = null;
            posItems = Flatten(anon.Arg2);
            return true;
        }
        element = null;
        posItems = [];
        return false;
    }

    /// <summary>Lower a call. A bare identifier bound to a named function (free function or
    /// <c>extern</c>/libc) → <see cref="BuildCall"/>; a <c>base.name(args)</c> field callee →
    /// <see cref="LowerMethodCall"/> (a UFCS instance method, a static/associated function or a field
    /// holding a function pointer). Any other callee is an expression, called through the function
    /// pointer it gives (<see cref="CallThrough"/>).</summary>
    private CExpr LowerCall(Item calleeItem, Item? argListItem)
        => LowerCallItems(calleeItem, argListItem is null ? new List<Item>() : Flatten(argListItem));

    /// <summary>A bare name inside a container (a const's RHS re-lower or a method body) that names a SIBLING const or
    /// container <c>var</c>, of this container or an enclosing one (zig's lexical scoping), or null. An untyped const takes
    /// <paramref name="useSink"/>, its reader's result type (std.bit_set's <c>masks: [*]MaskInt = empty_masks_ptr</c>
    /// with <c>const empty_masks_ptr = empty_masks_data[1..2];</c>, task #130); a container var is its mangled global.</summary>
    private CExpr? TryLowerSiblingMember(string name, CType? useSink)
    {
        for (var cc = _currentConstContainer ?? _currentContainer; cc is not null; cc = _containerParents.GetValueOrDefault(cc))
        {
            if (_containerConsts.TryGetValue(cc, out var sibs) && sibs.TryGetValue(name, out var sib))
            {
                return LowerContainerConst(cc, name, sib.typeItem, sib.rhs, useSink);
            }
            if (EnsureContainerVar(cc, name) is { } sibVar)
            {
                return new VarRef(sibVar) { Type = sibVar.Type, IsLValue = true };
            }
        }
        return null;
    }

    /// <summary>True for <c>void</c> and for void as data (the runtime <c>Unit</c>, task #114).</summary>
    private static bool IsVoidValueType(CType? t) => t?.Unqualified is CType.VoidType or CType.Named { Name: RuntimeTypeNames.Unit };

    /// <summary><c>try e</c> over the already-lowered operand <paramref name="inner"/>: unwrap the error union's payload, or
    /// propagate its error by throwing ZigErrorReturn (caught at the enclosing <c>!T</c> function's emitted try/catch, the
    /// backend's Func wrap). Shared by the sink-free path and a <c>try</c> whose operand needs the result type (task #130).</summary>
    private static CExpr LowerTry(CExpr inner)
    {
        if (inner.Type.Unqualified is not CType.ErrorUnion eu)
        {
            throw new IrUnsupportedException("zig `try` requires an error-union operand");
        }
        // The success of a `comptime` call is known, and so is what `try` takes out of it (GH #601).
        if (inner is ComptimeFold { Resolved: ErrUnionOk known } fold)
        {
            return new ComptimeFold(new ZigTry(fold.Inner) { Type = eu.Payload }) { Type = eu.Payload, Resolved = known.Payload ?? new DefaultLit { Type = CType.Void } };
        }
        return new ZigTry(inner) { Type = eu.Payload };
    }

    /// <summary>A <c>try</c> that the program has written (<see cref="LowerTry"/>). The error it propagates leaves the
    /// function, so zig asks that the function's set holds each one. An inferred set and a test block's take all.</summary>
    private CExpr LowerWrittenTry(CExpr inner)
    {
        var tried = LowerTry(inner);
        if (_currentFnRet is CType.ErrorUnion place && inner.Type.Unqualified is CType.ErrorUnion { Set: var set } && !set.GoesInto(place.Set))
        {
            throw new CompileException(Expected(place, ZigSetName(set)));
        }
        return tried;
    }

    /// <summary>The body of <see cref="LowerCall"/> over already-split argument items, so a call spelled
    /// another way (<c>@call(modifier, f, .{ a, b })</c>) lowers exactly as <c>f(a, b)</c>.</summary>
    private CExpr LowerCallItems(Item calleeItem, List<Item> argItems)
    {

        calleeItem = CalleeItem(calleeItem);
        // `base.method(args)` — a method (UFCS) or associated-function call.
        if (calleeItem.Content is Zig.Field fld)
        {
            return LowerMethodCall(fld, argItems);
        }

        // `.name(args)` reaching here had no container-typed result location (LowerExprSink takes the
        // decl literal when it does) — zig rejects it the same way, for want of a type to look `name` up in.
        if (calleeItem.Content is Zig.EnumLit declLit)
        {
            throw new IrUnsupportedException(
                $"decl literal `.{Tok(declLit.Arg1)}(…)` needs a struct/union result type to resolve against "
                + "(a typed `const`/`var`, a typed parameter, a `return` of a typed function)");
        }
        // Inside std's own mem.zig a bare `asBytes(...)` / `sliceAsBytes(...)` (std.mem.indexOf's `sliceAsBytes(haystack)`)
        // is the curated lowering too, as `std.mem.asBytes(...)` from any other module is: the rows flagged BareInStdMem.
        if (calleeItem.Content is Zig.Ident { Arg0: var curatedTok }
            && ZigCuratedStd.FindFunction("std.mem", Tok(curatedTok)) is { BareInStdMem: true } bareRow
            && IsStdModule("mem.zig"))
        {
            return LowerCuratedStdFn(bareRow, argItems);
        }
        if (calleeItem.Content is not Zig.Ident id)
        {
            // `a[1]()`, `get()()`, `pf.*()`, `(if (c) &f else &g)()`: zig evaluates the callee first, once.
            return CallThrough(LowerExpr(calleeItem), argItems, "call through a fn-pointer expression");
        }
        var name = Tok(id.Arg0);
        var sym = _symbols.Resolve(name);
        // In a lazy module, a bare call to a not-yet-lowered SIBLING declares it on demand (its body is
        // enqueued for the top-level drain), so `isPrint` can call `isAscii`/`isControl` (road-to-zig-std S2).
        if (sym is null && _lazy) { sym = EnsureDeclLowered(name); }
        // The root unit's own function named while its containers register (task #123: `b = maxOf(u16)`).
        if (sym is null && _registeringRootContainers) { sym = DeclareRootFnEarly(name); }
        // A re-export alias (`pub const indexOfScalar = findScalar;`, `const f = util.f;`): call the
        // declaration it names, in its own module when that is another one.
        if (sym is null && ResolveExportedDecl(name, raiseIfSkipped: true) is { } aliased)
        {
            if (aliased.Owner != this) { return CallExportedDecl(aliased.Owner, aliased.Sym, argItems); }
            sym = aliased.Sym;
        }
        // A local comptime alias of a function (`const add = switch (sign) { .pos => math.add, … };`).
        if (sym is null && _fnAliases.TryGetValue(name, out var fnAlias))
        {
            return CallExportedDecl(fnAlias.Owner, fnAlias.Sym, argItems);
        }
        // A bare call to a function of the container in scope or one enclosing it (`self.* = init(allocator);`
        // inside AlignedManaged): zig resolves a container's declarations lexically, as `Self.init(…)`.
        if (sym is null)
        {
            for (var c = _currentContainer; c is not null; c = _containerParents.GetValueOrDefault(c))
            {
                if (EnsureMethodDeclared(c, name) is { } sibling) { return CallStaticMethod(sibling, argItems); }
            }
        }
        // A top-level const naming a container's function (`pub const featureSet =
        // CpuFeature.FeatureSetFns(Feature).featureSet;` in std/Target/x86.zig): the call is that method call.
        if (sym is null && ResolveMethodAlias(name) is { } aliasedMethod)
        {
            return CallStaticMethod(aliasedMethod, argItems);
        }
        if (sym is null) { throw new IrUnsupportedException($"call to unresolved name '{name}'"); }
        // A type-returning generic (wall-plan W4) is a COMPTIME type constructor — calling it in value
        // position is meaningless; it must appear in a TYPE position (a type annotation / alias / typed
        // literal), where LowerType reifies it. Reject a value-position call clearly.
        if (_typeReturningGenerics.ContainsKey(sym))
        {
            throw new IrUnsupportedException(
                $"'{name}' is a type-returning generic — use it in a TYPE position (`const x: {name}(…) = …` / "
                + $"`{name}(…){{…}}`), not as a value");
        }
        // A real (named) function → a direct, by-name call. A GENERIC (comptime-param template,
        // wall-plan W3a) instead instantiates a specialized body per resolved comptime-argument tuple
        // and calls the mangled instance.
        if (sym.Kind is SymKind.Func && sym.Type.Unqualified is CType.Func)
        {
            if (_genericFns.TryGetValue(sym, out var generic)) { return InstantiateGeneric(sym, generic, argItems); }
            return BuildCall(sym, argItems, receiver: null);
        }
        // A fn-pointer VALUE — a `delegate*` local / parameter typed `CType.Func` (Milestone W,
        // part 1a) → an INDIRECT call through the variable. Renders as `op(args)` over the (renamed-safe) VarRef.
        if (sym.Kind is SymKind.Var or SymKind.Param || sym.Type.Unqualified is CType.Func)
        {
            return CallThrough(new VarRef(sym) { Type = sym.Type, IsLValue = sym.Kind is SymKind.Var or SymKind.Param }, argItems,
                $"call through fn-pointer '{name}'");
        }
        throw new IrUnsupportedException($"'{name}' is not callable (expected a function or a fn-pointer value)");
    }

    /// <summary>The item a call names, without the parentheses around it, which change nothing: <c>(three)()</c> is
    /// <c>three()</c> and <c>(s.g)()</c> is <c>s.g()</c>. <c>&amp;</c> before the name of a function itself changes
    /// nothing either, so <c>(&amp;three)()</c> is the direct call too. <c>&amp;</c> before a variable stays: that is a
    /// pointer to the place, which is no function.</summary>
    private Item CalleeItem(Item item)
    {
        while (item.Content is Zig.Grouped grouped) { item = grouped.Arg1; }
        if (item.Content is Zig.PreAddrOf address)
        {
            var named = address.Arg1;
            while (named.Content is Zig.Grouped inner) { named = inner.Arg1; }
            if (named.Content is Zig.Ident id && _symbols.Resolve(Tok(id.Arg0)) is null or { Kind: SymKind.Func }) { return named; }
        }
        return item;
    }

    /// <summary>Build an IR <see cref="Call"/> to a resolved function symbol, optionally with a
    /// synthesized leading <paramref name="receiver"/> argument (an instance method's <c>self</c>).
    /// Carries the callee's parameter types (so the backend coerces each argument as C does at a
    /// call) and the symbol (so it emits the legalized target name); an <c>extern</c>/libc symbol
    /// (<see cref="Symbol.FromSystemHeader"/>) drops the symbol so the call binds to dotcc's
    /// <c>Libc</c> runtime by bare name. Each fixed argument's parameter type is its sink (Zig
    /// result-locates call arguments), accounting for the receiver's parameter slot.</summary>
    /// <summary>True for a void-typed argument the C# backend may erase without losing anything: the
    /// void value itself, or a read of a void symbol. zig's <c>void</c> has no runtime representation, so
    /// the backend drops void parameters and their arguments; a SIDE-EFFECTING void argument
    /// (<c>f(g())</c> with <c>g</c> returning void) would lose its call that way, so it is rejected.</summary>
    /// <summary>Is every operand of an <c>asm</c> input list a plain name (<c>[x] "r" (x)</c>)? Such an input has nothing to
    /// evaluate, so an empty barrier over it lowers to nothing (task #174).</summary>
    private static bool AsmInputsArePlainNames(Item items) => items.Content switch
    {
        Zig.AsmItemsNone => true,
        Zig.AsmItemsOne one => one.Arg0.Content is Zig.AsmItemExpr { Arg5.Content: Zig.Ident },
        Zig.AsmItemsCons cons => cons.Arg0.Content is Zig.AsmItemExpr { Arg5.Content: Zig.Ident } && AsmInputsArePlainNames(cons.Arg2),
        _ => false,
    };

    private static bool IsErasableVoid(CExpr e) => e is DefaultLit or VarRef || e is Paren p && IsErasableVoid(p.Inner)
        // A `void` FIELD read (std.sort's `lessThanFn(ctx.sub_ctx, …)` with `context: void`) has no effect either.
        // The path to it may index or go through a pointer (`l[i].b`, `p.*.b`), which has none either.
        || e is Member { Base: var fieldBase } && IsPureReread(fieldBase);

    /// <summary>An open-ended slice <c>a[lo..]</c>. Over a slice or an array (or a pointer to one) it is the sub-slice to the
    /// end. Over a MANY-item pointer (<c>[*]T</c> / <c>[*c]T</c>), which has no length, zig's result is the pointer advanced
    /// by <c>lo</c>, still a many-item pointer (std.crypto.blake3's <c>block[j * 4 ..][0..4]</c> over <c>inputs[i] + offset</c>,
    /// task #140). A single-item <c>*T</c> is refused, as zig refuses it.</summary>
    private CExpr LowerOpenSlice(Item baseItem, Item loItem)
    {
        var baseExpr = LowerConstPlace(baseItem) ?? LowerExpr(baseItem);
        var lo = LowerUsizeOperand(loItem);
        CExpr? end = null;
        baseExpr = ReadAfter(baseExpr, ref lo, ref end);
        if (baseExpr.Type.Unqualified is CType.Pointer { Pointee.Unqualified: not CType.Array } manyPtr)
        {
            if (PointerSizeOfValue(baseItem) == "one")
            {
                throw new IrUnsupportedException("zig: slice of single-item pointer must be bounded (`p[lo..]` needs a many-item pointer, a slice, or an array)");
            }
            return new Binary(BinOp.Add, baseExpr, lo) { Type = manyPtr };
        }
        return BuildSlice(baseExpr, lo, null);
    }

    /// <summary>An index or slice bound (<c>a[i]</c>, <c>a[lo..hi]</c>): zig gives it a <c>usize</c> result location, so a
    /// result-located cast (<c>inp[0..@intCast(subtree_len)]</c> in std.crypto.blake3, task #140; std.base64's
    /// <c>alphabet_chars[@truncate(bits &gt;&gt; 18 &amp; 0x3f)]</c>) lowers at that sink. Any other operand lowers as before, so
    /// its emitted shape does not change.</summary>
    private CExpr LowerUsizeOperand(Item operand) =>
        operand.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var bt } && Tok(bt) is "@intCast" or "@truncate" or "@bitCast" or "@enumFromInt" or "@intFromFloat"
            ? LowerExprSink(operand, CType.ULong)
            : LowerExpr(operand);

    /// <summary>A variable, or a field path off one: reading it has no side effect.</summary>
    private static bool IsPurePath(CExpr e) => e switch
    {
        VarRef => true,
        Paren p => IsPurePath(p.Inner),
        Member m => IsPurePath(m.Base),
        _ => false,
    };

    /// <summary>A call through the function pointer that <paramref name="held"/> gives, whatever expression it was
    /// lowered from (GH #487, #517). zig reads it before it evaluates the arguments, each of which takes the type of its
    /// parameter.</summary>
    /// <param name="held">The lowered callee. Its type has to be a function pointer.</param>
    /// <param name="argItems">The arguments as written.</param>
    /// <param name="what">How the message about a wrong number of arguments names the call.</param>
    private CExpr CallThrough(CExpr held, IReadOnlyList<Item> argItems, string what)
    {
        if (held.Type.Unqualified is not CType.Func signature)
        {
            throw new CompileException($"zig: type '{ZigName(held.Type)}' not a function");
        }
        if (argItems.Count != signature.Params.Count)
        {
            throw new IrUnsupportedException($"{what}: expected {signature.Params.Count} argument(s), got {argItems.Count}");
        }
        _hoist?.Evaluate(held);
        var args = new List<CExpr>(argItems.Count);
        for (var i = 0; i < argItems.Count; i++) { args.Add(LowerExprSink(argItems[i], signature.Params[i])); }
        CopyBeforeLater(what, args, i => signature.Params[i].Unqualified is CType.Array);
        return new IndirectCall(held, args) { Type = signature.Return };
    }

    /// <param name="read">The arguments of a generic call that were lowered to select <paramref name="sym"/>
    /// (<see cref="ResolvedCall"/>).</param>
    private CExpr BuildCall(Symbol sym, IReadOnlyList<Item> argItems, CExpr? receiver, IReadOnlyDictionary<Item, ReadArgument>? read = null)
    {
        RecordRuntimeCall(sym);
        var fn = (CType.Func)sym.Type.Unqualified;
        var args = new List<CExpr>(argItems.Count + 1);
        var paramOffset = 0;
        if (receiver is not null) { args.Add(receiver); paramOffset = 1; }

        // Each fixed argument's parameter type is its sink (Zig result-locates a call argument),
        // so `f(.member)` / `f(.{…})` resolve against the parameter. The receiver, if any, has
        // already consumed parameter slot 0. A variadic tail argument has no fixed parameter
        // type → no sink (plain LowerExpr).
        for (var i = 0; i < argItems.Count; i++)
        {
            var pIndex = i + paramOffset;
            var paramSink = pIndex < fn.Params.Count ? fn.Params[pIndex] : null;
            var arg = LowerArgument(argItems[i], paramSink, read);
            // `utf8Decode2(bytes[0..2].*)` (std.unicode): the comptime-length slice stands for its array copy (see the
            // `.*` lowering), and an array parameter is its element pointer, so the slice passes its `.Ptr`. A
            // parameter is immutable in zig, so no copy is observable.
            if (paramSink?.Unqualified is CType.Array { Element: var arrayParamElem } && arg.Type.Unqualified is CType.Slice
                && argItems[i].Content is Zig.Deref)
            {
                arg = new Member(arg, "Ptr", false) { Type = new CType.Pointer(arrayParamElem) };
            }
            // An aggregate VALUE (a slice, an array, a tuple) never coerces to a scalar parameter in zig ("expected type
            // 'u8', found '[]const [:0]const u8'"); passing one on would only make C# reject the emitted call.
            if (paramSink?.Unqualified is CType.Prim && arg.Type.Unqualified is CType.Slice or CType.Array or CType.Tuple)
            {
                throw new IrUnsupportedException(
                    $"call to '{sym.Name}': expected type {paramSink.Describe()}, found {arg.Type.Describe()}");
            }
            if (paramSink?.Unqualified is CType.VoidType && !IsErasableVoid(arg))
            {
                throw new IrUnsupportedException(
                    $"call to '{sym.Name}': a side-effecting argument to a `void` parameter is not supported yet "
                    + "(void has no runtime value, so the argument is erased); evaluate it as its own statement first");
            }
            args.Add(arg);
        }

        CopyBeforeLater($"call to '{sym.Name}'", args, i => i < fn.Params.Count && fn.Params[i].Unqualified is CType.Array);

        // A variadic callee (printf) needs AT LEAST the fixed params; the rest are the variadic
        // tail. A fixed-arity callee needs an exact match.
        var arityOk = fn.Variadic ? args.Count >= fn.Params.Count : args.Count == fn.Params.Count;
        if (!arityOk)
        {
            throw new IrUnsupportedException(
                $"call to '{sym.Name}': expected {(fn.Variadic ? "at least " : "")}{fn.Params.Count} argument(s), got {args.Count}");
        }
        // Zig parity (the differential oracle caught dotcc being too lenient here): an untyped
        // comptime numeric literal has no fixed-size ABI type, so Zig forbids passing it to a
        // C-variadic — `printf("%d", 42)` is an error, `@as(c_int, 42)` is required. The variadic
        // tail begins at argItems index `fn.Params.Count - paramOffset`. (Methods are never
        // variadic, so paramOffset is 0 whenever this branch runs.)
        if (fn.Variadic)
        {
            for (var k = fn.Params.Count - paramOffset; k < argItems.Count; k++)
            {
                if (IsComptimeUntypedNumeric(argItems[k]))
                {
                    _ir.Diagnostics.Add(new Diagnostic(Severity.Error,
                        "integer and float literals passed to variadic function must be casted to a fixed-size number type",
                        SrcPos.From(argItems[k])));
                }
            }
        }

        // An extern/libc function (FromSystemHeader) renders by its bare name — no CalleeSym —
        // so it binds to dotcc's Libc runtime (and printf/scanf hit the fluent builder), exactly
        // as a C program's libc call does. A user Zig function (or method) carries its symbol so
        // the (possibly legalized / mangled) target name is used.
        var calleeSym = sym.FromSystemHeader ? null : sym;
        if (sym.FromSystemHeader)
        {
            for (var i = 0; i < args.Count; i++) { args[i] = WithoutCdeclThunk(args[i]); }
            _ir.UnresolvedNames.Add(sym.TargetName);
        }
        return new Call(sym.Name, args, fn.Params, calleeSym) { Type = fn.Return };
    }

    /// <summary>Lower a <c>base.name(args)</c> call. Two shapes: (A) a STATIC / associated call
    /// <c>Type.func(args)</c> — the base is a bare identifier naming a registered struct (and is
    /// NOT a variable in scope) — every argument is explicit, no receiver; (B) an INSTANCE call
    /// <c>expr.method(args)</c> — the base value is the receiver, adjusted (Zig UFCS auto-ref/
    /// deref) to the method's declared first-parameter form. Both rewrite to the mangled free
    /// function <c>TypeName_method</c> recorded in <see cref="_methods"/>.</summary>
    /// <summary>Call a function that <paramref name="owner"/> declares, from this module: a GENERIC
    /// export (a <c>comptime</c> / <c>anytype</c> parameter, <c>std.fmt.bufPrint</c>) instantiates in its
    /// OWN module with the arguments read here (road-to-zig-std G3), since calling the template symbol
    /// directly would bind its empty placeholder signature; anything else is a direct call.</summary>
    private CExpr CallExportedDecl(ZigLowering owner, Symbol sym, IReadOnlyList<Item> argItems)
        => owner.TryResolveExportedGenericInstance(sym, argItems, caller: this) is { } inst
            ? FoldIfComptimeOnly(owner, inst.Instance, BuildCall(inst.Instance, inst.RuntimeArgs, receiver: null, inst.Read))
            : BuildCall(sym, argItems, receiver: null);

    /// <summary>The function a container CONST names (<c>pub const hash = getAutoHashFn(K, @This());</c> in
    /// hash_map's AutoContext, the closure idiom's function value), or null when <paramref name="container"/>
    /// declares no such const or it is not a comptime function value. Resolved by the module holding the
    /// const, in the container's scope with its comptime seeds live, and memoized.</summary>
    private Symbol? ContainerFnConst(string container, string name)
    {
        var owner = _shared.ContainerConstOwners.TryGetValue(container, out var o) ? o : this;
        return owner.OwnContainerFnConst(container, name);
    }

    /// <summary>The owner-side half of <see cref="ContainerFnConst"/>.</summary>
    private Symbol? OwnContainerFnConst(string container, string name)
    {
        if (_containerFnConsts.TryGetValue((container, name), out var known)) { return known; }
        if (!_containerConsts.TryGetValue(container, out var consts) || !consts.TryGetValue(name, out var entry)
            || entry.typeItem is not null)
        {
            return null;
        }
        using var seeds = EnterMemberScope(container);
        using var scope = EnterContainer(container);
        var fn = TryResolveComptimeFnValue(entry.rhs, this)?.Fn;
        _containerFnConsts[(container, name)] = fn;
        return fn;
    }

    /// <summary>Memo of <see cref="OwnContainerFnConst"/>: (container, const) → the function it names, or null.</summary>
    private readonly Dictionary<(string Container, string Name), Symbol?> _containerFnConsts = new();

    /// <summary>The function a top-level const aliases, when it names a container's function through a type
    /// (<c>pub const featureSet = CpuFeature.FeatureSetFns(Feature).featureSet;</c> in std/Target/x86.zig), resolved
    /// in this module (the type call reifies here); null for any other const.</summary>
    internal Symbol? ResolveMethodAlias(string name)
    {
        if (!_topLevelConstRhs.TryGetValue(name, out var rhs) || rhs.Content is not Zig.Field f) { return null; }
        CType? owner = f.Arg0.Content switch
        {
            Zig.CallArgs => TryEvalTypeReturningCall(f.Arg0, out var called) ? called : null,
            Zig.Ident id => TryLookupContainerType(Tok(id.Arg0), out var named) ? named : null,
            Zig.Field => TryResolveQualifiedNestedType(f.Arg0),
            _ => null,
        };
        return owner is not null && ContainerTypeName(owner) is { } container
            ? EnsureMethodDeclared(container, Tok(f.Arg2)) ?? ContainerFnConst(container, Tok(f.Arg2))
            : null;
    }

    /// <summary>Call the function <paramref name="name"/> of <paramref name="container"/> through its type, however the
    /// call spells that type (<c>Self.init(…)</c>, <c>Outer.Inner.init(…)</c>, <c>Map(K, V).init(…)</c>, or a decl literal
    /// <c>.init(…)</c> at a sink of it). It is a method, a const naming a function, or a generic top-level function of a
    /// file-as-struct module. Null when the container has none of that name, so the caller reports it.</summary>
    private CExpr? TryCallContainerFn(string container, string name, IReadOnlyList<Item> argItems)
    {
        if (_shared.FileStructOwners.TryGetValue(container, out var fileOwner) && fileOwner.FileStructGenericTemplate(name) is { } template)
        {
            return CallExportedDecl(fileOwner, template, argItems);
        }
        return (EnsureMethodDeclared(container, name) ?? ContainerFnConst(container, name)) is { } fn
            ? CallStaticMethod(fn, argItems)
            : null;
    }

    /// <summary>Call a container function through its type (<c>Self.init(…)</c>, <c>Map(K, V).init(…)</c>): a
    /// direct call, or, for a GENERIC method, an instantiation in the module that owns it.</summary>
    private CExpr CallStaticMethod(Symbol method, IReadOnlyList<Item> argItems)
    {
        if (_shared.GenericMethodOwners.TryGetValue(method, out var owner) && owner._genericFns.TryGetValue(method, out var g))
        {
            var (instance, runtimeArgs, read) = owner.ResolveGenericInstance(method, g, argItems, argScope: this);
            return FoldIfComptimeOnly(owner, instance, BuildCall(instance, runtimeArgs, receiver: null, read));
        }
        return BuildCall(method, argItems, receiver: null);
    }

    private CExpr LowerMethodCall(Zig.Field fld, IReadOnlyList<Item> argItems)
    {
        var methodName = Tok(fld.Arg2);

        // --- curated std namespace functions (std.mem.*, std.fmt.comptimePrint, std.debug.print, std.testing.*) ---
        // Routed before the generic dispatch through the ZigCuratedStd registry, which models no `std` in general, only
        // the rows. An unmodeled member is a clear, specific error without a std tree; with one (DOTCC_ZIG_LIB_DIR) it
        // navigates to real source. `comptimePrint` is formatted while lowering (task #128), as zig types its result by
        // running the formatter at compile time.
        if (TryLowerCuratedStdCall(fld.Arg0, methodName, argItems) is { } curatedCall)
        {
            return curatedCall;
        }

        // --- a call navigated to an @import'ed module: `util.func(args)` / `std.ascii.isDigit(args)` ---
        // AFTER the curated std.* fast-paths (so std.mem/debug/testing keep their curated lowering),
        // resolve the receiver as a module path — a relative import, or the real `std` root and its
        // re-export chain (std → ascii = @import("ascii.zig")) — and lower the referenced function on
        // demand: its signature lowers now (so the call binds) and its body is enqueued for the
        // top-level drain (road-to-zig-std S1/S2).
        //
        // A path the CURATED model owns is never navigated. Upstream std re-exports its allocators as
        // whole FILES (`pub const FixedBufferAllocator = @import("heap/FixedBufferAllocator.zig");`), so
        // with a real std tree configured (DOTCC_ZIG_LIB_DIR) `std.heap.FixedBufferAllocator` IS a
        // navigable module and navigation would beat the curated allocator below — then die lowering
        // upstream's own `init` signature. That made real-std navigation and the curated allocators
        // mutually exclusive; the guard restores S1's stated rule that the curated set is checked first
        // in EVERY position. (The complementary direction — a NON-curated std TYPE falling back to
        // navigation — is the separate S4d lift.)
        if (!IsCuratedStdPath(fld.Arg0) && ResolveModulePath(fld.Arg0) is { } navMod)
        {
            // `std.Target.x86.featureSet(…)`: the module exports the name as a const aliasing a container's
            // function, which the module resolves; the call and its arguments stay here.
            if (navMod.Lowering?.ResolveMethodAlias(methodName) is { } navAliased)
            {
                return CallStaticMethod(navAliased, argItems);
            }
            // Through any re-export (`pub const indexOfScalar = findScalar;`), to the module that owns it.
            if (navMod.Lowering?.ResolveExportedDecl(methodName, raiseIfSkipped: true) is not { } nav)
            {
                // A deprecation tombstone (`pub const fields = @compileError("Deprecated; use 'fieldNames' …");` in
                // std.meta, task #186) names its own diagnostic, as zig reports it.
                navMod.Lowering?.RaiseIfPoisoned(methodName);
                throw new IrUnsupportedException(
                    $"zig module '{System.IO.Path.GetFileName(navMod.Path)}' has no exported function '{methodName}'");
            }
            return CallExportedDecl(nav.Owner, nav.Sym, argItems);
        }

        // A member call on the `std.ArrayList(T)` TYPE (`std.ArrayList(i32).init(alloc)`) is
        // the pre-0.15 MANAGED API, which no longer exists in the pinned zig — reject it by
        // name with the migration path (the generic std-path error would only say `std`).
        if (fld.Arg0.Content is Zig.CallArgs { Arg2: not null } mca && TryResolveStdPath(mca.Arg0, out var mlPath) && mlPath == "std.ArrayList")
        {
            // Only `init` is the removed managed constructor. The unmanaged type has static functions of its own
            // (`std.ArrayList(u8).growCapacity(n)` in std.Io.Writer.Allocating, task #63): with a real std tree those are
            // real std's, called on the type its `ArrayList(T)` returns (`array_list.Aligned(T, null)`), as (A2) calls
            // a static function of any reified type.
            // Spelled `std.ArrayList(u8)` or through an alias (`const ArrayList = std.ArrayList;` in Writer.zig): either way
            // the std root module this unit imports.
            if (methodName != "init"
                && _imports.NameOf("std") is { } stdName
                && ResolveImport(stdName) is { Lowering: { } listNav }
                && listNav.TryEvalExportedTypeReturningCall("ArrayList", Flatten(mca.Arg2), caller: this) is { } realList
                && ContainerTypeName(realList) is { } realListName)
            {
                if ((EnsureMethodDeclared(realListName, methodName) ?? ContainerFnConst(realListName, methodName)) is not { } listStatic)
                {
                    throw new IrUnsupportedException($"'{realListName}' has no function '{methodName}'");
                }
                return CallStaticMethod(listStatic, argItems);
            }
            throw new IrUnsupportedException(
                "zig std.ArrayList's managed API (`std.ArrayList(T).init(alloc)` + allocator-less calls) was removed in zig 0.15 — "
                + "use the unmanaged API: `var list: std.ArrayList(T) = .empty;` with a per-call allocator "
                + "(`try list.append(alloc, v)`, `list.deinit(alloc)`)");
        }

        // --- Zig allocators (Milestone F), before the generic method dispatch ---
        // `std.heap.FixedBufferAllocator.init(buf)` — a static call on the std FBA type.
        // A static function row of a curated type: `FixedBufferAllocator.init(buf)`, `ArenaAllocator.init(backing)`
        // (Milestone U), and the Alignment carrier's `fromByteUnits(n)` / `of(T)` spelled through the type
        // (std.MultiArrayList's `.big_align = mem.Alignment.fromByteUnits(big_align)`, task #108).
        if (TryResolveStdPath(fld.Arg0, out var curatedBase))
        {
            if (ZigCuratedStd.FindMember(curatedBase, methodName, CuratedShape.StaticFn) is { } staticRow)
            {
                return LowerCuratedMember(staticRow, new CuratedMemberCall(methodName, argItems, Base: fld.Arg0));
            }
            // Any OTHER member call on a curated std TYPE: the model owns the path (so it was not
            // navigated above) but doesn't provide this function: say so precisely, instead of falling
            // through to the instance path and reporting the type as "a type, not a value".
            if (ZigCuratedStd.Find(curatedBase, CuratedShape.Type) is not null)
            {
                throw new IrUnsupportedException(
                    $"zig `{curatedBase}` has no modeled function '{methodName}'; dotcc curates these std "
                    + $"types, and models `init` on {string.Join(" / ", ZigCuratedStd.TypesWithStatic("init"))}");
            }
        }
        // `a.alloc(T, n)` / `a.free(s)` (and the deferred `create`/`destroy`) on a known-default
        // (→ devirt) or an Allocator-typed receiver (→ indirect). A same-named method on a
        // non-allocator receiver falls through to the generic dispatch below.
        if (ZigCuratedStd.AllocatorPath is { } allocatorPath && ZigCuratedStd.FindMember(allocatorPath, methodName, CuratedShape.Method) is not null
            // A container TYPE's own function of that name (std.array_hash_map's `IndexHeader.alloc(gpa, bit_index)`,
            // task #135) is a static call, not an allocator method: it takes the `Type.func(args)` path below.
            && !(fld.Arg0.Content is Zig.Ident typeRecv && _symbols.Resolve(Tok(typeRecv.Arg0)) is null
                 && TryLookupContainerType(Tok(typeRecv.Arg0), out var recvType) && ContainerTypeName(recvType) is not null)
            // So is one of a type a type-returning call builds (std.crypto.auth.siphash's `SipHash64(2, 4).create(&out,
            // msg, &key)`, task #159); the reification is memoized, and any other call base answers no.
            && !(fld.Arg0.Content is Zig.CallArgs && TryEvalTypeReturningCall(fld.Arg0, out _))
            // And so is one of a type a dotted path names: a container's type const (std.crypto.auth.hmac's
            // `sha2.HmacSha256.create(&out, msg, key)`, with `pub const HmacSha256 = Hmac(…);`, task #168), a nested
            // container, or a type another module declares. Any other dotted base answers no.
            && !(fld.Arg0.Content is Zig.Field && !IsCuratedStdPath(fld.Arg0)
                 && (TryResolveQualifiedNestedType(fld.Arg0) is not null || TryResolveModuleNestedType(fld.Arg0) is not null))
            && TryLowerAllocatorMethod(fld, methodName, argItems, out var allocExpr))
        {
            return allocExpr;
        }

        // (A) `Type.func(args)` — a bare-identifier base naming a registered container type (a
        // struct/union `Named`, an enum `Enum`, or the self alias `Self`), and NOT a variable →
        // the associated/static function; all arguments are explicit (no receiver). A self alias
        // maps to the real container name so the method lookup and the mangled target match the
        // explicit-name form. (An `EnumName.member` non-call resolves to a tag constant earlier, in
        // the Zig.Field case; this branch only fires for a CALL whose method is a function.)
        if (fld.Arg0.Content is Zig.Ident bid
            && TryLookupContainerType(Tok(bid.Arg0), out var baseTy)
            && ContainerTypeName(baseTy) is { } typeName
            && _symbols.Resolve(Tok(bid.Arg0)) is null)
        {
            return TryCallContainerFn(typeName, methodName, argItems)
                ?? throw new IrUnsupportedException($"'{typeName}' has no function '{methodName}'");
        }
        // (A1) `Outer.Inner.func(args)` — the same static call through a QUALIFIED nested container.
        if (fld.Arg0.Content is Zig.Field
            && TryResolveQualifiedNestedType(fld.Arg0) is { } qualifiedTy
            && ContainerTypeName(qualifiedTy) is { } qualifiedName)
        {
            return TryCallContainerFn(qualifiedName, methodName, argItems)
                ?? throw new IrUnsupportedException($"'{qualifiedName}' has no function '{methodName}'");
        }
        // (A1b) `std.fmt.Placeholder.parse(…)` — a static call through a type ANOTHER module declares, named by
        // its module path. Also from a lazy module: this is body lowering, never a lazy module's pass 0, so
        // resolving the path lowers only what the call needs.
        if (fld.Arg0.Content is Zig.Field && !IsCuratedStdPath(fld.Arg0)
            && TryResolveModuleNestedType(fld.Arg0) is { Type: var moduleTy, Owner: var tyOwner } && ContainerTypeName(moduleTy) is { } moduleTyName)
        {
            // Declared in the module that owns the type, so its body (and a generic's instances) resolve there.
            if ((tyOwner.EnsureMethodDeclared(moduleTyName, methodName) ?? tyOwner.ContainerFnConst(moduleTyName, methodName)) is not { } mStaticSym)
            {
                throw new IrUnsupportedException($"'{moduleTyName}' has no function '{methodName}'");
            }
            return CallStaticMethod(mStaticSym, argItems);
        }
        // A static call through a module type whose declaration did not PARSE (`std.Io.Writer.Allocating.initCapacity(…)`
        // while Allocating had a parse gap): say so, rather than fall through to a "path not modeled" read of the base.
        if (fld.Arg0.Content is Zig.Field { Arg0: var skippedBase, Arg2: var skippedName } && !IsCuratedStdPath(fld.Arg0)
            && ResolveModulePath(skippedBase)?.Lowering is { } skippedOwner)
        {
            skippedOwner.RaiseIfSkippedDecl(Tok(skippedName));
        }

        // (A2) `Generic(args).func(…)` — the base is a call to a type-returning generic (wall-plan W4),
        // naming the REIFIED container directly instead of through an alias. This is the idiomatic
        // spelling (`std.ArrayList(u8).init(…)`), so a reified struct's static methods must be reachable
        // this way and not only via `const L = ArrayList(u8);` (road-to-zig-std G4). Evaluating the base
        // reifies it — memoized, so a repeat call reuses the one instance — and then the method resolves
        // exactly like (A). `TryEvalTypeReturningCall` returns false (no side effect) for any other call
        // base, so an ordinary `getBox().get()` still falls through to (B).
        if (fld.Arg0.Content is Zig.CallArgs
            && TryEvalTypeReturningCall(fld.Arg0, out var reifiedBase)
            && ContainerTypeName(reifiedBase) is { } reifiedName)
        {
            return TryCallContainerFn(reifiedName, methodName, argItems)
                ?? throw new IrUnsupportedException($"'{reifiedName}' has no function '{methodName}'");
        }

        // (B) `expr.method(args)` — the base is an instance of a container type.
        // A method on a TYPED comptime tag of a module (`builtin.cpu.arch.endian()` in std.mem, with a real std):
        // the receiver is that enum's constant, and the method is the enum's own, from its source.
        if (IsModuleRooted(fld.Arg0) && TryReadComptimeAggregateField(fld.Arg0) is { Tag: { } typedTag, TagType: { } tagType, TagTypeScope: { } tagScope }
            && tagScope.LowerType(tagType).Unqualified is CType.Enum tagEnum)
        {
            var tagRecv = tagScope.ResolveEnumLit(typedTag, tagEnum);
            if (EnsureMethodDeclared(tagEnum.Name, methodName) is not { } tagMethod)
            {
                throw new IrUnsupportedException($"enum '{tagEnum.Name}' has no method '{methodName}'");
            }
            var tagFn = (CType.Func)tagMethod.Type.Unqualified;
            return BuildCall(tagMethod, argItems, tagFn.Params.Count > 0 ? AdjustReceiver(tagRecv, tagFn.Params[0], fld.Arg0) : null);
        }
        var recv = LowerExpr(fld.Arg0);
        // A member row of the receiver's curated runtime type (a registry lookup on the type path): `fba.allocator()`,
        // `arena.allocator()` / `arena.deinit()` (Milestones F and U; both are runtime types, not Zig-declared
        // containers), the Alignment carrier's methods (hash_map's `max_align.forward(total)`) and the unmanaged
        // `std.ArrayList(T)` members (wall-plan W0; the allocator is an explicit per-call argument, zig 0.15+).
        // Mutating methods are INSTANCE methods on the runtime struct, so calling on an lvalue receiver mutates in place.
        if (ZigCuratedStd.PathOfType(recv.Type) is { } recvPath)
        {
            if (ZigCuratedStd.FindMember(recvPath, methodName, CuratedShape.Method) is { } methodRow)
            {
                return LowerCuratedMember(methodRow, new CuratedMemberCall(methodName, argItems, recv, fld.Arg0));
            }
            if (ZigCuratedStd.ReportsUnmodeledMembers(recvPath))
            {
                throw ZigCuratedStd.UnmodeledMember(recvPath, methodName, argItems.Count);
            }
        }
        // A tuple's element called by its name (`t.@"0"()`).
        if (TupleOf(recv) is not null && methodName.StartsWith('_'))
        {
            return CallThrough(LowerFieldOfValue(recv, fld.Arg0, methodName), argItems, "call through a tuple element");
        }
        if (!TryContainerName(recv.Type, out var container))
        {
            throw new IrUnsupportedException(
                $"zig method call `.{methodName}()` needs a struct (or pointer-to-struct) receiver, got {recv.Type.Describe()}");
        }
        // A GENERIC top-level function of a file-as-struct module called on an instance
        // (`w.print(fmt, args)`, road-to-zig-std G3): instantiate it in its own module with the receiver as
        // its first argument, then call the instance as a method.
        if (_shared.FileStructOwners.TryGetValue(container, out var fileOwner)
            && fileOwner.TryResolveFileStructGenericMethod(methodName, fld.Arg0, argItems, caller: this) is { } generic)
        {
            var gfn = (CType.Func)generic.Instance.Type.Unqualified;
            var gcall = BuildCall(generic.Instance, generic.RuntimeArgs, AdjustReceiver(recv, gfn.Params[0], fld.Arg0), generic.Read);
            return FoldIfComptimeOnly(fileOwner, generic.Instance, gcall);
        }
        if (EnsureMethodDeclared(container, methodName) is not { } msym)
        {
            // A container CONST bound to a function value (hash_map's AutoContext: `pub const hash =
            // getAutoHashFn(K, @This());`) called on an instance: the function, with the receiver first.
            if (ContainerFnConst(container, methodName) is { } constFn)
            {
                var cfnType = (CType.Func)constFn.Type.Unqualified;
                if (cfnType.Params.Count == 0)
                {
                    throw new IrUnsupportedException(
                        $"'{container}.{methodName}' takes no parameters — call it as `{container}.{methodName}(…)`, not on an instance");
                }
                return BuildCall(constFn, argItems, AdjustReceiver(recv, cfnType.Params[0], fld.Arg0));
            }
            // A FIELD holding a function pointer (`w.vtable.drain(w, data, n)`, std.Io.Writer's dispatch):
            // zig calls the field's value, with no receiver.
            // A union's variant is such a field too (`u.f()`).
            if (_ir.StructFieldType(recv.Type, methodName) is not null
                || _unions.TryGetValue(container, out var union) && union.Variants.ContainsKey(methodName))
            {
                return CallThrough(LowerFieldOfValue(recv, fld.Arg0, methodName),
                    argItems, $"call through fn-pointer field '{container}.{methodName}'");
            }
            throw new IrUnsupportedException($"struct '{container}' has no method '{methodName}'");
        }
        // A GENERIC method (a `comptime` / `anytype` parameter): instantiate it in the module that owns it,
        // the receiver filling parameter 0 as it would in `Type.method(recv, …)`.
        if (_shared.GenericMethodOwners.TryGetValue(msym, out var genericOwner)
            && genericOwner._genericFns.TryGetValue(msym, out var genericMethod))
        {
            if (genericMethod.Params.Count == 0 || genericMethod.Params[0].Kind is not (ParamKind.Runtime or ParamKind.AnyType))
            {
                throw new IrUnsupportedException(
                    $"'{container}.{methodName}' called on an instance needs a runtime first parameter to take the receiver");
            }
            var withReceiver = new List<Item>(argItems.Count + 1) { fld.Arg0 };
            withReceiver.AddRange(argItems);
            var (instance, runtimeArgs, read) = genericOwner.ResolveGenericInstance(msym, genericMethod, withReceiver, argScope: this);
            var ifn = (CType.Func)instance.Type.Unqualified;
            var icall = BuildCall(instance, runtimeArgs.Skip(1).ToList(), AdjustReceiver(recv, ifn.Params[0], fld.Arg0), read);
            return FoldIfComptimeOnly(genericOwner, instance, icall);
        }
        var mfn = (CType.Func)msym.Type.Unqualified;
        if (mfn.Params.Count == 0)
        {
            throw new IrUnsupportedException(
                $"'{container}.{methodName}' takes no parameters — call it as `{container}.{methodName}(…)`, not on an instance");
        }
        var receiver = AdjustReceiver(recv, mfn.Params[0], fld.Arg0);
        return BuildCall(msym, argItems, receiver);
    }

    /// <summary>Arity check for a curated list member — a clear error naming the expected shape.</summary>
    private static void RequireListArgs(string method, IReadOnlyList<Item> argItems, int count, string shape)
    {
        if (argItems.Count != count)
        {
            throw new IrUnsupportedException(
                $"zig std.ArrayList `.{method}{shape}` takes {count} argument(s); got {argItems.Count}");
        }
    }

    /// <summary>Lower the explicit allocator argument of an unmanaged-API list call. A std
    /// default path (<c>std.heap.c_allocator</c>) materializes a runtime <c>Allocator</c> via
    /// the ordinary expression lowering; anything not Allocator-typed is a clear error (the
    /// managed pre-0.15 API — <c>init(alloc)</c> + allocator-less calls — is NOT modeled,
    /// matching the pinned zig, which no longer has it).</summary>
    private CExpr LowerListAllocatorArg(string method, Item arg)
    {
        var a = LowerExpr(arg);
        if (a.Type.Unqualified is not CType.Allocator)
        {
            throw new IrUnsupportedException(
                $"zig std.ArrayList `.{method}` expects a std.mem.Allocator as its first argument, got {a.Type.Describe()}");
        }
        return a;
    }

    /// <summary>The <c>error.OutOfMemory</c> code as a literal argument — the same flat-set code
    /// <see cref="AllocCall"/> carries in <c>OomCode</c>. Typed <c>int</c> (NOT ushort): a plain
    /// in-range constant literal converts implicitly to the runtime's <c>ushort oom</c>
    /// parameter, whereas a UShort-typed literal renders with a <c>u</c> suffix (uint), which
    /// C# refuses to narrow (CS1503).</summary>
    private CExpr OomLit()
    {
        var code = ErrorCode("OutOfMemory");
        return new LitInt(code.ToString(System.Globalization.CultureInfo.InvariantCulture), code) { Type = CType.Int };
    }

    /// <summary>Try to lower an allocator method call <c>a.alloc(T, n)</c> / <c>a.free(s)</c> /
    /// <c>a.create(T)</c> / <c>a.destroy(p)</c> (Milestone F/U) through the <c>std.mem.Allocator</c> member rows of the
    /// curated registry. The receiver is DEVIRTUALIZED to a direct call when provable: the statically-known C-heap
    /// default (the row sees no receiver and no FBA context) or a provable <c>fba.allocator()</c> site (the row sees the
    /// <c>&amp;fba</c> context). Otherwise the receiver is lowered and, if it is an <see cref="CType.Allocator"/>,
    /// dispatched indirectly through its vtable. Returns <c>false</c> (so the caller falls through to the generic method
    /// dispatch) when the receiver is neither, i.e. a same-named method on a non-allocator type, or when the registry
    /// has no such row.</summary>
    private bool TryLowerAllocatorMethod(Zig.Field fld, string methodName, IReadOnlyList<Item> argItems, [NotNullWhen(true)] out CExpr? result)
    {
        result = null;
        if (ZigCuratedStd.AllocatorPath is not { } allocatorPath
            || ZigCuratedStd.FindMember(allocatorPath, methodName, CuratedShape.Method) is not { } row)
        {
            return false;
        }
        bool devirt = TryKnownAllocatorKind(fld.Arg0, out var kind);
        CExpr? recv = null;
        // For an FBA-site devirt the `&fba` context rides on the IR node's FbaCtx (takes precedence
        // over a null Receiver, which alone would mean the C-heap default). The C-heap devirt leaves
        // both null; a non-devirt receiver is lowered and dispatched indirectly.
        CExpr? fbaCtx = devirt && kind == AllocKind.Fba ? FbaCtxFor(fld.Arg0) : null;
        if (!devirt)
        {
            recv = LowerExpr(fld.Arg0);
            if (recv.Type.Unqualified is not CType.Allocator) { return false; }   // not an allocator, generic dispatch
        }
        result = LowerCuratedMember(row, new CuratedMemberCall(methodName, argItems, recv, fld.Arg0, devirt ? kind : null, fbaCtx));
        return true;
    }

    /// <summary>Build the <c>&amp;fba</c> context for a devirtualized FBA-site allocator call
    /// (Milestone U). <paramref name="allocExpr"/> is the <c>a</c> identifier bound to an
    /// <c>fba.allocator()</c> site in <see cref="_fbaAllocatorSites"/> (the kind is
    /// <see cref="AllocKind.Fba"/>, so it is necessarily a <see cref="Zig.Ident"/>).</summary>
    private CExpr FbaCtxFor(Item allocExpr)
    {
        var fbaSym = _fbaAllocatorSites[Tok(((Zig.Ident)allocExpr.Content!).Arg0)];
        fbaSym.AddressTaken = true;
        // IsLValue=true so the backend takes `&fba` directly — without it, `&<rvalue>` would
        // materialize a COPY of `fba` per call (`__clN = fba; &__clN`), so the bump cursor would
        // not be shared across allocations.
        var fbaRef = new VarRef(fbaSym) { Type = fbaSym.Type, IsLValue = true };
        return new Unary(UnOp.AddrOf, fbaRef) { Type = new CType.Pointer(fbaSym.Type) };
    }

    /// <summary>Lower <c>std.heap.FixedBufferAllocator.init(&amp;buf)</c> (Milestone F) to
    /// <c>FixedBufferAllocator.Init(bytePtr, capacity)</c>. <paramref name="argItems"/> is the
    /// single <c>&amp;buf</c> argument, where <c>buf</c> is a <c>[N]T</c> array local — which
    /// already lowers to a stackalloc'd pointer, so the buffer pointer is the array value itself
    /// (cast to <c>byte*</c>) and the capacity is <c>N * sizeof(T)</c> bytes.</summary>
    internal CExpr LowerFbaInit(IReadOnlyList<Item> argItems)
    {
        if (argItems.Count != 1)
        {
            throw new IrUnsupportedException($"zig `FixedBufferAllocator.init` expects (buffer); got {argItems.Count} argument(s)");
        }
        // Accept `&buf` (the idiom) or a bare `buf`; either way the array local is the byte run.
        var inner = argItems[0].Content is Zig.PreAddrOf ad ? ad.Arg1 : argItems[0];
        var buf = LowerExpr(inner);
        if (buf.Type.Unqualified is not CType.Array a || a.Count is not int n)
        {
            throw new IrUnsupportedException(
                "zig `FixedBufferAllocator.init` expects `&buf` where buf is a fixed-size `[N]T` array local");
        }
        var bytePtr = new Cast(new CType.Pointer(CType.UChar), buf) { Type = new CType.Pointer(CType.UChar) };
        long bytes = (long)n * a.Element.Unqualified.SizeOf;
        var cap = new LitInt(bytes.ToString(CultureInfo.InvariantCulture), bytes) { Type = CType.ULong };
        return new Call("FixedBufferAllocator.Init", new List<CExpr> { bytePtr, cap },
            new List<CType> { new CType.Pointer(CType.UChar), CType.ULong }, null) { Type = new CType.Named(RuntimeTypeNames.FixedBufferAllocator) };
    }

    /// <summary>Lower <c>std.heap.ArenaAllocator.init(backing)</c> (Milestone U) to
    /// <c>ArenaAllocator.Init(backing)</c>. The single argument is the backing
    /// <c>std.mem.Allocator</c> — the statically-known default materializes a runtime C-heap
    /// <see cref="CType.Allocator"/> through the ordinary value path (so the arena draws its chunks
    /// from a real allocator); an opaque allocator value is taken as-is.</summary>
    internal CExpr LowerArenaInit(IReadOnlyList<Item> argItems)
    {
        if (argItems.Count != 1)
        {
            throw new IrUnsupportedException($"zig `ArenaAllocator.init` expects (backing allocator); got {argItems.Count} argument(s)");
        }
        var backing = LowerExpr(argItems[0]);
        if (backing.Type.Unqualified is not CType.Allocator)
        {
            throw new IrUnsupportedException(
                $"zig `ArenaAllocator.init` expects a `std.mem.Allocator` backing, got {backing.Type.Describe()}");
        }
        return new Call("ArenaAllocator.Init", new List<CExpr> { backing },
            new List<CType> { new CType.Allocator() }, null) { Type = new CType.Named(RuntimeTypeNames.ArenaAllocator) };
    }

    /// <summary>Resolve the container name a receiver expression's type names — a
    /// <see cref="CType.Named"/> struct/union or a <see cref="CType.Enum"/>, as a value or a pointer
    /// to one (<c>Point</c> / <c>*Point</c> / <c>Color</c> / <c>*Color</c>) — for instance-method
    /// dispatch.</summary>
    private static bool TryContainerName(CType t, out string name)
    {
        var u = t.Unqualified;
        if (u is CType.Pointer p) { u = p.Pointee.Unqualified; }
        switch (u)
        {
            case CType.Named n: name = n.Name; return true;
            case CType.Enum e:  name = e.Name; return true;
            default: name = ""; return false;
        }
    }

    /// <summary>The container name a type names for static-call (<c>Type.func(…)</c>) dispatch — a
    /// struct/union (<see cref="CType.Named"/>) or an enum (<see cref="CType.Enum"/>); null for any
    /// other type.</summary>
    private static string? ContainerTypeName(CType t) => t.Unqualified switch
    {
        CType.Named n => n.Name,
        CType.Enum e  => e.Name,
        _ => null,
    };

    /// <summary>Adjust an instance-method receiver to the method's declared first-parameter form
    /// (Zig UFCS auto-ref/deref): a value receiver to a <c>*Self</c> method takes its address (a
    /// var/param operand is marked address-taken; a non-lvalue is materialized to a temp by the
    /// backend's <c>&amp;rvalue</c> rule); a pointer receiver to a value-<c>Self</c> method is
    /// dereferenced. What comes out goes into the parameter as any other argument does.</summary>
    private CExpr AdjustReceiver(CExpr recv, CType paramType, Item source)
    {
        var paramIsPtr = paramType.Unqualified is CType.Pointer;
        var recvIsPtr = recv.Type.Unqualified is CType.Pointer;
        if (paramIsPtr && !recvIsPtr)
        {
            if (Unparen(recv) is VarRef { Sym: { Kind: SymKind.Var or SymKind.Param } s })
            {
                s.AddressTaken = true;
            }
            // The address of a constant is no `*Self`, so a method that may write to it is not to be called on one.
            recv = new Unary(UnOp.AddrOf, recv) { Type = new CType.Pointer(IsReadOnly(source, recv) ? recv.Type.WithQuals(TypeQual.Const) : recv.Type) };
        }
        if (paramIsPtr) { RejectOtherType(recv, paramType, null); }
        if (!paramIsPtr && recvIsPtr)
        {
            var pointee = ((CType.Pointer)recv.Type.Unqualified).Pointee;
            recv = new Unary(UnOp.Deref, recv) { Type = pointee, IsLValue = true };
        }
        return paramIsPtr ? recv : AtPeerType(recv, paramType);   // `fn f(s: ?Self)`, `fn f(s: anyerror!Self)`
    }

    /// <summary>The operands of <c>a and b</c> / <c>a or b</c>: the left as usual, the right under its own hoist buffer
    /// (<see cref="LowerArmIsolated"/>), since it runs only when the left does not decide the result.
    /// <paramref name="rightHoisted"/> is what the right side hoisted.</summary>
    private (CExpr Left, CExpr Right) LowerShortCircuitOperands(Item l, Item r, CExpr? loweredLeft, out List<CStmt> rightHoisted)
    {
        var left = loweredLeft ?? LowerExpr(l);
        var (right, hoisted) = LowerArmIsolated(() => LowerExpr(r));
        rightHoisted = hoisted;
        return (left, right);
    }

    /// <summary>Lower a binary op. Arithmetic and bitwise operators over integers are of the type the operands meet at
    /// (<see cref="PeerOf"/>) and a shift is of its left operand's; two untyped integers keep C's usual type, which carries
    /// a <c>comptime_int</c>. A relational or boolean one is an <c>int</c> (the backend renders those as an integer-valued
    /// <c>(CBool)(…)</c>).</summary>
    private CExpr Bin(BinOp op, Item l, Item r, CExpr? loweredLeft = null)
    {
        // `<comptime tag> == .member` (road-to-zig-std S5) — `@typeInfo(T).int.signedness == .unsigned`
        // and friends fold to a boolean literal here, before either side is lowered: the tag has no
        // runtime value to compare, and folding is what lets the surrounding comptime `if` prune.
        if (op is BinOp.Eq or BinOp.Ne && TryFoldComptimeTagCompare(l, r, op == BinOp.Ne, out var tagCmp))
        {
            return tagCmp;
        }
        // A TYPE comparison anywhere a value is wanted, not only as an `if` condition
        // (`std.debug.assert(T == f16 or T == f32 or T == f64)` in std.fmt.parse_float): types have no runtime value.
        if (op is BinOp.Eq or BinOp.Ne && TryFoldTypeEquality(l, r) is { } typesEqual)
        {
            return new LitBool(op == BinOp.Eq ? typesEqual : !typesEqual) { Type = CType.Bool };
        }
        // `==` / `!=` may compare an enum value against a bare `.member` literal (`self == .red`),
        // which Zig result-locates against the other operand's enum type — so those two operands
        // get the enum-aware lowering; everything else lowers both sides plainly.
        // A vector shifted by a `@splat(n)` amount (std.math.rotr's `(x >> @splat(ar)) | (x << @splat(1 +% ~ar))`, task #148)
        // shifts every lane by the one scalar count; a `@splat` operand of any other operator has no result type.
        if (TrySplatBesideVector(op, l, r) is { } splatPair) { return TryVectorBinary(op, splatPair.Left, splatPair.Right) ?? splatPair.Left; }
        // The right side of `and` / `or` runs only when the left does not decide the result, so what it hoists (the early
        // return of `a and (opt orelse return false)`) stays with it (task #203).
        List<CStmt>? rightHoisted = null;
        var (left, right) = op is BinOp.LogAnd or BinOp.LogOr
            ? LowerShortCircuitOperands(l, r, loweredLeft, out rightHoisted)
            : op is BinOp.Eq or BinOp.Ne
            ? LowerComparisonOperands(l, r)
            // A shift amount is a result location (zig types it `Log2Int(T)`): `1 << @intCast(i)` infers a cast there.
            : op is BinOp.Shl or BinOp.Shr && r.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var shiftCast }
                && Tok(shiftCast) is "@intCast" or "@truncate"
                ? (LowerExpr(l), LowerExprSink(r, CType.Int))
                : (LowerExpr(l), LowerExpr(r));
        // `void == void` is true, as zig has it (std.array_hash_map's `hashes_array[i] == h` where both the element and
        // `h` are `void` when `store_hash` is false, task #135); C# cannot compare the runtime `Unit`.
        if (op is BinOp.Eq or BinOp.Ne && IsVoidValueType(left.Type) && IsVoidValueType(right.Type))
        {
            return new LitBool(op == BinOp.Eq) { Type = CType.Bool };
        }
        if (rightHoisted is { Count: > 0 })
        {
            // `a and b` is `if (a) b else false`; `a or b` is `if (a) true else b`.
            var decided = new LitBool(op == BinOp.LogOr) { Type = CType.Bool };
            return op == BinOp.LogAnd
                ? HoistedValueIf(left, right, rightHoisted, decided, new List<CStmt>(), CType.Bool)
                : HoistedValueIf(left, decided, new List<CStmt>(), right, rightHoisted, CType.Bool);
        }
        // An operator over a SIMD vector is element-wise, a comparison a lane mask (T5).
        if (TryVectorBinary(op, left, right) is { } vectorOp) { return vectorOp; }
        (left, right) = (BesideFloat(left, right), BesideFloat(right, left));
        // `1 << 52` (std.fmt.parse_float's `1 << (1 + fractional_bits)`, FloatInfo's `2 << 52`): an untyped literal is a
        // comptime_int, which is unbounded, but its C# `int` would shift by the count MOD 32 (`1 << 52` == `1 << 20`, a
        // silent wrong answer). It widens to the comptime_int carrier, unless the count is a constant below 31 (the result
        // then fits a positive `int` exactly).
        if (op is BinOp.Shl && left is LitInt && left.Type.Unqualified == CType.Int
            && !(_ir.ConstEval(right) is { } shiftCount && shiftCount is >= 0 and < 31))
        {
            left = left with { Type = CType.ComptimeInt };
        }
        // Pointer arithmetic on a Zig many-item pointer (`[*]T` / `[*c]T`, both lowered to
        // `CType.Pointer`): `p + i` / `p - i` yields the pointer type, and `p - q` yields a
        // signed offset (`long`). `UsualArithmetic` only knows `Prim`s — it returns `int` for a
        // pointer operand — so handle the pointer cases here, mirroring the C frontend's
        // `IrBuilder.BinaryType`. (Zig fixed arrays are values and don't decay in arithmetic, so
        // only `CType.Pointer` participates; you slice an array before pointer-walking it.)
        RejectOperands(op, l, left, r, right);
        if (TryFoldWideComptimeInt(op, l, r, left, right) is { } wide) { return wide; }
        if (CompareIntegers(op, l, left, r, right) is { } compared) { return compared; }
        if (op is BinOp.Shl or BinOp.Shr && IntegerTypeOf(left.Type) is { } shifted && !IsUntypedInteger(l, left))
        {
            return IntegerOp(op, left, right, shifted, wraps: op == BinOp.Shl);
        }
        var peer = PeerOf(l, left, r, right);
        if (op is BinOp.Div or BinOp.Mod) { CheckZigDivision(op, left, right, peer); }
        if (peer is { } t && op is BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Mod or BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor)
        {
            return IntegerOp(op, left, right, peer, wraps: false);
        }
        var lPtr = left.Type.Unqualified is CType.Pointer;
        var rPtr = right.Type.Unqualified is CType.Pointer;
        var type = op switch
        {
            BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge
                or BinOp.LogAnd or BinOp.LogOr => CType.Int,
            BinOp.Shl or BinOp.Shr => CType.IntegerPromote(left.Type),
            BinOp.Add or BinOp.Sub when lPtr || rPtr
                => lPtr && rPtr ? CType.Long : (lPtr ? left.Type.Unqualified : right.Type.Unqualified),
            _ => CType.UsualArithmetic(left.Type, right.Type),
        };
        return new Binary(op, left, right) { Type = type };
    }

    /// <summary>comptime_int arithmetic that leaves the range its lowered carrier holds (task #83): <c>std.math.maxInt(usize) + 1</c>
    /// is 2^64 in zig, but its folded operand is a <c>ulong</c> literal, so the C# sum wrapped (or C# rejected the constant,
    /// CS0220). When both operands are comptime_int values (an untyped literal, an untyped comptime local, a comptime-only
    /// call's fold, or such an expression) and the exact 128-bit result does not fit the ordinary result type, the
    /// expression is that result as a comptime_int literal. An in-range result is left to the ordinary lowering.</summary>
    private CExpr? TryFoldWideComptimeInt(BinOp op, Item l, Item r, CExpr left, CExpr right)
    {
        if (op is not (BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Shl or BinOp.BitOr or BinOp.BitXor or BinOp.BitAnd))
        {
            return null;
        }
        if (!IsComptimeIntOperand(l, left) || !IsComptimeIntOperand(r, right)) { return null; }
        if (_ir.ConstEval128(left) is not { } lhs || _ir.ConstEval128(right) is not { } rhs) { return null; }
        System.Int128 value;
        try
        {
            value = op switch
            {
                BinOp.Add => checked(lhs + rhs),
                BinOp.Sub => checked(lhs - rhs),
                BinOp.Mul => checked(lhs * rhs),
                BinOp.Shl => rhs >= 0 && rhs < 127 ? checked(lhs * (System.Int128.One << (int)rhs)) : throw new System.OverflowException(),
                BinOp.BitOr => lhs | rhs,
                BinOp.BitXor => lhs ^ rhs,
                _ => lhs & rhs,
            };
        }
        catch (System.OverflowException) { return null; }   // beyond 128 bits: left to the ordinary lowering (and its loud cuts)
        return WideComptimeInt(value, CType.UsualArithmetic(left.Type, right.Type));
    }

    /// <summary>The comptime_int <paramref name="value"/> as a literal of that type, or null when the type the expression has
    /// otherwise, <paramref name="ordinary"/>, holds it.</summary>
    private static CExpr? WideComptimeInt(System.Int128 value, CType ordinary)
    {
        if (ordinary.Unqualified is not CType.Prim { Integer: true, Bits: < 128 } type || type.Holds(value)) { return null; }
        var magnitude = System.Int128.Abs(value);
        CExpr lit = new LitInt(magnitude.ToString(CultureInfo.InvariantCulture), magnitude <= long.MaxValue ? (long)magnitude : null) { Type = CType.ComptimeInt };
        return value < 0 ? new Unary(UnOp.Neg, lit) { Type = CType.ComptimeInt } : lit;
    }

    /// <summary>True for an operand that is a comptime_int VALUE rather than a typed one: an untyped integer literal, an
    /// untyped comptime local, a comptime-only call's fold (a call that lowered to a literal), or anything already typed
    /// comptime_int.</summary>
    private bool IsComptimeIntOperand(Item item, CExpr lowered)
    {
        while (item.Content is Zig.Grouped g) { item = g.Arg1; }
        if (lowered.Type?.Unqualified is CType.Prim { IsComptimeInt: true }) { return true; }
        return item.Content switch
        {
            Zig.IntLit => true,
            Zig.Ident id => _symbols.Resolve(Tok(id.Arg0)) is { } sym && _comptimeIntConsts.Contains(sym),
            Zig.CallArgs => lowered is LitInt or ComptimeFold,
            _ => false,
        };
    }

    /// <summary>True when <paramref name="e"/> is an lvalue that can be re-evaluated without side
    /// effects — a variable / parameter, or a field / element / deref reached only through other
    /// repeatable sub-expressions and constants. A call anywhere makes it non-repeatable. Gates the
    /// double-read in <see cref="SatCompoundAssign"/>, whose desugar has no single-eval form.</summary>
    private static bool IsRepeatableLValue(CExpr e) => e switch
    {
        VarRef => true,
        LitInt or LitBool or LitFloat => true,
        Paren p => IsRepeatableLValue(p.Inner),
        Cast c => IsRepeatableLValue(c.Operand),
        Member m => IsRepeatableLValue(m.Base),
        TupleIndex t => IsRepeatableLValue(t.Tuple),
        Unary { Op: UnOp.Deref or UnOp.AddrOf } u => IsRepeatableLValue(u.Operand),
        DotCC.Ir.Index ix => IsRepeatableLValue(ix.Base) && IsRepeatableLValue(ix.Idx),
        _ => false,
    };

    /// <summary>Lower the two operands of an <c>==</c> / <c>!=</c> comparison, result-locating a
    /// bare enum literal <c>.member</c> against the OTHER operand's enum type — Zig's
    /// <c>self == .red</c> (the idiomatic enum-method test). The concrete side is lowered first; if
    /// it is an enum or an optional one, the <c>.member</c> resolves to that enum's tag constant. When neither side
    /// is a bare <c>.member</c> (or the concrete side isn't an enum), both lower normally — so a
    /// bare literal with no enum partner still hits <see cref="LowerExpr"/>'s loud rejection.</summary>
    private (CExpr left, CExpr right) LowerComparisonOperands(Item l, Item r)
    {
        if (r.Content is Zig.EnumLit rel && l.Content is not Zig.EnumLit)
        {
            var left = UnionTagOrSelf(LowerExpr(l));
            return PayloadOf(left.Type).Unqualified is CType.Enum en
                ? (left, ResolveEnumLit(Tok(rel.Arg1), en))
                : (left, LowerExpr(r));
        }
        if (l.Content is Zig.EnumLit lel && r.Content is not Zig.EnumLit)
        {
            var right = UnionTagOrSelf(LowerExpr(r));
            return PayloadOf(right.Type).Unqualified is CType.Enum en
                ? (ResolveEnumLit(Tok(lel.Arg1), en), right)
                : (LowerExpr(l), right);
        }
        var (a, b) = (LowerExpr(l), LowerExpr(r));
        // A union beside a value of its tag enum (`u == U.off`) is compared by its tag, as beside a literal.
        return (a.Type.Unqualified, b.Type.Unqualified) switch
        {
            (CType.Named union, CType.Enum tag) when IsTagOf(tag, union) => (UnionTagOrSelf(a), b),
            (CType.Enum tag, CType.Named union) when IsTagOf(tag, union) => (a, UnionTagOrSelf(b)),
            _ => (a, b),
        };
    }

    /// <summary>A tagged union compared against a tag literal (<c>u == .off</c>, task #109) compares its TAG, as zig
    /// coerces the union to its tag enum there: the union's tag field, typed as the tag enum. Any other operand is
    /// returned unchanged.</summary>
    private CExpr UnionTagOrSelf(CExpr operand)
        => operand.Type.Unqualified is CType.Named named && _unions.TryGetValue(named.Name, out var info)
            ? new Member(operand, info.TagFieldName, false) { Type = info.TagType, IsLValue = operand.IsLValue }
            : operand;

    /// <summary>Peel redundant <see cref="Paren"/> wrappers to reach the inner expr
    /// (so `&(x)` still marks `x` AddressTaken). Mirrors <c>IrBuilder.Unparen</c>.</summary>
    private static CExpr Unparen(CExpr e) => e is Paren p ? Unparen(p.Inner) : e;

    /// <summary>True for an expression with no side effects, safe to render more than once
    /// — the pointer <c>orelse</c> lowers to <c>a != null ? a : b</c>, naming <c>a</c>
    /// twice. Conservative: a var/param read, a literal, <c>null</c>, or a parenthesized
    /// such; anything else (a call, an assignment) is rejected to avoid double evaluation.</summary>
    private static bool IsSimpleReeval(CExpr e) => e switch
    {
        VarRef or NullPtr or LitInt or LitFloat => true,
        Paren p => IsSimpleReeval(p.Inner),
        _ => false,
    };

    /// <summary>True for an expression that yields the same value when read a second time straight after the first,
    /// with no write between: <see cref="IsSimpleReeval"/>'s leaves, and a field, element or pointee read or an
    /// arithmetic, comparison or cast over such (std.Treap's <c>node.children[0] orelse node.children[1]</c> and
    /// <c>node.children[@intFromBool(!right)] orelse unreachable</c>, task #193). Wider than IsSimpleReeval, and only for
    /// a REREAD (<c>a != null ? a : b</c>, where <c>a</c> has already been read once): a read through a pointer may trap,
    /// so it is not safe to evaluate eagerly where zig would not have evaluated it at all.</summary>
    private static bool IsPureReread(CExpr e) => e switch
    {
        VarRef or NullPtr or LitInt or LitFloat or LitBool or EnumConstRef => true,
        Paren p => IsPureReread(p.Inner),
        Member m => IsPureReread(m.Base),
        TupleIndex t => IsPureReread(t.Tuple),
        DotCC.Ir.Index ix => IsPureReread(ix.Base) && IsPureReread(ix.Idx),
        Cast c => IsPureReread(c.Operand),
        Unary { Op: UnOp.Plus or UnOp.Neg or UnOp.BitNot or UnOp.LogNot or UnOp.Deref or UnOp.AddrOf } u => IsPureReread(u.Operand),
        Binary b => IsPureReread(b.Left) && IsPureReread(b.Right),
        _ => false,
    };

    /// <summary>True if the expression is a comptime-only numeric value — an int/float
    /// literal, or arithmetic over such (Zig's <c>comptime_int</c>/<c>comptime_float</c>).
    /// These have no fixed-size ABI type, so Zig forbids passing them to a C-variadic.
    /// The moment a concrete-typed leaf appears (identifier, call, <c>@as</c>, deref,
    /// index) the expression is typed and allowed across the variadic boundary.</summary>
    private static bool IsComptimeUntypedNumeric(Item it) => it.Content switch
    {
        Zig.IntLit or Zig.FloatLit or Zig.CharLit => true,
        Zig.Grouped g   => IsComptimeUntypedNumeric(g.Arg1),
        Zig.PreNeg p    => IsComptimeUntypedNumeric(p.Arg1),
        Zig.PreBitNot p => IsComptimeUntypedNumeric(p.Arg1),
        Zig.Add a    => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.Sub a    => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.Mul a    => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.DivOp a  => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.ModOp a  => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.BitAnd a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.BitXor a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.BitOr a  => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.Shl a    => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.Shr a    => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.AddSat a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.SubSat a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.MulSat a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        Zig.ShlSat a => IsComptimeUntypedNumeric(a.Arg0) && IsComptimeUntypedNumeric(a.Arg2),
        _ => false,
    };
}
