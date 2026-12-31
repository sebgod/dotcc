#nullable enable

using System;
using System.Runtime.CompilerServices;

namespace DotCC.Libc;

/// <summary>
/// The runtime backing for the Zig front-end's SATURATING arithmetic operators
/// (<c>+| -| *|</c> and their compound forms <c>+|= -|= *|=</c>; Milestone P, part 2), the
/// integer math builtins (<c>@min</c>/<c>@max</c>/<c>@rem</c>/<c>@divTrunc</c>/<c>@mod</c>/
/// <c>@divFloor</c>/<c>@popCount</c>/<c>@clz</c>/<c>@ctz</c>/<c>@byteSwap</c>/<c>@abs</c>), and the
/// overflow-detecting builtins (<c>@addWithOverflow</c>/<c>@subWithOverflow</c>/<c>@mulWithOverflow</c>/
/// <c>@shlWithOverflow</c>; road-to-zig-std B3). Auto-spliced into every emitted program (the <c>DotCC.Libc/*.cs</c>
/// <c>&lt;EmbeddedResource&gt;</c> glob) and compiled into <c>DotCC.Libc.dll</c> for the unit
/// tests, exactly like <see cref="Slice{T}"/> / <see cref="ErrUnion{T}"/> / the allocator types.
/// </summary>
/// <remarks>
/// <para>
/// Zig's <c>a +| b</c> clamps the true mathematical result to the operand type's range rather
/// than wrapping (<c>+%</c>) or trapping (plain <c>+</c>): <c>u8: 200 +| 100 == 255</c>,
/// <c>i8: 100 +| 100 == 127</c>, <c>i8: -100 -| 100 == -128</c>. The wrapping sibling lives in
/// the emitter (a truncating cast in the project's unchecked context); saturation needs a clamp,
/// which has no native C# operator, so it routes here.
/// </para>
/// <para>
/// <b>Design — exact-in-128-bit, then clamp.</b> Every integer type the Zig front-end produces is
/// at most 64-bit (<c>usize</c>→<c>ulong</c>; a <c>u5</c> is carried in a <c>byte</c>, with its own width as an argument), so
/// the true result of an add/sub/mul of two such operands always fits in a 128-bit accumulator
/// (the largest case, <c>ulong * ulong</c>, is below <see cref="System.UInt128"/>'s max). So each
/// operation widens both operands to <see cref="System.Int128"/> / <see cref="System.UInt128"/>,
/// performs the EXACT operation there (no overflow, no exceptions, no division-trap edge cases),
/// and clamps to <c>[T.MinValue, T.MaxValue]</c> before truncating back to <typeparamref name="T"/>.
/// This is branch-light and exception-free — unlike a <c>checked(…)</c>/<c>catch</c> form, the
/// saturating path costs nothing extra when no saturation occurs.
/// </para>
/// <para>
/// Signedness is read from <c>T.IsNegative(T.MinValue)</c> (true for a signed <typeparamref name="T"/>,
/// false for an unsigned one whose <c>MinValue</c> is <c>0</c>) — a per-instantiation constant the
/// JIT folds, so the dead branch is eliminated in the specialized body. Subtraction always uses the
/// SIGNED accumulator: its intermediate can be negative even for an unsigned <typeparamref name="T"/>
/// (<c>u8: 5 -| 10</c>), and a signed clamp with <c>lo == T.MinValue == 0</c> saturates that to
/// <c>0</c> correctly — whereas a <c>UInt128</c> subtraction would wrap to a huge value and
/// mis-saturate to the max.
/// </para>
/// </remarks>
public static class ZigMath
{
    /// <summary>Saturating add — <c>a +| b</c> clamped to <typeparamref name="T"/>'s range.</summary>
    public static T SatAdd<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? ClampSigned<T>(System.Int128.CreateTruncating(a) + System.Int128.CreateTruncating(b))
            : ClampUnsigned<T>(System.UInt128.CreateTruncating(a) + System.UInt128.CreateTruncating(b));

    /// <summary>Saturating subtract — <c>a -| b</c> clamped to <typeparamref name="T"/>'s range.
    /// Always evaluated in the signed accumulator (the difference can be negative even for an
    /// unsigned <typeparamref name="T"/>, whose <c>MinValue</c> of <c>0</c> is then the floor).</summary>
    public static T SatSub<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => ClampSigned<T>(System.Int128.CreateTruncating(a) - System.Int128.CreateTruncating(b));

    /// <summary>Saturating multiply — <c>a *| b</c> clamped to <typeparamref name="T"/>'s range.</summary>
    public static T SatMul<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? ClampSigned<T>(System.Int128.CreateTruncating(a) * System.Int128.CreateTruncating(b))
            : ClampUnsigned<T>(System.UInt128.CreateTruncating(a) * System.UInt128.CreateTruncating(b));

    /// <summary>Saturating shift left — <c>a &lt;&lt;| n</c> clamped to <typeparamref name="T"/>'s range: the exact
    /// <c>a * 2^n</c> where it fits, else the maximum (the minimum for a negative <paramref name="a"/>). The shift
    /// amount has a type of its own, as in zig (any unsigned integer).</summary>
    public static T SatShl<T, TShift>(T a, TShift n)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        where TShift : System.Numerics.IBinaryInteger<TShift>
    {
        if (T.IsZero(a) || TShift.IsZero(n)) { return a; }
        // An operand is at most 64 bits wide, so a shift of 64 or more leaves none of a non-zero one in range, and
        // any smaller one is exact in the 128-bit accumulator.
        var count = int.CreateSaturating(n);
        if (count >= 64) { return T.IsNegative(a) ? T.MinValue : T.MaxValue; }
        return T.IsNegative(T.MinValue)
            ? ClampSigned<T>(System.Int128.CreateTruncating(a) << count)
            : ClampUnsigned<T>(System.UInt128.CreateTruncating(a) << count);
    }

    // ---- Overflow-detecting arithmetic (road-to-zig-std B3) — @addWithOverflow & friends.
    // Each returns Zig's `struct { T, u1 }` as a C# `(T, byte)` ValueTuple: the WRAPPED result
    // (truncated to T, exactly like `+%`/`-%`/`*%`) plus a 0/1 overflow flag. Computed EXACTLY in a
    // 128-bit accumulator — every operand the lowering routes here is <= 64-bit (a 128-bit operand is
    // a loud cut, since detecting its overflow would need a still-wider accumulator) — then the flag
    // is set when truncating the exact result back to T changed the value. Signedness is the
    // per-instantiation constant `T.IsNegative(T.MinValue)` (the JIT folds the dead branch), and
    // subtraction always uses the signed accumulator (an unsigned difference can go negative, e.g.
    // `u8: 5 -% 10`) — mirroring the saturating helpers above.

    /// <summary><c>@addWithOverflow(a, b)</c> → <c>.{ a +% b, overflow }</c>.</summary>
    public static (T, byte) AddWithOverflow<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? OverflowSigned<T>(System.Int128.CreateTruncating(a) + System.Int128.CreateTruncating(b))
            : OverflowUnsigned<T>(System.UInt128.CreateTruncating(a) + System.UInt128.CreateTruncating(b));

    /// <summary><c>@subWithOverflow(a, b)</c> → <c>.{ a -% b, overflow }</c>. Always the signed
    /// accumulator (the difference can be negative even for an unsigned <typeparamref name="T"/>).</summary>
    public static (T, byte) SubWithOverflow<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => OverflowSigned<T>(System.Int128.CreateTruncating(a) - System.Int128.CreateTruncating(b));

    /// <summary><c>@mulWithOverflow(a, b)</c> → <c>.{ a *% b, overflow }</c>.</summary>
    public static (T, byte) MulWithOverflow<T>(T a, T b)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? OverflowSigned<T>(System.Int128.CreateTruncating(a) * System.Int128.CreateTruncating(b))
            : OverflowUnsigned<T>(System.UInt128.CreateTruncating(a) * System.UInt128.CreateTruncating(b));

    // The 128-bit operands (a `u128` mantissa in std.fmt.parseFloat(f128, …), task #214) have no wider primitive
    // accumulator, so their exact result is a BigInteger. C# prefers these non-generic overloads for a UInt128 / Int128
    // pair, so the generic helpers above keep every narrower width.

    /// <summary><c>@addWithOverflow</c> over <c>u128</c>: the wrapped sum and whether the exact one leaves the range.</summary>
    public static (System.UInt128, byte) AddWithOverflow(System.UInt128 a, System.UInt128 b)
        => (unchecked(a + b), (System.Numerics.BigInteger)a + b > System.UInt128.MaxValue ? (byte)1 : (byte)0);

    /// <summary><c>@addWithOverflow</c> over <c>i128</c>.</summary>
    public static (System.Int128, byte) AddWithOverflow(System.Int128 a, System.Int128 b)
        => (unchecked(a + b), OutOfInt128((System.Numerics.BigInteger)a + b));

    /// <summary><c>@subWithOverflow</c> over <c>u128</c>: a difference below zero overflows.</summary>
    public static (System.UInt128, byte) SubWithOverflow(System.UInt128 a, System.UInt128 b)
        => (unchecked(a - b), a < b ? (byte)1 : (byte)0);

    /// <summary><c>@subWithOverflow</c> over <c>i128</c>.</summary>
    public static (System.Int128, byte) SubWithOverflow(System.Int128 a, System.Int128 b)
        => (unchecked(a - b), OutOfInt128((System.Numerics.BigInteger)a - b));

    /// <summary><c>@mulWithOverflow</c> over <c>u128</c>.</summary>
    public static (System.UInt128, byte) MulWithOverflow(System.UInt128 a, System.UInt128 b)
        => (unchecked(a * b), (System.Numerics.BigInteger)a * b > System.UInt128.MaxValue ? (byte)1 : (byte)0);

    /// <summary><c>@mulWithOverflow</c> over <c>i128</c>.</summary>
    public static (System.Int128, byte) MulWithOverflow(System.Int128 a, System.Int128 b)
        => (unchecked(a * b), OutOfInt128((System.Numerics.BigInteger)a * b));

    /// <summary><c>@shlWithOverflow</c> over <c>u128</c>: the shifted-out bits overflow.</summary>
    public static (System.UInt128, byte) ShlWithOverflow(System.UInt128 a, int shift)
        => (a << shift, ((System.Numerics.BigInteger)a << shift) > System.UInt128.MaxValue ? (byte)1 : (byte)0);

    /// <summary><c>@shlWithOverflow</c> over <c>i128</c>.</summary>
    public static (System.Int128, byte) ShlWithOverflow(System.Int128 a, int shift)
        => (a << shift, OutOfInt128((System.Numerics.BigInteger)a << shift));

    /// <summary>1 when an exact result leaves <c>i128</c>'s range, else 0.</summary>
    private static byte OutOfInt128(System.Numerics.BigInteger exact)
        => exact > System.Int128.MaxValue || exact < System.Int128.MinValue ? (byte)1 : (byte)0;

    /// <summary><c>@shlWithOverflow(a, shift)</c> → <c>.{ a &lt;&lt;% shift, overflow }</c>; the overflow
    /// bit is set when the shift loses any high bits (truncating the exact 128-bit shift changed the
    /// value). The shift amount is a small non-negative count (Zig's <c>Log2(T)</c>).</summary>
    public static (T, byte) ShlWithOverflow<T>(T a, int shift)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? OverflowSigned<T>(System.Int128.CreateTruncating(a) << shift)
            : OverflowUnsigned<T>(System.UInt128.CreateTruncating(a) << shift);

    // ---- The saturating and overflow-detecting operators at a width of their own. zig's `u5` is carried in a `byte`,
    // which clamps and overflows later than a `u5` does, so these take the width as `bits`. It is below 64 here, so an exact
    // result always fits an Int128.

    /// <summary><c>a +| b</c> on a type of <paramref name="bits"/> bits, carried in a <typeparamref name="T"/>.</summary>
    public static T SatAdd<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Clamped<T>(System.Int128.CreateTruncating(a) + System.Int128.CreateTruncating(b), bits);

    /// <summary><c>a -| b</c> on a type of <paramref name="bits"/> bits, carried in a <typeparamref name="T"/>.</summary>
    public static T SatSub<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Clamped<T>(System.Int128.CreateTruncating(a) - System.Int128.CreateTruncating(b), bits);

    /// <summary><c>a *| b</c> on a type of <paramref name="bits"/> bits, carried in a <typeparamref name="T"/>.</summary>
    public static T SatMul<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Clamped<T>(System.Int128.CreateTruncating(a) * System.Int128.CreateTruncating(b), bits);

    /// <summary><c>a &lt;&lt;| n</c> on a type of <paramref name="bits"/> bits, carried in a <typeparamref name="T"/>.</summary>
    public static T SatShl<T, TShift>(T a, TShift n, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        where TShift : System.Numerics.IBinaryInteger<TShift>
        // Any non-zero value leaves the type when it is shifted by the type's width.
        => T.IsZero(a) ? a : Clamped<T>(System.Int128.CreateTruncating(a) << System.Math.Min(int.CreateSaturating(n), bits), bits);

    /// <summary><c>@addWithOverflow(a, b)</c> on a type of <paramref name="bits"/> bits.</summary>
    public static (T, byte) AddWithOverflow<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Wrapped<T>(System.Int128.CreateTruncating(a) + System.Int128.CreateTruncating(b), bits);

    /// <summary><c>@subWithOverflow(a, b)</c> on a type of <paramref name="bits"/> bits.</summary>
    public static (T, byte) SubWithOverflow<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Wrapped<T>(System.Int128.CreateTruncating(a) - System.Int128.CreateTruncating(b), bits);

    /// <summary><c>@mulWithOverflow(a, b)</c> on a type of <paramref name="bits"/> bits.</summary>
    public static (T, byte) MulWithOverflow<T>(T a, T b, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Wrapped<T>(System.Int128.CreateTruncating(a) * System.Int128.CreateTruncating(b), bits);

    /// <summary><c>@shlWithOverflow(a, shift)</c> on a type of <paramref name="bits"/> bits.</summary>
    public static (T, byte) ShlWithOverflow<T>(T a, int shift, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => Wrapped<T>(System.Int128.CreateTruncating(a) << shift, bits);

    /// <summary>The range of an integer of <paramref name="bits"/> bits with the sign of <typeparamref name="T"/>.</summary>
    private static (System.Int128 Min, System.Int128 Max) RangeOf<T>(int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
        => T.IsNegative(T.MinValue)
            ? (-(System.Int128.One << (bits - 1)), (System.Int128.One << (bits - 1)) - 1)
            : (System.Int128.Zero, (System.Int128.One << bits) - 1);

    /// <summary>An exact result, clamped to the range of <paramref name="bits"/> bits.</summary>
    private static T Clamped<T>(System.Int128 exact, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
    {
        var (min, max) = RangeOf<T>(bits);
        return T.CreateTruncating(System.Int128.Clamp(exact, min, max));
    }

    /// <summary>An exact result, wrapped at <paramref name="bits"/> bits, and whether it had left their range.</summary>
    private static (T, byte) Wrapped<T>(System.Int128 exact, int bits)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
    {
        var (min, max) = RangeOf<T>(bits);
        if (exact >= min && exact <= max) { return (T.CreateTruncating(exact), 0); }
        var low = exact & ((System.Int128.One << bits) - 1);
        return (T.CreateTruncating(low > max ? low - (System.Int128.One << bits) : low), 1);
    }

    /// <summary>The order of an <c>i128</c> and a <c>u128</c> by value, which no C# operator gives: negative, zero or
    /// positive, as <c>CompareTo</c>.</summary>
    public static int Compare(System.Int128 a, System.UInt128 b) => System.Int128.IsNegative(a) ? -1 : ((System.UInt128)a).CompareTo(b);

    /// <summary>The order of a <c>u128</c> and an <c>i128</c> by value.</summary>
    public static int Compare(System.UInt128 a, System.Int128 b) => -Compare(b, a);

    // ---- Zig math builtins (road-to-zig-std B3) — each maps to a BCL/generic-math primitive.
    // The Zig front-end coerces both operands to their peer integer type, so C# infers T and the
    // op runs at the right width. @min/@max/@rem/@divTrunc are ordinary; @mod/@divFloor differ from
    // C#'s truncating `%`/`/` for a negative divisor (they follow the DIVISOR's sign / round toward
    // negative infinity); @popCount counts set bits (width-agnostic — leading zero bits add nothing).

    /// <summary><c>@min(a, b)</c> — the lesser operand (Zig's variadic <c>@min</c>, V1 binary).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Min<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T> => a < b ? a : b;

    /// <summary><c>@max(a, b)</c> — the greater operand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Max<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T> => a > b ? a : b;

    /// <summary><c>@rem(a, b)</c> — truncated remainder (sign of the DIVIDEND) — identical to C#'s
    /// <c>%</c>, wrapped for a uniform builtin surface.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Rem<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T> => a % b;

    /// <summary><c>@divTrunc(a, b)</c> — division rounding toward zero — identical to C#'s <c>/</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T DivTrunc<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T> => a / b;

    /// <summary><c>@mod(a, b)</c> — floored modulo: the result takes the sign of the DIVISOR (unlike
    /// C#'s <c>%</c>, sign of the dividend). For an unsigned <typeparamref name="T"/> the two coincide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Mod<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T>
    {
        var r = a % b;
        return !T.IsZero(r) && (T.IsNegative(r) != T.IsNegative(b)) ? r + b : r;
    }

    /// <summary><c>@mod(a, b)</c> of floats: the floored remainder, taking the sign of the divisor (zig allows no
    /// <c>%</c> on a runtime float, so this is how a float remainder is spelled).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Mod(double a, double b)
    {
        var r = a % b;
        return r != 0 && (r < 0) != (b < 0) ? r + b : r;
    }

    /// <summary><c>@mod(a, b)</c> of <c>f32</c> floats (see the <c>double</c> overload).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Mod(float a, float b)
    {
        var r = a % b;
        return r != 0 && (r < 0) != (b < 0) ? r + b : r;
    }

    /// <summary><c>@rem(a, b)</c> of floats: the truncated remainder (sign of the dividend), C#'s <c>%</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Rem(double a, double b) => a % b;

    /// <summary><c>@rem(a, b)</c> of <c>f32</c> floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Rem(float a, float b) => a % b;

    /// <summary><c>@rem(a, b)</c> of <c>f128</c> floats (task #214): the truncated remainder, C's <c>fmodl</c>.</summary>
    public static Float128 Rem(Float128 a, Float128 b) => Float128.Fmod(a, b);

    /// <summary><c>@mod(a, b)</c> of <c>f128</c> floats: the floored remainder, taking the sign of the divisor.</summary>
    public static Float128 Mod(Float128 a, Float128 b)
    {
        var r = Float128.Fmod(a, b);
        return !Float128.IsZero(r) && Float128.IsNegative(r) != Float128.IsNegative(b) ? r + b : r;
    }

    /// <summary><c>@min(a, b)</c> of floats: a NaN operand yields the other one, as zig's does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Min(double a, double b) => double.MinNumber(a, b);

    /// <summary><c>@min(a, b)</c> of <c>f32</c> floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Min(float a, float b) => float.MinNumber(a, b);

    /// <summary><c>@max(a, b)</c> of floats: a NaN operand yields the other one, as zig's does.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Max(double a, double b) => double.MaxNumber(a, b);

    /// <summary><c>@max(a, b)</c> of <c>f32</c> floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Max(float a, float b) => float.MaxNumber(a, b);

    /// <summary><c>@min(a, b)</c> of <c>f128</c> floats: a NaN operand yields the other one, as zig's does.</summary>
    public static Float128 Min(Float128 a, Float128 b)
        => Float128.IsNaN(a) ? b : Float128.IsNaN(b) ? a : a < b ? a : b;

    /// <summary><c>@max(a, b)</c> of <c>f128</c> floats: a NaN operand yields the other one, as zig's does.</summary>
    public static Float128 Max(Float128 a, Float128 b)
        => Float128.IsNaN(a) ? b : Float128.IsNaN(b) ? a : a > b ? a : b;

    /// <summary><c>@divTrunc(a, b)</c> of floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double DivTrunc(double a, double b) => System.Math.Truncate(a / b);

    /// <summary><c>@divTrunc(a, b)</c> of <c>f32</c> floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DivTrunc(float a, float b) => System.MathF.Truncate(a / b);

    /// <summary><c>@divTrunc(a, b)</c> of <c>f128</c> floats.</summary>
    public static Float128 DivTrunc(Float128 a, Float128 b) => Float128.Truncate(a / b);

    /// <summary><c>@divFloor(a, b)</c> of floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double DivFloor(double a, double b) => System.Math.Floor(a / b);

    /// <summary><c>@divFloor(a, b)</c> of <c>f32</c> floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float DivFloor(float a, float b) => System.MathF.Floor(a / b);

    /// <summary><c>@divFloor(a, b)</c> of <c>f128</c> floats.</summary>
    public static Float128 DivFloor(Float128 a, Float128 b) => Float128.Floor(a / b);

    /// <summary><c>@divFloor(a, b)</c> — division rounding toward negative infinity (unlike C#'s <c>/</c>,
    /// toward zero). For non-negative operands the two coincide.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T DivFloor<T>(T a, T b) where T : System.Numerics.IBinaryInteger<T>
    {
        var q = a / b;
        var r = a % b;
        return !T.IsZero(r) && (T.IsNegative(r) != T.IsNegative(b)) ? q - T.One : q;
    }

    /// <summary><c>@popCount(x)</c> — the number of set bits. Width-agnostic: the value's leading
    /// zero bits (in <typeparamref name="T"/>'s storage) contribute nothing, so counting in
    /// <typeparamref name="T"/>'s own width matches Zig's logical width. Returns <c>int</c>
    /// (a small count), as Zig's <c>@popCount</c> yields a suitably-sized integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PopCount<T>(T x) where T : System.Numerics.IBinaryInteger<T>
        => int.CreateTruncating(T.PopCount(x));

    /// <summary><c>@clz(x)</c> — count LEADING zero bits, within <typeparamref name="T"/>'s bit width
    /// (<c>T.LeadingZeroCount</c> counts in T's represented width, so <c>@clz(u8)</c> counts in 8 bits,
    /// <c>@clz(u16)</c> in 16 — matching Zig for the standard widths dotcc maps 1:1). <c>@clz(0)</c> is
    /// the full bit width. Returns <c>int</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clz<T>(T x) where T : System.Numerics.IBinaryInteger<T>
        => int.CreateTruncating(T.LeadingZeroCount(x));

    /// <summary><c>@ctz(x)</c> — count TRAILING zero bits, within <typeparamref name="T"/>'s bit width.
    /// <c>@ctz(0)</c> is the full bit width (<c>T.TrailingZeroCount(T.Zero)</c> yields it). Returns
    /// <c>int</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Ctz<T>(T x) where T : System.Numerics.IBinaryInteger<T>
        => int.CreateTruncating(T.TrailingZeroCount(x));

    /// <summary><c>@byteSwap(x)</c> — reverse the byte order of <typeparamref name="T"/>. Writes the
    /// value's bytes little-endian, reverses them, and reads them back — a generic form that works for
    /// any <see cref="System.Numerics.IBinaryInteger{T}"/> width (a `u8` byteswap is the identity; for a
    /// type of fewer bits, see the overload that takes them). The read signedness is derived from
    /// <c>T.AllBitsSet</c> (−1 for a signed <typeparamref name="T"/>, max for unsigned) — immaterial at
    /// the exact width, but the API requires it.</summary>
    public static T ByteSwap<T>(T x) where T : System.Numerics.IBinaryInteger<T>
    {
        var n = x.GetByteCount();
        System.Span<byte> buf = stackalloc byte[n];
        x.WriteLittleEndian(buf);
        buf.Reverse();
        return T.ReadLittleEndian(buf, isUnsigned: !T.IsNegative(T.AllBitsSet));
    }

    /// <summary><c>@byteSwap(x)</c> of an integer of <paramref name="bits"/> bits, whole bytes, that <typeparamref name="T"/> has
    /// more than (a <c>u24</c> held in 32): its own bytes are the upper ones after the swap, and move down, the sign of a
    /// signed one with them.</summary>
    public static T ByteSwap<T>(T x, int bits) where T : System.Numerics.IBinaryInteger<T>
        => ByteSwap(x) >> (x.GetByteCount() * 8 - bits);

    /// <summary><c>@byteSwap(v)</c> of a 64-bit vector: each lane's bytes reversed, <paramref name="bits"/> bits of a lane, or all
    /// (std.mem.nativeToLittle over a <c>@Vector</c>, task #144).</summary>
    public static System.Runtime.Intrinsics.Vector64<T> ByteSwap<T>(System.Runtime.Intrinsics.Vector64<T> v, int bits = 0)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        System.Span<T> lanes = stackalloc T[System.Runtime.Intrinsics.Vector64<T>.Count];
        System.Runtime.Intrinsics.Vector64.CopyTo(v, lanes);
        return System.Runtime.Intrinsics.Vector64.Create<T>(ByteSwapLanes(lanes, bits));
    }

    /// <summary><c>@byteSwap(v)</c> of a 128-bit vector (<see cref="ByteSwap{T}(System.Runtime.Intrinsics.Vector64{T}, int)"/>).</summary>
    public static System.Runtime.Intrinsics.Vector128<T> ByteSwap<T>(System.Runtime.Intrinsics.Vector128<T> v, int bits = 0)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        System.Span<T> lanes = stackalloc T[System.Runtime.Intrinsics.Vector128<T>.Count];
        System.Runtime.Intrinsics.Vector128.CopyTo(v, lanes);
        return System.Runtime.Intrinsics.Vector128.Create<T>(ByteSwapLanes(lanes, bits));
    }

    /// <summary><c>@byteSwap(v)</c> of a 256-bit vector (<see cref="ByteSwap{T}(System.Runtime.Intrinsics.Vector64{T}, int)"/>).</summary>
    public static System.Runtime.Intrinsics.Vector256<T> ByteSwap<T>(System.Runtime.Intrinsics.Vector256<T> v, int bits = 0)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        System.Span<T> lanes = stackalloc T[System.Runtime.Intrinsics.Vector256<T>.Count];
        System.Runtime.Intrinsics.Vector256.CopyTo(v, lanes);
        return System.Runtime.Intrinsics.Vector256.Create<T>(ByteSwapLanes(lanes, bits));
    }

    /// <summary><c>@byteSwap(v)</c> of a 512-bit vector (<see cref="ByteSwap{T}(System.Runtime.Intrinsics.Vector64{T}, int)"/>).</summary>
    public static System.Runtime.Intrinsics.Vector512<T> ByteSwap<T>(System.Runtime.Intrinsics.Vector512<T> v, int bits = 0)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        System.Span<T> lanes = stackalloc T[System.Runtime.Intrinsics.Vector512<T>.Count];
        System.Runtime.Intrinsics.Vector512.CopyTo(v, lanes);
        return System.Runtime.Intrinsics.Vector512.Create<T>(ByteSwapLanes(lanes, bits));
    }

    /// <summary>Reverse the bytes of every lane in place: of its lower <paramref name="bits"/> bits, or of all when that is
    /// 0.</summary>
    private static System.Span<T> ByteSwapLanes<T>(System.Span<T> lanes, int bits) where T : System.Numerics.IBinaryInteger<T>
    {
        for (var i = 0; i < lanes.Length; i++) { lanes[i] = bits == 0 ? ByteSwap(lanes[i]) : ByteSwap(lanes[i], bits); }
        return lanes;
    }

    /// <summary><c>@bitReverse(x)</c> — reverse the low <paramref name="bits"/> bits of <typeparamref name="T"/> (the
    /// operand's declared width, so a <c>u3</c> held in a byte reverses three bits, as zig does). A signed result is
    /// the reversed bit pattern read at the carrier's width.</summary>
    public static T BitReverse<T>(T x, int bits) where T : System.Numerics.IBinaryInteger<T>
    {
        var v = System.UInt128.CreateTruncating(x);
        System.UInt128 r = 0;
        for (var i = 0; i < bits; i++)
        {
            r = (r << 1) | (v & 1);
            v >>= 1;
        }
        return T.CreateTruncating(r);
    }

    /// <summary>Zig's <c>@round</c>: to the nearest integer, a half rounding AWAY from zero (.NET's default is to even).</summary>
    public static double RoundAway(double x) => System.Math.Round(x, System.MidpointRounding.AwayFromZero);

    /// <summary>Zig's <c>@round</c> on an f32 (see <see cref="RoundAway(double)"/>).</summary>
    public static float RoundAway(float x) => System.MathF.Round(x, System.MidpointRounding.AwayFromZero);

    /// <summary>Zig's <c>@round</c> on an f128 (task #214): half away from zero, where <see cref="Float128.Round"/> rounds
    /// ties to even (C's <c>rintl</c>). <c>x - trunc(x)</c> is exact, so the half is decided without rounding; a NaN or an
    /// infinity is its own result.</summary>
    public static Float128 RoundAway(Float128 x)
    {
        var whole = Float128.Truncate(x);
        if (Float128.Abs(x - whole) >= (Float128)0.5)
        {
            return Float128.IsNegative(x) ? whole - Float128.One : whole + Float128.One;
        }
        return whole;
    }

    /// <summary>Zig's <c>@exp2</c>: 2 raised to <paramref name="x"/>.</summary>
    public static double Exp2(double x) => System.Math.Pow(2.0, x);

    /// <summary>Zig's <c>@exp2</c> on an f32.</summary>
    public static float Exp2(float x) => System.MathF.Pow(2f, x);

    /// <summary>The magnitude of an integer as an unsigned 128-bit value — the exact-width backbone of
    /// <c>@abs</c>, which returns the UNSIGNED peer of <c>iN</c> (so <c>@abs(i8 -128) == u8 128</c>,
    /// which a signed <c>Math.Abs</c> would overflow). The lowering casts this result to the operand's
    /// unsigned peer type.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static System.UInt128 Abs128<T>(T x) where T : System.Numerics.IBinaryInteger<T>
        => System.UInt128.CreateTruncating(System.Int128.Abs(System.Int128.CreateTruncating(x)));

    /// <summary>Clamp an exact signed 128-bit result to <c>[T.MinValue, T.MaxValue]</c> and
    /// truncate back to <typeparamref name="T"/> (used for every signed op and for all
    /// subtraction).</summary>
    private static T ClampSigned<T>(System.Int128 wide)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
    {
        var lo = System.Int128.CreateTruncating(T.MinValue);
        var hi = System.Int128.CreateTruncating(T.MaxValue);
        if (wide < lo) { return T.MinValue; }
        if (wide > hi) { return T.MaxValue; }
        return T.CreateTruncating(wide);
    }

    /// <summary>Clamp an exact unsigned 128-bit result to <c>[0, T.MaxValue]</c> and truncate back
    /// to <typeparamref name="T"/> (used for unsigned add/mul, whose result is never negative).</summary>
    private static T ClampUnsigned<T>(System.UInt128 wide)
        where T : System.Numerics.IBinaryInteger<T>, System.Numerics.IMinMaxValue<T>
    {
        var hi = System.UInt128.CreateTruncating(T.MaxValue);
        return wide > hi ? T.MaxValue : T.CreateTruncating(wide);
    }

    /// <summary>Truncate an exact SIGNED 128-bit result to <typeparamref name="T"/> and pair it with a
    /// 0/1 overflow flag — set when widening the truncated value back doesn't recover the exact result
    /// (i.e. bits were lost). Used for every signed op, all subtraction, and unsigned results carried
    /// through the signed accumulator.</summary>
    private static (T, byte) OverflowSigned<T>(System.Int128 wide)
        where T : System.Numerics.IBinaryInteger<T>
    {
        T wrapped = T.CreateTruncating(wide);
        return (wrapped, System.Int128.CreateTruncating(wrapped) != wide ? (byte)1 : (byte)0);
    }

    /// <summary>Truncate an exact UNSIGNED 128-bit result to <typeparamref name="T"/> and pair it with a
    /// 0/1 overflow flag (set when truncation lost bits). Used for unsigned add/mul/shl.</summary>
    private static (T, byte) OverflowUnsigned<T>(System.UInt128 wide)
        where T : System.Numerics.IBinaryInteger<T>
    {
        T wrapped = T.CreateTruncating(wide);
        return (wrapped, System.UInt128.CreateTruncating(wrapped) != wide ? (byte)1 : (byte)0);
    }
}
