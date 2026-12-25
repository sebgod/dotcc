#nullable enable

using System;
using System.Globalization;
using BigInteger = System.Numerics.BigInteger;

namespace DotCC.Ir;

/// <summary>The integer types and their rules, in one place: which widths are one type, which values a type holds and what a
/// conversion makes of the others, and which type two operands meet at. C and zig share the types, their values and the
/// conversions. They differ in how operands widen, so each has its own rules for that.</summary>
public abstract partial record CType
{
    // ---- the types -------------------------------------------------------

    /// <summary>The integer type of <paramref name="bits"/> bits. Where C has a type of that width it is that type, so
    /// zig's <c>u8</c> and C's <c>unsigned char</c> are one; any other width is a type of its own, named as zig spells it
    /// (<c>u21</c>). One of more than 128 bits is a type to compute with (<c>Log2Int(u384)</c>), which no target has values
    /// of, and <c>u0</c> has the one value 0.</summary>
    public static Prim IntegerOf(int bits, bool signed) => (Prim)(bits switch
    {
        8 => signed ? SChar : UChar,
        16 => signed ? Short : UShort,
        32 => signed ? Int : UInt,
        64 => signed ? Long : ULong,
        128 => signed ? Int128 : UInt128,
        >= 1 or 0 when bits > 0 || !signed => new Prim((signed ? "i" : "u") + bits.ToString(CultureInfo.InvariantCulture), bits, true, signed),
        _ => throw new ArgumentOutOfRangeException(nameof(bits), bits, "an integer type has a bit for its sign and none less than 0"),
    });

    /// <summary>The integer type of <paramref name="t"/>'s width without a sign, for <c>@abs</c> and wherever only the bits
    /// count.</summary>
    public static Prim UnsignedOf(Prim t) => t switch
    {
        { Signed: false } => t,
        { Name: "long long" } => (Prim)ULongLong,
        _ => IntegerOf(t.Bits, signed: false),
    };

    public sealed partial record Prim
    {
        /// <summary>The bytes a value takes in memory: its bits, in the smallest machine size that holds them.</summary>
        public int Bytes => Bits switch { <= 8 => 1, <= 16 => 2, <= 32 => 4, <= 64 => 8, _ => (Bits + 127) / 128 * 16 };

        /// <summary>Whether the type has every bit of the memory it takes, as C's standard types do. A <c>u5</c> has five
        /// of its byte's eight, so an operation on the byte can leave the type.</summary>
        public bool FillsStorage => Bits == Bytes * 8 || Name == "_Bool";

        /// <summary>The type a machine computes in for this one: <c>int</c> for a type stored in fewer bytes (C's
        /// promotions, which C# makes too), else the standard type of its size.</summary>
        public Prim Computed => Bytes < 4 ? (Prim)Int : FillsStorage ? this : IntegerOf(Bytes * 8, Signed);

        // ---- which values an integer type holds ------------------------------

        /// <summary>The least and the greatest value of this integer type, as far as an <see cref="System.Int128"/>
        /// reaches: the upper half of a <c>u128</c> is out of its range.</summary>
        public (System.Int128 Min, System.Int128 Max) Range => Signed
            ? Bits >= 128 ? (System.Int128.MinValue, System.Int128.MaxValue)
                          : (-(System.Int128.One << (Bits - 1)), (System.Int128.One << (Bits - 1)) - 1)
            : (System.Int128.Zero, Bits >= 127 ? System.Int128.MaxValue : (System.Int128.One << Bits) - 1);

        /// <summary>Whether <paramref name="value"/> is a value of this integer type.</summary>
        public bool Holds(System.Int128 value) => value >= Range.Min && value <= Range.Max;

        /// <summary>What a conversion to this integer type makes of <paramref name="value"/>: the value of this type that
        /// is equal to it modulo 2^<see cref="Bits"/>. That is C's conversion (C11 6.3.1.3; for a signed type, what every
        /// compiler does) and zig's <c>@truncate</c>. A <c>comptime_int</c> has no width, and a <c>_Bool</c> compares with
        /// 0 where it is converted, so neither changes the value.</summary>
        public System.Int128 Wrap(System.Int128 value)
        {
            if (IsComptimeInt || Name == "_Bool" || Bits >= 128) { return value; }
            var low = value & unchecked((System.Int128.One << Bits) - 1);
            return Signed && (low >> (Bits - 1)) != 0 ? unchecked(low - (System.Int128.One << Bits)) : low;
        }

        /// <summary>What <c>a op b</c> comes to in this type when it stops at the nearest value the type has, as zig's
        /// <c>+|</c>, <c>-|</c>, <c>*|</c> and <c>&lt;&lt;|</c> do. Null when that is in the upper half of a <c>u128</c>, which
        /// is out of an <see cref="System.Int128"/>'s reach.</summary>
        public System.Int128? Saturated(BinOp op, System.Int128 a, System.Int128 b) =>
            Exact(op, a, b) is { } exact && !(IsUInt128 && exact > System.Int128.MaxValue)
                ? (System.Int128)BigInteger.Clamp(exact, Range.Min, Range.Max)
                : null;

        /// <summary>What <c>a op b</c> comes to in this type when it wraps around, and whether it had to, as zig's
        /// <c>@addWithOverflow</c> and its kin report. Null as for <see cref="Saturated"/>.</summary>
        public (System.Int128 Value, bool Overflowed)? WithOverflow(BinOp op, System.Int128 a, System.Int128 b)
        {
            if (Exact(op, a, b) is not { } exact) { return null; }
            var low = (System.UInt128)(exact & System.UInt128.MaxValue);
            if (IsUInt128 && low > (System.UInt128)System.Int128.MaxValue) { return null; }
            var wrapped = Wrap(unchecked((System.Int128)low));
            return (wrapped, wrapped != exact);
        }

        /// <summary><c>a op b</c> with no type to hold it, since a product of two 64-bit values can be past an
        /// <see cref="System.Int128"/>. Null for a negative operand of an unsigned type, which is what the upper half of a
        /// <c>u128</c> looks like, and for a negative shift count.</summary>
        private BigInteger? Exact(BinOp op, System.Int128 a, System.Int128 b) => !Signed && a < 0 || (!Signed || op == BinOp.Shl) && b < 0 ? null : op switch
        {
            BinOp.Add => (BigInteger)a + b,
            BinOp.Sub => (BigInteger)a - b,
            BinOp.Mul => (BigInteger)a * b,
            BinOp.Shl => (BigInteger)a << (int)System.Int128.Min(b, 128),   // more takes any value but 0 out of every type, as 128 do
            _ => null,
        };

        /// <summary>Whether this is the 128-bit type whose upper half is out of an <see cref="System.Int128"/>'s reach, in which
        /// the compiler works.</summary>
        public bool IsUInt128 => Integer && !Signed && Bits == 128;
    }

    // ---- how operands widen: C -------------------------------------------

    /// <summary>The type that an operand of type <paramref name="t"/> has in an arithmetic
    /// expression, before any promotion: an enum is its underlying integer (C11 6.7.2.2p4), any
    /// other type itself.</summary>
    public static CType OperandType(CType t) => t.Unqualified is Enum e ? e.Underlying : t;

    /// <summary>C's integer promotions (§6.3.1.1): an integer type of rank below <c>int</c> (<c>char</c>, <c>short</c>,
    /// <c>_Bool</c> and their unsigned twins) promotes to <c>int</c>, which holds all its values. Anything else passes
    /// through. The type of unary <c>+ - ~</c>, and the first step of <see cref="UsualArithmetic"/>. C# promotes the same
    /// way, by the type a value is stored in, so a width that C has no type of (zig's <c>u21</c>) becomes the type it is
    /// computed in (<see cref="Prim.Computed"/>).</summary>
    public static CType IntegerPromote(CType t) =>
        OperandType(t) is var o && o.Unqualified is Prim { Integer: true } p && p.Computed is var computed && computed != p ? computed : o;

    /// <summary>The conversion rank of an integer type (C11 6.3.1.1): a wider type is above a narrower one, and of two as
    /// wide <c>long long</c> is above <c>long</c>.</summary>
    private static int Rank(Prim t) => t.Bits * 2 + (t.Name is "long long" or "unsigned long long" ? 1 : 0);

    /// <summary>C's usual arithmetic conversions (§6.3.1.8): the common type two arithmetic operands are converted to
    /// before a binary <c>+ - * / %</c>, bitwise <c>&amp; | ^</c>, or relational or equality operator applies. Derived from
    /// the operands' width, rank and sign; there is no per-type table. For a non-arithmetic operand the result is
    /// meaningless; callers resolve those (pointer arithmetic, the relational <c>int</c> result) before calling this, so it
    /// falls back to <see cref="Int"/>.</summary>
    public static CType UsualArithmetic(CType a, CType b)
    {
        (a, b) = (OperandType(a), OperandType(b));
        // A binary128 operand outranks every other arithmetic type (C23's `_Float128`, zig's `f128`).
        if ((a.Unqualified is Float128Type && b.Unqualified.IsArithmetic) || (b.Unqualified is Float128Type && a.Unqualified.IsArithmetic))
        {
            return Float128;
        }
        if (a.Unqualified is not Prim pa || b.Unqualified is not Prim pb) { return Int; }

        // A floating operand decides, the wider of two (double outranks float); an integer one takes no further part.
        if (!pa.Integer || !pb.Integer)
        {
            if (pa.Integer) { return pb; }
            if (pb.Integer) { return pa; }
            // C 6.3.1.8: long double outranks double (both 8 bytes here), so rank by name first.
            if (pa.Name == "long double") { return pa; }
            if (pb.Name == "long double") { return pb; }
            return pa.Bytes >= pb.Bytes ? pa : pb;
        }

        var x = (Prim)IntegerPromote(pa);
        var y = (Prim)IntegerPromote(pb);
        // Of one sign: the type of higher rank.
        if (x.Signed == y.Signed) { return Rank(x) >= Rank(y) ? x : y; }

        // Mixed signedness: the signed operand's type when it is wider, since it represents every value of the narrower
        // unsigned one; else the unsigned operand's, unless the signed one ranks above it (`unsigned long` beside
        // `long long`), which makes it the unsigned type of that rank.
        var (uns, sig) = x.Signed ? (y, x) : (x, y);
        return sig.Bits > uns.Bits ? sig : Rank(uns) >= Rank(sig) ? uns : UnsignedOf(sig);
    }

    // ---- how operands widen: zig -----------------------------------------

    /// <summary>zig's integer widening: a runtime integer goes into another integer type without a cast exactly when that
    /// type holds every value of its own. That is any type of the same sign at least as wide, and for an unsigned integer
    /// also a strictly wider signed one.</summary>
    public static bool Widens(Prim from, Prim to) =>
        from.Signed == to.Signed ? from.Bits <= to.Bits : to.Signed && from.Bits < to.Bits;

    /// <summary>zig's peer type of two integer operands: the one the other widens into. zig promotes nothing, so two
    /// <c>u8</c> meet at a <c>u8</c>. A <c>comptime_int</c> takes the other's type. Null when neither widens into the other,
    /// which zig calls incompatible types (<c>i16</c> beside <c>u16</c>).</summary>
    public static Prim? PeerInteger(Prim a, Prim b) =>
        a.IsComptimeInt || Widens(a, b) && !b.IsComptimeInt ? b
        : b.IsComptimeInt || Widens(b, a) ? a
        : null;

    /// <summary>What <c>known op x</c> comes to for every value <c>x</c> of <paramref name="type"/>, when that is one answer:
    /// 300 is above any <c>u8</c>, and 0 at most any unsigned integer. zig decides such a comparison while it compiles. Null
    /// when it depends on <c>x</c>.</summary>
    public static bool? OnlyAnswer(BinOp op, System.Int128 known, Prim type)
    {
        var (min, max) = type.Range;
        if (type.IsUInt128 && known >= 0) { return null; }   // its greatest value is out of reach
        bool? Alike(bool atMin, bool atMax) => atMin == atMax ? atMin : null;
        return op switch
        {
            BinOp.Eq => type.Holds(known) ? min == max ? true : null : false,
            BinOp.Ne => type.Holds(known) ? min == max ? false : null : true,
            BinOp.Lt => Alike(known < min, known < max),
            BinOp.Le => Alike(known <= min, known <= max),
            BinOp.Gt => Alike(known > min, known > max),
            BinOp.Ge => Alike(known >= min, known >= max),
            _ => null,
        };
    }

    /// <summary>The narrowest integer type that holds both <paramref name="min"/> and <paramref name="max"/>, as zig's
    /// <c>std.math.IntFittingRange</c> and the result of its <c>@min</c> and <c>@max</c> have it.</summary>
    public static Prim IntegerFitting(System.Int128 min, System.Int128 max)
    {
        static int Length(System.Int128 value) => 128 - (int)System.Int128.LeadingZeroCount(value);
        return min >= 0 ? IntegerOf(Length(max), signed: false) : IntegerOf(1 + Math.Max(Length(max < 0 ? ~max : max), Length(~min)), signed: true);
    }
}
