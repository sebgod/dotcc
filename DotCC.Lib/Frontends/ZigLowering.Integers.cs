#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>zig's integers in operators and builtins. Every lowered value has its zig type, so the type says how wide an
/// operand is, which type two operands meet at (<see cref="CType.PeerInteger"/>), which stores fit
/// (<see cref="CType.Widens"/>) and where a result wraps. What is left to do here: an untyped integer takes the type of what
/// it meets, and C# computes a type narrower than <c>int</c> in <c>int</c>, so a result is brought back to its own type
/// (<see cref="Narrowed"/>).</summary>
internal sealed partial class ZigLowering
{
    // ---- operands ----------------------------------------------------------

    /// <summary>The integer type of a value of type <paramref name="type"/>, or null when it is no integer. zig's
    /// <c>bool</c> is none, and an element of a string literal, a C <c>char</c> in the IR, is a <c>u8</c>.</summary>
    private static CType.Prim? IntegerTypeOf(CType? type) => type?.Unqualified switch
    {
        CType.Prim { Integer: true, Name: "char" } => (CType.Prim)CType.UChar,
        CType.Prim { Integer: true, Name: not "_Bool" } p => p,
        _ => null,
    };

    /// <summary>The bits of the significand of a float type, so every integer of as many bits is one of its values. Null for
    /// a type that is no float.</summary>
    private static int? FloatPrecision(CType type) => type.Unqualified switch
    {
        CType.Prim { Integer: false, Name: "float" } => 24,
        CType.Prim { Integer: false } => 53,
        CType.Float128Type => 113,
        _ => null,
    };

    /// <summary>zig's widening of a number that only the running program has: into another type exactly when that holds every
    /// value of its own. An integer goes into a wider one (<see cref="CType.Widens"/>) and into a float with as many bits as
    /// its values take (a <c>u24</c> or an <c>i25</c> into an <c>f32</c>), a float into a wider float.</summary>
    private static bool WidensNumber(CType from, CType to) => (IntegerTypeOf(from), IntegerTypeOf(to)) switch
    {
        ({ } a, { } b) => CType.Widens(a, b),
        ({ } a, null) => a.Bits - (a.Signed ? 1 : 0) <= FloatPrecision(to),
        (null, null) => FloatPrecision(from) <= FloatPrecision(to),
        _ => false,
    };

    /// <summary>Whether an operand is an untyped integer, zig's <c>comptime_int</c>, which takes the type of whatever it
    /// meets. The IR carries one in an <c>int</c> or in the first C type that holds it, so a known value of such a type is
    /// taken for untyped unless the source spells the type.</summary>
    private bool IsUntypedInteger(Item item, CExpr lowered)
    {
        while (lowered is Paren p) { lowered = p.Inner; }
        return IsUntypedByForm(item, lowered)
            || lowered.Type.Unqualified is CType.Prim { Name: "int" or "long" or "__int128" } && IsComptimeKnown(lowered) && !SpellsItsType(item, lowered);
    }

    /// <summary>Whether an operand is an untyped integer by what it is, where <see cref="IsUntypedInteger"/> also goes by what
    /// nothing says.</summary>
    private bool IsUntypedByForm(Item item, CExpr lowered)
    {
        while (lowered is Paren p) { lowered = p.Inner; }
        return lowered is LitInt && lowered.Type.Unqualified == CType.Int
            || lowered is VarRef { Sym: var s } && (_comptimeIntConsts.Contains(s) || _untypedTemps.Contains(s))
            || IsUntypedItem(item) || IsComptimeIntOperand(item, lowered);
    }

    /// <summary>Whether an expression is a <c>comptime_int</c> by its form: a literal, a constant that is one, a builtin
    /// that yields one, or arithmetic over such.</summary>
    private bool IsUntypedItem(Item item) => item.Content switch
    {
        Zig.IntLit or Zig.CharLit => true,
        Zig.Grouped g => IsUntypedItem(g.Arg1),
        Zig.Ident id => _symbols.Resolve(Tok(id.Arg0)) is { } sym && _comptimeIntConsts.Contains(sym),
        Zig.BuiltinCall { Arg2: not null } b => Tok(b.Arg0) is "@sizeOf" or "@bitSizeOf" or "@alignOf" or "@offsetOf",
        Zig.PreNeg p => IsUntypedItem(p.Arg1),
        Zig.PreBitNot p => IsUntypedItem(p.Arg1),
        Zig.Add a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.Sub a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.Mul a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.DivOp a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.ModOp a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.BitAnd a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.BitXor a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.BitOr a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.Shl a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        Zig.Shr a => IsUntypedItem(a.Arg0) && IsUntypedItem(a.Arg2),
        _ => false,
    };

    /// <summary>The integer type two operands meet at: an untyped one takes the other's, and two typed ones follow
    /// <see cref="CType.PeerInteger"/>. Null when there is none: both are untyped, one is no integer, or neither type holds
    /// the other.</summary>
    private CType.Prim? PeerOf(Item l, CExpr left, Item r, CExpr right)
    {
        if (IntegerTypeOf(left.Type) is not { } lt || IntegerTypeOf(right.Type) is not { } rt) { return null; }
        return (IsUntypedInteger(l, left), IsUntypedInteger(r, right)) switch
        {
            (true, true) => null,
            (true, false) => rt,
            (false, true) => lt,
            _ => CType.PeerInteger(lt, rt),
        };
    }

    /// <summary>The type two numbers meet at: <see cref="PeerOf"/> for integers, the float of an integer and a float, else the
    /// wider one (an untyped number yields to the other).</summary>
    private CType PeerNumber(Item l, CExpr left, Item r, CExpr right)
    {
        if (PeerOf(l, left, r, right) is { } peer) { return peer; }
        var (lt, rt) = (left.Type.Unqualified, right.Type.Unqualified);
        if ((IntegerTypeOf(lt) is null) != (IntegerTypeOf(rt) is null)) { return IntegerTypeOf(lt) is null ? lt : rt; }
        return (IsUntypedNumber(l, left), IsUntypedNumber(r, right)) switch
        {
            (true, false) => rt,
            (false, true) => lt,
            _ => lt.SizeOf >= rt.SizeOf ? lt : rt,
        };
    }

    /// <summary>An operand of an operator that computes in <paramref name="t"/>. C# converts a typed one by itself, since its
    /// type widens into <paramref name="t"/>, and an <c>int</c> constant; an untyped value held in another type is converted
    /// here.</summary>
    private CExpr AtPeer(CExpr operand, CType.Prim t)
    {
        if (IntegerTypeOf(operand.Type) is not { } own || own == CType.Int || CType.Widens(own, t)) { return operand; }
        return IsArithmeticOverLiterals(operand) && _ir.ConstEval128(operand) is { } value
            ? IntegerLiteral(value, t)
            : new Cast(t, operand) { Type = t };
    }

    // ---- operators ---------------------------------------------------------

    /// <summary><paramref name="op"/> over two integers that meet at <paramref name="t"/>, as a value of that
    /// type.</summary>
    /// <param name="wraps">Whether a result may leave the type and wraps around in it (<c>+%</c>, <c>&lt;&lt;</c>). Of any
    /// other operator zig says that it does not.</param>
    private CExpr IntegerOp(BinOp op, CExpr left, CExpr right, CType.Prim t, bool wraps) =>
        Narrowed(new Binary(op, AtPeer(left, t), op is BinOp.Shl or BinOp.Shr ? right : AtPeer(right, t)) { Type = t.Computed }, t, wraps);

    /// <summary>What C# computed for a value of type <paramref name="t"/>, in <c>int</c> when that type is narrower, as the
    /// value of that type that it is. A conversion to a type of N bits wraps at N bits, whichever C# type carries it, so the
    /// wrapping operators need nothing else.</summary>
    private static CExpr Narrowed(CExpr computed, CType.Prim t, bool wraps) =>
        t.Bytes < 4 || wraps && !t.FillsStorage
            ? new Cast(t, computed) { Type = t, InRange = !wraps, UndoesPromotion = !wraps && t.Bytes < 4 }
            : computed with { Type = t };

    /// <summary>Lower a zig WRAPPING operator (<c>+%</c>, <c>-%</c>, <c>*%</c>): two's-complement arithmetic that wraps in the
    /// operands' type, before any widening of the result.</summary>
    private CExpr WrapBin(BinOp op, Item l, Item r)
    {
        var (left, right) = (LowerExpr(l), LowerExpr(r));
        RejectOperands(op, l, left, r, right);
        if (PeerOf(l, left, r, right) is not { } t)
        {
            var type = PeerNumber(l, left, r, right);
            return new Binary(op, left, right) { Type = type };
        }
        var wrapped = IntegerOp(op, left, right, t, wraps: true);
        // Both operands LITERALS (std.hash.XxHash3's `input.len *% XxHash64.prime_1` over a comptime length, task #179): the
        // interpreter wraps at the type's width, so the result is a literal. Left as C# arithmetic, a constant product that
        // overflows is CS0220 even in an unchecked program (C# checks constant expressions at compile time). Only a literal
        // tree: a variable is no C# constant, and a call must still run (the interpreter would run it now, dropping its effects).
        return IsLiteralTree(wrapped) && _ir.EvalComptimeValue(wrapped) is IrModule.CtInt { Value: var folded } && t.Holds(folded)
            ? OfDeclaredType(IntegerLiteral(folded, t), t)
            : wrapped;
    }

    /// <summary>Is <paramref name="e"/> built only from literals, enum members, casts and arithmetic over them, a C# constant
    /// expression?</summary>
    private static bool IsLiteralTree(CExpr e) => e switch
    {
        LitInt or EnumConstRef => true,
        Paren p => IsLiteralTree(p.Inner),
        Cast c => IsLiteralTree(c.Operand),
        Unary u => u.Op is UnOp.Neg or UnOp.BitNot or UnOp.Plus && IsLiteralTree(u.Operand),
        Binary b => IsLiteralTree(b.Left) && IsLiteralTree(b.Right),
        _ => false,
    };

    /// <summary>The arguments of a runtime helper that works on the C# type carrying <paramref name="t"/>, with the type's
    /// width behind them when that C# type is wider than <paramref name="t"/>.</summary>
    private static List<CExpr> WithWidth(CType t, params CExpr[] args) => t.Unqualified switch
    {
        CType.Prim { Integer: true, FillsStorage: false, Bits: > 64 } => throw new IrUnsupportedException(
            $"zig: saturating and overflow-detecting arithmetic on a '{t.Describe()}' is not supported yet (only up to 64 bits, and on 128)"),
        CType.Prim { Integer: true, FillsStorage: false, Bits: var bits } => [.. args, IntLit(bits)],
        _ => [.. args],
    };

    /// <summary>Lower a zig SATURATING operator (<c>+|</c>, <c>-|</c>, <c>*|</c>) to a <c>ZigMath.Sat{Add,Sub,Mul}</c> call
    /// (<see cref="DotCC.Libc.ZigMath"/>), which clamps the exact result to the range of the operands' type. Both operands
    /// are converted to that type, so C# infers the helper's.</summary>
    private CExpr SatBin(BinOp op, Item l, Item r)
    {
        var (left, right) = (LowerExpr(l), LowerExpr(r));
        RejectOperands(op, l, left, r, right);
        var t = PeerNumber(l, left, r, right);
        if (TryFoldSaturating(op, left, right, IsUntypedByForm(l, left) && IsUntypedByForm(r, right) ? null : t) is { } folded) { return folded; }
        GuardNo128Saturation(t);
        return new Call($"ZigMath.Sat{op}", WithWidth(t, CoerceToPeer(left, t), CoerceToPeer(right, t))) { Type = t };
    }

    /// <summary>Lower zig's saturating shift left (<c>a &lt;&lt;| n</c>) to <c>ZigMath.SatShl</c>. Its operands are not peers:
    /// the result has the LEFT operand's type and the shift amount keeps its own (zig takes any unsigned integer
    /// there).</summary>
    private CExpr SatShl(Item l, Item r)
    {
        var (left, right) = (LowerExpr(l), LowerExpr(r));
        var t = left.Type.Unqualified;
        var untyped = IsUntypedByForm(l, left);
        if (TryFoldSaturating(BinOp.Shl, left, right, untyped ? null : t) is { } folded) { return folded; }
        GuardNo128Saturation(t);
        if (left is LitInt && untyped)
        {
            throw new IrUnsupportedException(
                "zig: the left operand of `<<|` must have a fixed-width integer type when the shift amount is not known at compile time");
        }
        return new Call("ZigMath.SatShl", WithWidth(t, left, right)) { Type = t };
    }

    /// <summary>Fold a saturating operator over two values the compiler knows (std.meta.FieldEnum's
    /// <c>IntFittingRange(0, field_names.len -| 1)</c>, task #108) into the literal it comes to. Null when it does not know
    /// them.</summary>
    /// <param name="type">The type to stay in, or null for untyped operands: a <c>comptime_int</c> has no bounds to stop
    /// at.</param>
    private CExpr? TryFoldSaturating(BinOp op, CExpr left, CExpr right, CType? type)
    {
        if (_ir.ConstEval128(left) is not { } a || _ir.ConstEval128(right) is not { } b) { return null; }
        if (type is not null) { return IntegerTypeOf(type)?.Saturated(op, a, b) is { } value ? OfDeclaredType(IntegerLiteral(value, type), type) : null; }
        return ((CType.Prim)CType.Int128).WithOverflow(op, a, b) is { Overflowed: false, Value: var exact }
            ? WideComptimeInt(exact, CType.Long) ?? IntegerLiteral(exact, ((CType.Prim)CType.Int).Holds(exact) ? CType.Int : CType.Long)
            : throw new IrUnsupportedException($"zig: a comptime_int past 128 bits is not supported ({a} and {b} in a saturating operator)");
    }

    /// <summary>Reject a saturating op (<c>+|</c>, <c>-|</c>, <c>*|</c>) at a 128-bit operand width.
    /// <see cref="DotCC.Libc.ZigMath"/> clamps via an exact-in-128-bit accumulator, which a 16-byte
    /// operand would itself overflow, so it can't honor the saturation contract there. Wrapping
    /// (<c>+%</c>) and ordinary arithmetic on <c>i128</c>/<c>u128</c> are unaffected (native C#
    /// <c>Int128</c>/<c>UInt128</c>). A documented V1 cut.</summary>
    private static void GuardNo128Saturation(CType t)
    {
        if (t.Unqualified is CType.Prim { Integer: true, Bytes: >= 16 })
        {
            throw new IrUnsupportedException(
                "saturating arithmetic (+|/-|/*|) on a 128-bit integer is not supported — the exact " +
                "128-bit accumulator would itself overflow; use wrapping (+%) or clamp manually");
        }
    }

    /// <summary>Convert an operand to the type its operator works at, skipping the cast when
    /// it already has that type, so <c>i32 +| i32</c> emits <c>ZigMath.SatAdd(a, b)</c> with no
    /// redundant casts, while <c>u8 +| 5</c> casts the literal so C# infers <c>byte</c>.</summary>
    private CExpr CoerceToPeer(CExpr e, CType t)
        => e.Type.Unqualified.Equals(t) ? e
            : FloatPrecision(t) is not null && IsUntypedFloat(e) ? FloatAt(e, t)
            : new Cast(t, e) { Type = t, InRange = true };

    /// <summary>Lower a Zig SATURATING compound assignment (<c>x op|= y</c>). There is no native C#
    /// saturating compound operator, so it desugars to <c>target = ZigMath.Sat…(target, y)</c> at the
    /// LHS width. The lvalue is read on both sides; that is sound only when re-evaluating it has no
    /// side effects, so a non-repeatable target (an index/deref reached through a call) is a clear
    /// deferred error rather than a silent double-eval.</summary>
    private CStmt SatCompoundAssign(Item targetItem, BinOp op, Item valueItem)
        => TryAssignComptimeVar(targetItem, op, valueItem, saturates: true)
           ?? RejectConstStore(targetItem) ?? new ExprStmt(SatCompoundAssignExpr(targetItem, op, valueItem));

    /// <summary>The <c>Assign</c> CExpr for a saturating compound assignment <c>x op|= y</c>
    /// (<c>x = ZigMath.Sat…(x, y)</c>), the core shared by the statement form (wrapped in an
    /// <see cref="ExprStmt"/>) and the <c>while (…) : (i +|= 1)</c> continue-expression.</summary>
    private CExpr SatCompoundAssignExpr(Item targetItem, BinOp op, Item valueItem)
    {
        var target = LowerExpr(targetItem);
        if (!IsPureReread(target))
        {
            throw new IrUnsupportedException(
                "a saturating compound assignment (`x op|= y`) to a target with side effects is not " +
                "supported yet — assign in two steps (`x = x op| y;`) with a simpler target");
        }
        GuardNo128Saturation(target.Type);
        // A shift's count is not the target's type, and may be any number.
        var value = op == BinOp.Shl ? LowerExpr(valueItem) : LowerExprSink(valueItem, target.Type);
        if (op != BinOp.Shl)
        {
            RejectOperands(op, targetItem, target, valueItem, value);
            value = CoerceToPeer(value, target.Type.Unqualified);
        }
        var call = new Call($"ZigMath.Sat{op}", WithWidth(target.Type.Unqualified, target, value)) { Type = target.Type };
        return new Assign(null, target, call) { Type = target.Type };
    }

    /// <summary>A comparison of two integers. zig compares the values, whatever their types: an <c>i32</c> of -1 is less than
    /// a <c>u32</c> of 1, where C would convert it to 4294967295. Two types that do not meet at one of them are compared in a
    /// signed type that holds both, or where the machine has none, the sign first. One that has the same answer for every
    /// value of a type (<see cref="CType.OnlyAnswer"/>) is that answer. Null when the operands meet, which C# then compares as
    /// it is.</summary>
    private CExpr? CompareIntegers(BinOp op, Item l, CExpr left, Item r, CExpr right)
    {
        if (op is not (BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge)) { return null; }
        var swapped = op switch { BinOp.Lt => BinOp.Gt, BinOp.Gt => BinOp.Lt, BinOp.Le => BinOp.Ge, BinOp.Ge => BinOp.Le, _ => op };
        bool? OnlyAnswer(BinOp seen, CExpr known, Item item, CExpr other) =>
            _ir.ConstEval128(known) is { } value && IsPureReread(other) && RuntimeIntegerOf(item, other) is { } type ? CType.OnlyAnswer(seen, value, type) : null;
        if ((OnlyAnswer(op, left, r, right) ?? OnlyAnswer(swapped, right, l, left)) is { } answer) { return new LitBool(answer) { Type = CType.Bool }; }

        if (ComparedType(l, left, right) is not { } lt || ComparedType(r, right, left) is not { } rt
            || lt.Signed == rt.Signed || CType.PeerInteger(lt, rt) is not null || lt.Bytes < 4 && rt.Bytes < 4)   // C# compares these in int
        {
            return null;
        }
        var (signed, unsigned) = lt.Signed ? (lt, rt) : (rt, lt);
        var bits = System.Math.Max(signed.Bits, unsigned.Bits + 1);
        CExpr Compared(BinOp by, CExpr a, CExpr b) => new Binary(by, a, b) { Type = CType.Int };
        if (bits > 64 && IsPureReread(left) && IsPureReread(right))
        {
            // A negative value is below every unsigned one, and any other compares as an unsigned one.
            var (number, other, seen) = lt.Signed ? (left, right, op) : (right, left, swapped);
            var magnitude = CType.IntegerOf(System.Math.Max(signed.Bytes, unsigned.Bytes) * 8, signed: false);
            var below = seen is BinOp.Ne or BinOp.Lt or BinOp.Le;
            return Compared(below ? BinOp.LogOr : BinOp.LogAnd,
                Compared(below ? BinOp.Lt : BinOp.Ge, number, IntLit(0)),
                Compared(seen, new Cast(magnitude, number) { Type = magnitude }, other));
        }
        if (bits > 128)
        {
            // Beyond every C# type: the runtime orders an Int128 against a UInt128.
            return Compared(op, new Call("ZigMath.Compare", new List<CExpr> { left, right }) { Type = CType.Int }, IntLit(0));
        }
        var both = CType.IntegerOf(bits <= 64 ? 64 : 128, signed: true);
        return Compared(op, new Cast(both, left) { Type = both }, new Cast(both, right) { Type = both });
    }

    /// <summary>The type an operand is compared at: its own, or for an untyped one the other's when that holds its value, else
    /// the narrowest that does (a -1 beside a <c>u32</c>).</summary>
    private CType.Prim? ComparedType(Item item, CExpr operand, CExpr other)
    {
        if (!IsUntypedInteger(item, operand)) { return IntegerTypeOf(operand.Type); }
        if (IntegerTypeOf(other.Type) is not { } type || _ir.ConstEval128(operand) is not { } value) { return null; }
        return type.Holds(value) ? type : CType.IntegerFitting(value, value);
    }

    /// <summary>Lower a value-prefix unary op. <c>!x</c> yields an int (the backend
    /// renders it 0/1), and so does <c>~x</c> of a <c>bool</c>, which is the same; <c>-x</c> and <c>~x</c> are of the operand's
    /// type, as zig promotes nothing: <c>~@as(u8, 1)</c> is 254, not C#'s <c>int</c> -2.</summary>
    private CExpr Pre(UnOp op, Item operandItem)
    {
        var operand = LowerExpr(operandItem);
        if (op == UnOp.LogNot || op == UnOp.BitNot && IsZigBoolValue(operand)) { return new Unary(UnOp.LogNot, operand) { Type = CType.Int }; }
        if (op == UnOp.Neg && RuntimeIntegerOf(operandItem, operand) is { Signed: false } unsigned)
        {
            RejectAtRuntime($"zig: negation of type '{MangleType(unsigned)}' (an unsigned integer has no negative values; `-%x` wraps)");
        }
        if (IntegerTypeOf(operand.Type) is { } t && !IsUntypedInteger(operandItem, operand))
        {
            // The complement of an unsigned value sets the bits its C# type has beyond the zig one; every other result fits.
            return Narrowed(new Unary(op, operand) { Type = t.Computed }, t, wraps: op == UnOp.BitNot && !t.Signed);
        }
        var type = CType.IntegerPromote(operand.Type);
        // zig negates a comptime_int exactly, where the unsigned type of a literal past i64's range would wrap it:
        // `-9223372036854775808` is the smallest i64.
        if (op == UnOp.Neg && IsComptimeIntOperand(operandItem, operand) && _ir.ConstEval128(operand) is { } positive
            && WideComptimeInt(-positive, type) is { } wide)
        {
            return wide;
        }
        return new Unary(op, operand) { Type = type };
    }

    // ---- builtins ----------------------------------------------------------

    /// <summary>Lower a two-operand Zig math builtin (<c>@min</c>/<c>@max</c>/<c>@rem</c>/<c>@divTrunc</c>/
    /// <c>@mod</c>/<c>@divFloor</c>) to a <c>ZigMath.&lt;helper&gt;&lt;T&gt;</c> call
    /// (<see cref="DotCC.Libc.ZigMath"/>) at the type the operands meet at; both are converted to it so C# infers
    /// the generic <c>T</c> and the op runs at the right width (evaluated once, as call arguments).</summary>
    private CExpr MathBin2(string helper, string zigName, IReadOnlyList<Item> bargs)
    {
        if (zigName is "@min" or "@max" && bargs.Count >= 2) { return MinOrMax(helper, bargs); }
        if (bargs.Count != 2)
        {
            throw new IrUnsupportedException(
                $"zig `{zigName}` expects (a, b); got {bargs.Count} argument(s)");
        }
        var a = LowerExpr(bargs[0]);
        var b = LowerExpr(bargs[1]);
        RejectOperands(BinOp.Div, bargs[0], a, bargs[1], b);
        var t = PeerNumber(bargs[0], a, bargs[1], b);
        // Two compile-time constants fold, so a quotient can size an array (`*const [@divExact(@typeInfo(T).int
        // .bits, 8)]u8` in std.mem.readInt): the same arithmetic ZigMath performs at runtime.
        if (_ir.ConstEval(a) is { } av && _ir.ConstEval(b) is { } bv && bv != 0)
        {
            long? folded = helper switch
            {
                "DivTrunc" => av / bv,
                "DivFloor" => (av / bv) - ((av % bv != 0) && ((av < 0) != (bv < 0)) ? 1 : 0),
                "Rem" => av % bv,
                "Mod" => ((av % bv) + bv) % bv,
                _ => null,
            };
            if (folded is { } f) { return PeerOf(bargs[0], a, bargs[1], b) is null ? IntegerLiteral(f, t) : OfDeclaredType(IntegerLiteral(f, t), t); }
        }
        return new Call($"ZigMath.{helper}", new List<CExpr> { CoerceToPeer(a, t), CoerceToPeer(b, t) }) { Type = t };
    }

    /// <summary>Lower <c>@min</c> or <c>@max</c> over two or more numbers. An integer result is of the narrowest type that
    /// holds every value it can have (<c>@min(x, 3)</c> of a <c>u5</c> is a <c>u2</c>), and the operands, of whatever types,
    /// are compared in one that holds them all. A comptime-known result is a comptime value: <c>@Int(s, @max(8,
    /// info.int.bits))</c> (std.fmt.parseIntWithSign) needs its width during lowering.</summary>
    private CExpr MinOrMax(string helper, IReadOnlyList<Item> bargs)
    {
        var operands = bargs.Select(LowerExpr).ToList();
        CExpr Joined(CType at) => operands.Skip(1).Aggregate(CoerceToPeer(operands[0], at),
            (acc, o) => new Call($"ZigMath.{helper}", new List<CExpr> { acc, CoerceToPeer(o, at) }) { Type = at });

        if (operands.Any(o => IntegerTypeOf(o.Type) is null))
        {
            var number = Enumerable.Range(1, operands.Count - 1).Aggregate((Item: bargs[0], Value: operands[0]),
                (acc, i) => PeerNumber(acc.Item, acc.Value, bargs[i], operands[i]).Equals(acc.Value.Type.Unqualified) ? acc : (bargs[i], operands[i]));
            return Joined(number.Value.Type.Unqualified);
        }

        var untyped = Enumerable.Range(0, operands.Count).All(i => IsUntypedInteger(bargs[i], operands[i]));
        var bounds = operands.Select(o => _ir.ConstEval128(o) is { } known ? (Min: known, Max: known) : IntegerTypeOf(o.Type)?.Range ?? default).ToList();
        var (least, greatest) = (bounds.Min(b => b.Min), bounds.Max(b => b.Max));
        var (min, max) = helper == "Min" ? (least, bounds.Min(b => b.Max)) : (bounds.Max(b => b.Min), greatest);
        // A u128's upper half is beyond what a bound can say.
        var full = operands.Any(o => o.Type.Unqualified is CType.Prim { IsUInt128: true });
        CType.Prim Fitting(System.Int128 lo, System.Int128 hi) => full && hi == System.Int128.MaxValue ? (CType.Prim)CType.UInt128 : CType.IntegerFitting(lo, hi);
        if (min == max && bounds.All(b => b.Min == b.Max)) { return IntegerLiteral(min, untyped ? CType.UsualArithmetic(operands[0].Type, operands[1].Type) : Fitting(min, max)); }
        if (full && least < 0) { throw new IrUnsupportedException("zig: `@min` / `@max` of an i128 and a u128 is not supported yet: no C# type holds both"); }
        // Compared in the type that the operands meet at, or else in a wider one that holds them all.
        var common = operands.Select(o => IntegerTypeOf(o.Type)).OfType<CType.Prim>().Where(t => t.Holds(least) && t.Holds(greatest)).OrderBy(t => t.Bits).FirstOrDefault()
            ?? Fitting(least, greatest).Computed;
        var result = Fitting(min, max);
        var joined = Joined(common);
        return result.Equals(common) ? joined : new Cast(result, joined) { Type = result, InRange = true };
    }

    /// <summary>Lower a two-operand overflow-detecting builtin (<c>@addWithOverflow</c>/
    /// <c>@subWithOverflow</c>/<c>@mulWithOverflow</c>) to a <c>ZigMath.&lt;helper&gt;&lt;T&gt;</c> call
    /// (<see cref="DotCC.Libc.ZigMath"/>) returning Zig's <c>struct { T, u1 }</c>, modeled as a
    /// <c>CType.Tuple([T, u1])</c> so it destructures / indexes through the existing tuple path. Both
    /// operands are converted to the type they meet at (evaluated once, as call arguments). A 128-bit pair takes the
    /// runtime's exact BigInteger overloads (task #214), since no primitive accumulator is wider.</summary>
    private CExpr OverflowBin(string helper, string zigName, IReadOnlyList<Item> bargs)
    {
        if (bargs.Count != 2)
        {
            throw new IrUnsupportedException($"zig `{zigName}` expects (a, b); got {bargs.Count} argument(s)");
        }
        var a = LowerExpr(bargs[0]);
        var b = LowerExpr(bargs[1]);
        RejectOperands(BinOp.Add, bargs[0], a, bargs[1], b);
        var t = PeerNumber(bargs[0], a, bargs[1], b);
        if (HasNoBits(t)) { return NoOverflow(t, a, b); }
        return new Call($"ZigMath.{helper}", WithWidth(t, CoerceToPeer(a, t), CoerceToPeer(b, t))) { Type = WithOverflowBit(t) };
    }

    /// <summary>Whether <paramref name="t"/> is zig's <c>u0</c>.</summary>
    private static bool HasNoBits(CType t) => t.Unqualified is CType.Prim { Integer: true, Bits: 0 };

    /// <summary>An overflow builtin over <c>u0</c>, whose one value cannot overflow: the operands are evaluated, and the
    /// tuple holds no first element (a helper would return one).</summary>
    private static CExpr NoOverflow(CType t, CExpr a, CExpr b)
    {
        var value = new CommaOp(new List<CExpr> { a, b, new LitInt("0", 0) { Type = t } }) { Type = t };
        var type = WithOverflowBit(t);
        // The cast narrows the literal to the flag's C# type, which a tuple's constructor does not do for it.
        var flag = type.Elements[1];
        var none = new Cast(flag, new LitInt("0", 0) { Type = CType.IntegerOf(32, signed: true) }) { Type = flag };
        return new TupleNew(new List<CExpr> { value, none }, type) { Type = type };
    }

    /// <summary>The <c>struct { T, u1 }</c> an overflow-detecting builtin yields.</summary>
    private static CType.Tuple WithOverflowBit(CType t) => new(new List<CType> { t, CType.IntegerOf(1, signed: false) });

    /// <summary>Lower <c>@shlWithOverflow(value, shift)</c>: like <see cref="OverflowBin"/>, but the
    /// second operand is a shift COUNT (Zig's small <c>Log2(T)</c>), converted to <c>int</c>, not a
    /// peer of the value. The result type is <c>struct { T, u1 }</c> over the value's type.</summary>
    private CExpr OverflowShl(string zigName, IReadOnlyList<Item> bargs)
    {
        if (bargs.Count != 2)
        {
            throw new IrUnsupportedException($"zig `{zigName}` expects (value, shift); got {bargs.Count} argument(s)");
        }
        var value = LowerExpr(bargs[0]);
        if (IntegerTypeOf(value.Type) is not { } t)
        {
            throw new IrUnsupportedException($"zig `{zigName}` expects an integer value operand, got {value.Type.Describe()}");
        }
        var shift = new Cast(CType.Int, LowerExpr(bargs[1])) { Type = CType.Int };
        if (HasNoBits(t)) { return NoOverflow(t, value, shift); }
        return new Call("ZigMath.ShlWithOverflow", WithWidth(t, value, shift)) { Type = WithOverflowBit(t) };
    }

    /// <summary>A bit-count builtin (<c>@popCount</c>/<c>@clz</c>/<c>@ctz</c>) → <c>ZigMath.&lt;helper&gt;</c>, or its literal
    /// when the operand is compile-time-known. That fold is what lets a comptime computation use one:
    /// <c>std.math.Log2Int</c>'s <c>const log2_bits = 16 - @clz(bits - 1);</c> sizes the type it returns. Both count within
    /// the operand's type (<c>@clz(@as(u5, 5))</c> is 2, <c>@ctz</c> of a zero <c>u5</c> is 5, task #101), and the count is a
    /// <c>std.math.Log2IntCeil</c> of it: the bits that hold the width itself, so a <c>u3</c>'s is a <c>u2</c> (task
    /// #102).</summary>
    private CExpr FoldBitCount(string helper, Item argItem)
    {
        var arg = LowerExpr(argItem);
        if (IntegerTypeOf(arg.Type) is not { } t) { return new Call("ZigMath." + helper, new List<CExpr> { arg }) { Type = CType.Int }; }
        var countType = CType.IntegerOf(BitLength((ulong)t.Bits), signed: false);
        var width = t.Bits;
        if (_ir.ConstEval(arg) is { } v && width <= 64)
        {
            var bits = (ulong)CType.UnsignedOf(t).Wrap(v);
            var n = helper switch
            {
                "PopCount" => BitOperations.PopCount(bits),
                "Clz"      => width - BitLength(bits),
                _          => bits == 0 ? width : BitOperations.TrailingZeroCount(bits),
            };
            return IntegerLiteral(n, countType);
        }
        // The C# type a negative number is carried in repeats its sign beyond the zig type's bits.
        if (t is { Signed: true, FillsStorage: false }) { arg = new Cast(CType.UnsignedOf(t), arg) { Type = CType.UnsignedOf(t) }; }
        CExpr count = new Call("ZigMath." + helper, new List<CExpr> { arg }) { Type = CType.Int };
        if (!t.FillsStorage)
        {
            count = helper switch
            {
                "Clz" => new Binary(BinOp.Sub, count, IntLit(t.Bytes * 8 - width)) { Type = CType.Int },
                "Ctz" => new Call("System.Math.Min", new List<CExpr> { count, IntLit(width) }) { Type = CType.Int },
                _ => count,
            };
        }
        return Narrowed(count, countType, wraps: false);
    }

    /// <summary>The number of bits it takes to write <paramref name="value"/>, 0 for 0.</summary>
    private static int BitLength(ulong value) => 64 - BitOperations.LeadingZeroCount(value);

    /// <summary>Validate + return the single integer argument of a bit-count builtin
    /// (<c>@popCount</c>/<c>@clz</c>/<c>@ctz</c>), a clear arity error otherwise.</summary>
    private static Item BitCountArg(string zigName, IReadOnlyList<Item> bargs)
        => bargs.Count == 1
            ? bargs[0]
            : throw new IrUnsupportedException($"zig `{zigName}` expects (integer); got {bargs.Count} argument(s)");

    // ---- what zig refuses --------------------------------------------------

    /// <summary>Refuse what zig refuses of a value that only the running program knows. A function that only ever runs while
    /// compiling knows its values, which then decide by themselves, and zig does not look at one that nothing calls. So the
    /// error is that of the function, for a runtime call that reaches it or a pointer that may
    /// (<see cref="CheckComptimeReturnsAtRuntime"/>).</summary>
    private void RejectAtRuntime(string error)
    {
        if (_currentFnSym is not { } fn) { throw new CompileException(error); }
        _runtimeErrors.TryAdd(fn, error);
    }

    /// <summary>Reject, as zig does, two operands that an operator does not take together: a constant that the other's type
    /// cannot hold, or a signed and an unsigned integer of which neither type holds the other.</summary>
    private void RejectOperands(BinOp op, Item l, CExpr left, Item r, CExpr right)
    {
        RejectUnrepresentableOperand(op, l, left, r, right);
        RejectIncompatiblePeers(op, l, left, r, right);
    }

    /// <summary>zig's rule for <c>/</c> and <c>%</c> (task #98): on a SIGNED integer (and, for <c>%</c>, a float) whose
    /// operands are not both comptime-known the operator is ambiguous about rounding, so zig rejects it ("signed integers
    /// must use @divTrunc, @divFloor, or @divExact"; "... must use @rem or @mod"). An unsigned operand, a comptime_int, a
    /// comptime context and two comptime-known operands are all fine. <paramref name="peer"/> is the operands' integer type,
    /// null when they have none.</summary>
    private void CheckZigDivision(BinOp op, CExpr left, CExpr right, CType? peer)
    {
        if (_comptimeDepth > 0) { return; }
        peer ??= (left is LitInt && right is not LitInt ? right.Type : left.Type).Unqualified;
        var signedInt = peer is CType.Prim { Integer: true, Signed: true, IsComptimeInt: false };
        var isFloat = peer is CType.Prim { Integer: false } or CType.Float128Type;
        if (!signedInt && !(op == BinOp.Mod && isFloat) || IsComptimeKnown(left) && IsComptimeKnown(right)) { return; }
        throw new CompileException(op == BinOp.Div
            ? $"zig: division with '{peer.Describe()}' operands: signed integers must use @divTrunc, @divFloor, or @divExact"
            : $"zig: remainder division with '{peer.Describe()}' operands: signed integers and floats must use @rem or @mod");
    }

    /// <summary>Whether a value is known at compile time, so zig decides about it by the value and not by its type.</summary>
    private bool IsComptimeKnown(CExpr e) => e is ComptimeFold || _ir.ConstEval(e) is not null;

    /// <summary>zig's peer type resolution for an arithmetic or bitwise operator (task #158): a signed and an unsigned
    /// RUNTIME integer combine only when the signed type holds every value of the unsigned one, so <c>i32 + u8</c> is an
    /// <c>i32</c> but <c>i16 + usize</c> and <c>i16 - u16</c> are "incompatible types". A comparison is not resolved
    /// that way (<see cref="CompareIntegers"/>), nor is a shift; a comptime-known operand coerces to its peer.</summary>
    private void RejectIncompatiblePeers(BinOp op, Item l, CExpr left, Item r, CExpr right)
    {
        if (_comptimeDepth > 0 || op is not (BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Mod
                or BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor)
            || RuntimeIntegerOf(l, left) is not { } lt || RuntimeIntegerOf(r, right) is not { } rt || CType.PeerInteger(lt, rt) is not null)
        {
            return;
        }
        RejectAtRuntime(
            $"zig: incompatible types: '{MangleType(lt)}' and '{MangleType(rt)}' "
            + "(a signed and an unsigned integer combine only when the signed type holds every unsigned value; cast one with @intCast / @as)");
    }

    /// <summary>The type of a runtime integer, or null when the value is untyped, known at compile time, no integer, or of a
    /// type that is not certain: a wrong answer here refuses a valid program.</summary>
    private CType.Prim? RuntimeIntegerOf(Item item, CExpr lowered)
    {
        if (_comptimeDepth > 0 || IntegerTypeOf(lowered.Type) is not { IsComptimeInt: false } t
            || IsUntypedInteger(item, lowered) || IsComptimeKnown(lowered) || !IsRuntimeValue(lowered))
        {
            return null;
        }
        return t.Name is "int" or "long" or "__int128" && !SpellsItsType(item, lowered) ? null : t;
    }

    /// <summary>Whether a value is certainly one that only the running program has: it comes from a call, a variable, a
    /// parameter or a capture. Any other zig may know while it compiles, also where dotcc does not work it out (an element of a
    /// constant array), and zig asks of a value it knows whether it fits, not of its type.</summary>
    private bool IsRuntimeValue(CExpr? value) => value switch
    {
        not null when _inlinedConstants.Contains(value) => false,
        VarRef { Sym: var name } => IsRuntimeName(name),
        Call call => call.CalleeSym is { } fn && !_zigInlineFns.Contains(fn) || call.Args.Any(IsRuntimeValue),
        IndirectCall or ZigListCall or AllocCall or ReallocCall or CreateCall => true,
        Paren p => IsRuntimeValue(p.Inner),
        Unary u => IsRuntimeValue(u.Operand),
        Cast c => IsRuntimeValue(c.Operand),
        BitCast c => IsRuntimeValue(c.Operand),
        Binary b => IsRuntimeValue(b.Left) || IsRuntimeValue(b.Right),
        CondExpr c => IsRuntimeValue(c.Cond) || IsRuntimeValue(c.Then) || IsRuntimeValue(c.Else),
        SwitchExpr s => IsRuntimeValue(s.Subject) || s.Arms.Any(a => IsRuntimeValue(a.Value)),
        Member m => IsRuntimeValue(m.Base),
        DotCC.Ir.Index i => IsRuntimeValue(i.Base) || IsRuntimeValue(i.Idx),
        TupleIndex t => IsRuntimeValue(t.Tuple),
        StructInit s => s.Members.Any(m => IsRuntimeValue(m.Value)),
        TupleNew t => t.Elements.Any(IsRuntimeValue),
        StackArray a => a.Elems.Any(IsRuntimeValue),
        ArrayValue a => a.Elems.Any(IsRuntimeValue),
        SliceNew s => IsRuntimeValue(s.Ptr) || IsRuntimeValue(s.Len),
        NullCoalesce n => IsRuntimeValue(n.Left) || IsRuntimeValue(n.Right),
        ZigTry t => IsRuntimeValue(t.Inner),
        ZigCatch c => IsRuntimeValue(c.Union) || IsRuntimeValue(c.Fallback),
        _ => false,
    };

    /// <summary>Whether a name stands for something that only the running program has. A constant is what its initializer is, and
    /// one of a file or a container is always known.</summary>
    private bool IsRuntimeName(Symbol name)
    {
        if (_runtimeNames.TryGetValue(name, out var runtime)) { return runtime; }
        if (name.IsGlobal) { return !IsConstBinding(name); }
        if (name.IsConstexpr || _unfoldedConstInits.ContainsKey(name) || _untypedTemps.Contains(name)) { return false; }
        return !_constLocalValues.TryGetValue(name, out var value) || (_runtimeNames[name] = IsRuntimeValue(value));
    }

    /// <summary>The value of a constant declared with a type, as it is written out where its name is read. A <c>null</c> of an
    /// optional type is that optional, not the bare <c>null</c>, which is another value at a <c>?E!?u8</c>. An integer takes
    /// the type along: a literal is a plain <c>int</c> at every integer type, which is all that a store needs, but a reader
    /// has only the value to go by (<c>limits.max +% 100</c> wraps in the <c>u8</c> that <c>max</c> is). In the three types
    /// that carry a <c>comptime_int</c> too, a cast to the type it has already says that it is declared. So it does of an
    /// <c>f64</c>, whose bare literal is an untyped float.</summary>
    private CExpr OfDeclaredType(CExpr value, CType? declared)
    {
        if (declared?.Unqualified is CType.Optional && Unparen(value) is NullPtr) { return new DefaultLit { Type = declared }; }
        if (declared?.Unqualified == CType.Double && IsUntypedFloat(value)) { return new Cast(CType.Double, value) { Type = CType.Double }; }
        if (IntegerTypeOf(declared) is not { IsComptimeInt: false } type || IntegerTypeOf(value.Type) is null) { return value; }
        if (_ir.ConstEval128(value) is { } known && type.Holds(known)) { value = IntegerLiteral(known, type); }
        var same = value.Type.Unqualified.Equals(type);
        return same && type.Name is not ("int" or "long" or "__int128") ? value : new Cast(type, value) { Type = type, InRange = true, UndoesPromotion = same };
    }

    /// <summary>Whether <paramref name="name"/> is a top-level integer constant of this module that has a declared type, itself
    /// or the one it is another name for. The <paramref name="recorded"/> value of a constant does not say.</summary>
    private bool IsDeclaredInteger(string name, CExpr recorded)
    {
        if (IntegerTypeOf(recorded.Type) is null) { return false; }
        for (var hops = 0; hops < MaxAliasHops; hops++)
        {
            if (_lazyValueConsts.TryGetValue(name, out var constant)) { return constant.typeItem is not null; }
            if (!_declAliases.TryGetValue(name, out var target) || target.Content is not Zig.Ident { Arg0: var next }) { return false; }
            name = Tok(next);
        }
        return false;
    }

    /// <summary>What a name or a path stands for. One that is no read of a variable or a field is a constant of a container or
    /// a file, written out where it is named: known while compiling, whatever it is made of (a call that zig runs then).</summary>
    private CExpr NamedValue(CExpr value)
    {
        if (value is not (VarRef or Member) && IsRuntimeValue(value)) { _inlinedConstants.Add(value); }
        return value;
    }

    /// <summary>The values <see cref="NamedValue"/> has found to be constants.</summary>
    private readonly HashSet<CExpr> _inlinedConstants = new(ReferenceEqualityComparer.Instance);

    /// <summary>What <see cref="IsRuntimeName"/> has found out, since constants are made of constants, and what it is told of a
    /// name that no initializer explains (the capture of an unrolled loop).</summary>
    private readonly Dictionary<Symbol, bool> _runtimeNames = new();

    /// <summary>Whether an expression is of a kind that <see cref="SpellsItsType"/> can say yes to.</summary>
    private static bool MaySpell(Item item) => item.Content switch
    {
        Zig.Grouped g => MaySpell(g.Arg1),
        Zig.BuiltinCall b when Tok(b.Arg0) == "@as" => true,
        Zig.Ident or Zig.Field or Zig.Index or Zig.Deref or Zig.Unwrap or Zig.CallArgs => true,
        _ => TypedByOperands(item).Count > 0,
    };

    /// <summary>The operands of an operator or a builtin whose result has the type that they, or one of them, have. Empty for any
    /// other expression.</summary>
    private static IReadOnlyList<Item> TypedByOperands(Item item) => item.Content switch
    {
        Zig.Add a => [a.Arg0, a.Arg2],
        Zig.Sub a => [a.Arg0, a.Arg2],
        Zig.Mul a => [a.Arg0, a.Arg2],
        Zig.DivOp a => [a.Arg0, a.Arg2],
        Zig.ModOp a => [a.Arg0, a.Arg2],
        Zig.AddWrap a => [a.Arg0, a.Arg2],
        Zig.SubWrap a => [a.Arg0, a.Arg2],
        Zig.MulWrap a => [a.Arg0, a.Arg2],
        Zig.AddSat a => [a.Arg0, a.Arg2],
        Zig.SubSat a => [a.Arg0, a.Arg2],
        Zig.MulSat a => [a.Arg0, a.Arg2],
        Zig.BitAnd a => [a.Arg0, a.Arg2],
        Zig.BitOr a => [a.Arg0, a.Arg2],
        Zig.BitXor a => [a.Arg0, a.Arg2],
        Zig.Shl a => [a.Arg0],
        Zig.ShlSat a => [a.Arg0],
        Zig.Shr a => [a.Arg0],
        Zig.PreNeg p => [p.Arg1],
        Zig.PreNegWrap p => [p.Arg1],
        Zig.PreBitNot p => [p.Arg1],
        Zig.BuiltinCall { Arg2: not null } b when Tok(b.Arg0) is "@divTrunc" or "@divFloor" or "@divExact" or "@mod" or "@rem" or "@min" or "@max" or "@byteSwap" or "@bitReverse"
                or "@abs" or "@sqrt" or "@sin" or "@cos" or "@tan" or "@exp" or "@exp2" or "@log" or "@log2" or "@log10" or "@floor" or "@ceil" or "@trunc" or "@round"
            => Flatten(b.Arg2),
        _ => [],
    };

    /// <summary>Whether the source spells a number's type. C's <c>int</c>, <c>long</c> and <c>__int128</c> are zig's
    /// <c>i32</c>, <c>i64</c> and <c>i128</c>, but they carry a <c>comptime_int</c> too, also one that control flow picks when
    /// the program runs, as a <c>double</c> carries a <c>comptime_float</c>. So a value of these four is only taken for typed where
    /// a declaration says so.</summary>
    private bool SpellsItsType(Item item, CExpr lowered)
    {
        while (lowered is Paren p) { lowered = p.Inner; }
        if (lowered is Cast) { return true; }   // to this very type: spelled in the source, or by OfDeclaredType
        while (item.Content is Zig.Grouped inner) { item = inner.Arg1; }
        // The type of an operator is the one of the operand that gave it. An operand of a kind that never spells one is not
        // looked at, which would lower it again.
        bool Gives(Item operand) => MaySpell(operand) && LoweringOf(operand) is var value && value.Type.Unqualified.Equals(lowered.Type.Unqualified) && SpellsItsType(operand, value);
        return item.Content switch
        {
            Zig.Ident => lowered is VarRef { Sym: var s } && (s.Kind == SymKind.Param || s.IsGlobal || _annotatedLocals.Contains(s) || _typedLocals.Contains(s)),
            Zig.Field => lowered is Member m && !IsAnonymousStruct(m.Base.Type),
            Zig.Index or Zig.Deref or Zig.Unwrap => lowered is not TupleIndex,
            Zig.CallArgs => lowered is Call { CalleeSym: not null },
            Zig.BuiltinCall b when Tok(b.Arg0) == "@as" => true,
            _ => TypedByOperands(item).Any(Gives),
        };
    }

    /// <summary>Refuse, as zig does, a number at a place of a number type that does not hold it (tasks #112, #165, #167). One
    /// that the compiler knows is judged by its value: <c>const s: u8 = 300;</c> is "type 'u8' cannot represent integer value
    /// '300'". One that only the running program has is judged by its type, which has to widen into the place's
    /// (<see cref="WidensNumber"/>): <c>fn f(x: u16) u8 { return x; }</c> is "expected type 'u8', found 'u16'". Dotcc had
    /// truncated both silently.</summary>
    /// <param name="place">The type of the place, a number or what holds one.</param>
    /// <param name="source">What the value was lowered from. Without it only a known value is judged.</param>
    private void RejectOtherNumber(CExpr value, CType place, Item? source)
    {
        var held = HeldBy(place);
        var integer = IntegerTypeOf(held);
        if (integer is { IsComptimeInt: true } || held.Unqualified is CType.Prim { Name: "char" }) { return; }
        if (IntegerTypeOf(value.Type) is null)
        {
            if (integer is not null && _ir.EvalComptimeValue(value) is IrModule.CtFloat { Value: var real }) { RejectUnfit(integer, real); }
            // At an `f32` an `f64` may be an untyped float that nothing here tells from one: a wrong answer refuses a valid
            // program. An integer takes neither.
            else if (IsRuntimeValue(value) && !WidensNumber(value.Type, held)
                     && (integer is not null || value.Type.Unqualified != CType.Double || source is not null && SpellsItsType(source, value)))
            {
                RejectAtRuntime(Expected(place, ZigName(value.Type)));
            }
        }
        else if (_ir.ConstEval128(value) is { } known)
        {
            if (integer is not null) { RejectUnfit(integer, known); }
            else if (FloatPrecision(held) is { } bits && SignificantBits(known) > bits) { throw Unrepresentable(held, known); }
        }
        else if (source is not null && RuntimeIntegerOf(source, value) is { } type && !WidensNumber(type, held)) { RejectAtRuntime(Expected(place, ZigName(type))); }
    }

    /// <summary>The bits from the first to the last that is set in <paramref name="value"/>, or in what it is the negative of:
    /// those that a float needs to hold it exactly.</summary>
    private static int SignificantBits(System.Int128 value)
    {
        var magnitude = value < 0 ? unchecked((System.UInt128)(-value)) : (System.UInt128)value;
        return magnitude == 0 ? 0 : 128 - (int)(System.UInt128.LeadingZeroCount(magnitude) + System.UInt128.TrailingZeroCount(magnitude));
    }

    /// <summary>Reject a value the compiler knows that <paramref name="type"/> cannot hold. The upper half of a <c>u128</c> is
    /// beyond what dotcc evaluates in.</summary>
    private static void RejectUnfit(CType.Prim type, System.Int128 value)
    {
        if (!type.Holds(value) && !type.IsUInt128) { throw Unrepresentable(type, value); }
    }

    /// <summary>Reject a float that the compiler knows at an integer's place, unless it is a whole number that
    /// <paramref name="type"/> holds: <c>2.0</c> is a <c>u8</c>, and <c>1.5</c> is none.</summary>
    private static void RejectUnfit(CType.Prim type, double value)
    {
        if (double.IsFinite(value) && !double.IsInteger(value))
        {
            throw new CompileException($"zig: fractional component prevents float value '{value.ToString("R", CultureInfo.InvariantCulture)}' from coercion to type '{ZigName(type)}'");
        }
        // The first whole number past the type's last one is a power of two, which a float has exactly.
        var end = System.Math.Pow(2, type.Signed ? type.Bits - 1 : type.Bits);
        if (!(value < end && value >= (type.Signed ? -end : 0)))
        {
            throw new CompileException($"zig: float value '{value.ToString("0", CultureInfo.InvariantCulture)}' cannot be stored in integer type '{ZigName(type)}'");
        }
    }

    /// <summary>zig's error for a comptime-known <paramref name="value"/> outside the range of
    /// <paramref name="type"/>.</summary>
    private static CompileException Unrepresentable(CType type, System.Int128 value, string why = "") =>
        new($"zig: type '{ZigName(type)}' cannot represent integer value '{value}'{why}");

    /// <summary>Reject, as zig does, a comptime-known operand its operator's type cannot hold (task #91): a literal shift
    /// amount that does not fit <c>Log2Int</c> of the shifted operand (<c>~@as(u64, 0) &gt;&gt; 88</c>: "type 'u6' cannot represent
    /// integer value '88'"), and an untyped integer outside the range of its typed peer (<c>@intFromBool(b) * 10</c>: "type
    /// 'u1' cannot represent integer value '10'").</summary>
    private void RejectUnrepresentableOperand(BinOp op, Item l, CExpr left, Item r, CExpr right)
    {
        static Item Bare(Item item) { while (item.Content is Zig.Grouped g) { item = g.Arg1; } return item; }
        if (op is BinOp.Shl or BinOp.Shr)
        {
            // Only a LITERAL amount is checked: a typed one (std.math.rotl's `1 +% ~ar`, `ar: Log2Int(T)`) fits by construction.
            if (IsUntypedInteger(l, left) || IntegerTypeOf(left.Type) is not { IsComptimeInt: false } shifted
                || Bare(r).Content is not Zig.IntLit || _ir.ConstEval(right) is not { } amount || amount >= 0 && amount < shifted.Bits)
            {
                return;
            }
            throw Unrepresentable(CType.IntegerOf(BitLength((ulong)(shifted.Bits - 1)), signed: false), amount,
                $" (a shift of a {shifted.Bits}-bit operand takes an amount below {shifted.Bits})");
        }
        if (op is not (BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Mod or BinOp.BitAnd or BinOp.BitOr or BinOp.BitXor)) { return; }
        foreach (var (literalItem, literal, peerItem, peer) in new[] { (r, right, l, left), (l, left, r, right) })
        {
            if (IsUntypedItem(literalItem) && _ir.ConstEval128(literal) is { } value && !IsUntypedInteger(peerItem, peer)
                && IntegerTypeOf(peer.Type) is { IsComptimeInt: false } type && !type.Holds(value))
            {
                throw Unrepresentable(type, value);
            }
        }
    }
}
