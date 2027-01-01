#nullable enable

using System;
using System.Numerics;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Fast, in-process unit tests for our MIT <see cref="Float128"/> (IEEE
/// binary128) — Stage 1a: representation, constants, predicates, exact
/// <c>double</c> widening, correctly-rounded narrowing, comparison. No
/// subprocess: the gcc/long-double differential oracle (for arithmetic) lives
/// in DotCC.FunctionalTests. Rounding-tie cases here are hand-computed.
/// </summary>
[Collection("Float128")]
public sealed class Float128Tests
{
    // binary128 of 1.0: biased exponent 16383 (0x3FFF), zero fraction.
    private static readonly UInt128 OneBits = (UInt128)0x3FFF << 112;

    [Fact]
    public void One_has_the_expected_bit_pattern()
    {
        Float128.FromDouble(1.0).Bits.ShouldBe(OneBits);
        Float128.One.Bits.ShouldBe(OneBits);
    }

    /// <summary>2 to the power <paramref name="exponent"/>.</summary>
    private static Float128 Pow2(int exponent) => Float128.ScaleB(Float128.One, exponent);

    [Fact]
    public void ToSingle_rounds_once_ties_to_even()
    {
        var next = MathF.BitIncrement(1f);
        var tie = Float128.One + Pow2(-24);

        Float128.ToSingle(tie).ShouldBe(1f);
        // Through a double this is the tie, and then 1.
        Float128.ToSingle(tie + Pow2(-80)).ShouldBe(next);
        Float128.ToSingle(-(tie + Pow2(-80))).ShouldBe(-next);
        Float128.ToSingle(tie + Pow2(-112)).ShouldBe(next);
        Float128.ToSingle(tie - Pow2(-80)).ShouldBe(1f);
        Float128.ToSingle(Float128.One + Pow2(-23) + Pow2(-24)).ShouldBe(MathF.BitIncrement(next));
        ((float)(tie + Pow2(-80))).ShouldBe(next);
        float.CreateChecked(tie + Pow2(-80)).ShouldBe(next);
    }

    [Fact]
    public void ToSingle_rounds_into_the_subnormal_floats()
    {
        var half = Pow2(-150);                                  // half the smallest float

        Float128.ToSingle(Pow2(-149)).ShouldBe(float.Epsilon);
        Float128.ToSingle(half).ShouldBe(0f);                   // to even
        Float128.ToSingle(half + Pow2(-230)).ShouldBe(float.Epsilon);
        Float128.ToSingle(half - Pow2(-230)).ShouldBe(0f);
        Float128.ToSingle(half + Pow2(-149)).ShouldBe(2 * float.Epsilon);
        float.IsNegative(Float128.ToSingle(-half)).ShouldBeTrue();
        Float128.ToSingle(Float128.Epsilon).ShouldBe(0f);
        Float128.ToSingle(Pow2(-1060)).ShouldBe(0f);
    }

    [Fact]
    public void ToSingle_keeps_overflow_infinities_nan_and_the_sign_of_zero()
    {
        var overflow = Pow2(128) - Pow2(103);                   // the tie above the largest float

        Float128.ToSingle(overflow).ShouldBe(float.PositiveInfinity);
        Float128.ToSingle(overflow - Pow2(20)).ShouldBe(float.MaxValue);
        Float128.ToSingle(-overflow).ShouldBe(float.NegativeInfinity);
        Float128.ToSingle(Float128.MaxValue).ShouldBe(float.PositiveInfinity);
        Float128.ToSingle(Float128.PositiveInfinity).ShouldBe(float.PositiveInfinity);
        Float128.ToSingle(Float128.NegativeInfinity).ShouldBe(float.NegativeInfinity);
        float.IsNaN(Float128.ToSingle(Float128.NaN)).ShouldBeTrue();
        float.IsNegative(Float128.ToSingle(Float128.NegativeZero)).ShouldBeTrue();
    }

    [Fact]
    public void The_operators_take_and_give_every_type_exactly()
    {
        Float128 all = ulong.MaxValue;
        (all - (Float128)(ulong.MaxValue - 1)).ShouldBe(Float128.One);
        ((ulong)all).ShouldBe(ulong.MaxValue);
        Float128 wide = ((Int128)1 << 100) + 3;
        ((Int128)wide).ShouldBe(((Int128)1 << 100) + 3);
        Float128 unsignedWide = (UInt128.One << 100) + 5;
        ((UInt128)unsignedWide).ShouldBe((UInt128.One << 100) + 5);

        Float128 narrow = 7u;
        ((uint)narrow).ShouldBe(7u);
        ((char)narrow).ShouldBe((char)7);
        ((nint)narrow).ShouldBe(7);
        ((nuint)narrow).ShouldBe((nuint)7);

        Float128 q = -2.75f;
        ((float)q).ShouldBe(-2.75f);
        ((double)q).ShouldBe(-2.75);
        ((sbyte)q).ShouldBe((sbyte)-2);
        ((short)q).ShouldBe((short)-2);
        ((int)q).ShouldBe(-2);
        ((long)q).ShouldBe(-2L);

        // Outside a target's range a value saturates, as .NET's own floating-to-integer casts do.
        ((byte)q).ShouldBe((byte)0);
        ((uint)q).ShouldBe(0u);
        ((ulong)q).ShouldBe(0UL);
        ((ushort)Pow2(40)).ShouldBe(ushort.MaxValue);
        ((int)Pow2(40)).ShouldBe(int.MaxValue);
        ((int)Float128.NaN).ShouldBe(0);
    }

    [Fact]
    public void Predicates_classify_special_values()
    {
        Float128.IsNaN(Float128.NaN).ShouldBeTrue();
        Float128.IsNaN(Float128.PositiveInfinity).ShouldBeFalse();
        Float128.IsInfinity(Float128.PositiveInfinity).ShouldBeTrue();
        Float128.IsInfinity(Float128.NegativeInfinity).ShouldBeTrue();
        Float128.IsFinite(Float128.One).ShouldBeTrue();
        Float128.IsFinite(Float128.NaN).ShouldBeFalse();
        Float128.IsZero(Float128.Zero).ShouldBeTrue();
        Float128.IsZero(Float128.NegativeZero).ShouldBeTrue();
        Float128.IsNegative(Float128.NegativeZero).ShouldBeTrue();
        Float128.IsNegative(Float128.NegativeInfinity).ShouldBeTrue();
        Float128.IsNegative(Float128.One).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    [InlineData(-1.0)]
    [InlineData(-2.5)]
    [InlineData(0.1)]                 // not exact in binary, full 52-bit mantissa
    [InlineData(3.141592653589793)]
    [InlineData(1.4142135623730951)]  // sqrt(2) as a double
    [InlineData(123456789.0)]
    [InlineData(double.MaxValue)]     // QuadrupleLib 0.1.6 got this wrong
    [InlineData(double.MinValue)]
    [InlineData(double.Epsilon)]      // smallest subnormal double — QL got this wrong
    [InlineData(2.2250738585072014e-308)] // smallest normal double
    public void Double_widens_and_narrows_exactly(double d)
    {
        // double → binary128 is always exact; binary128 → double must return
        // the identical double. Exercises normal + subnormal + Max paths.
        Float128.ToDouble(Float128.FromDouble(d)).ShouldBe(d);
    }

    [Fact]
    public void Infinities_and_nan_survive_the_double_roundtrip()
    {
        double.IsPositiveInfinity(Float128.ToDouble(Float128.FromDouble(double.PositiveInfinity))).ShouldBeTrue();
        double.IsNegativeInfinity(Float128.ToDouble(Float128.FromDouble(double.NegativeInfinity))).ShouldBeTrue();
        double.IsNaN(Float128.ToDouble(Float128.FromDouble(double.NaN))).ShouldBeTrue();
    }

    [Fact]
    public void Narrowing_rounds_half_to_even_down()
    {
        // 1.0 + 2^-53 is exactly halfway between 1.0 (fraction LSB 0, "even")
        // and the next double. Ties-to-even ⇒ 1.0.
        Float128 halfway = Float128.FromBits(OneBits | (UInt128.One << (112 - 53)));
        Float128.ToDouble(halfway).ShouldBe(1.0);
    }

    [Fact]
    public void Narrowing_rounds_half_to_even_up()
    {
        // 1.0 + 2^-53 + 2^-100: just past halfway ⇒ rounds up to the next
        // double after 1.0 (== 1.0 + 2^-52).
        Float128 justOver = Float128.FromBits(
            OneBits | (UInt128.One << (112 - 53)) | (UInt128.One << (112 - 100)));
        Float128.ToDouble(justOver).ShouldBe(BitConverter.UInt64BitsToDouble(0x3FF0_0000_0000_0001UL));
    }

    [Fact]
    public void Narrowing_above_double_range_overflows_to_infinity()
    {
        // Exponent well beyond double's max (unbiased 2000) ⇒ ±inf.
        Float128 huge = Float128.FromBits((UInt128)(2000 + 16383) << 112);
        double.IsPositiveInfinity(Float128.ToDouble(huge)).ShouldBeTrue();
        double.IsNegativeInfinity(Float128.ToDouble(Float128.Negate(huge))).ShouldBeTrue();
    }

    [Fact]
    public void Comparison_follows_ieee_semantics()
    {
        // NaN is unordered: never equal, even to itself.
        (Float128.NaN == Float128.NaN).ShouldBeFalse();
        (Float128.NaN != Float128.NaN).ShouldBeTrue();
        // +0 == -0.
        (Float128.Zero == Float128.NegativeZero).ShouldBeTrue();
        // Distinct finite values.
        (Float128.One == Float128.FromDouble(1.0)).ShouldBeTrue();
        (Float128.One == Float128.FromDouble(2.0)).ShouldBeFalse();
    }

    [Fact]
    public void Negate_and_abs_flip_only_the_sign()
    {
        Float128 x = Float128.FromDouble(3.5);
        Float128.ToDouble(Float128.Negate(x)).ShouldBe(-3.5);
        Float128.ToDouble(Float128.Abs(Float128.Negate(x))).ShouldBe(3.5);
        Float128.ToDouble(Float128.Abs(x)).ShouldBe(3.5);
    }

    [Theory]
    [InlineData(1.0, 1.0, 2.0)]
    [InlineData(1.0, 2.0, 3.0)]
    [InlineData(0.5, 0.5, 1.0)]
    [InlineData(0.1, 0.2, 0.30000000000000004)] // matches binary64's 0.1+0.2 once narrowed
    [InlineData(-2.5, 1.5, -1.0)]
    [InlineData(1e18, 1.0, 1e18)] // +1 is far below half a ulp at 1e18 → narrows back to 1e18
    [InlineData(3.0, -3.0, 0.0)]
    [InlineData(1234.5, -1000.25, 234.25)]
    public void Add_basic_cases_round_trip_through_double(double a, double b, double expected)
    {
        // Operands chosen so the binary128 sum narrows back to the expected
        // double exactly (full validation vs gcc is the oracle's job).
        Float128 sum = Float128.Add(Float128.FromDouble(a), Float128.FromDouble(b));
        Float128.ToDouble(sum).ShouldBe(expected);
    }

    [Fact]
    public void Add_special_values_follow_ieee()
    {
        var inf = Float128.PositiveInfinity;
        var ninf = Float128.NegativeInfinity;
        Float128.IsInfinity(Float128.Add(inf, Float128.One)).ShouldBeTrue();
        Float128.IsNaN(Float128.Add(inf, ninf)).ShouldBeTrue();   // inf + -inf = NaN
        Float128.IsNaN(Float128.Add(Float128.NaN, Float128.One)).ShouldBeTrue();
        // -0 + -0 = -0; +0 + -0 = +0.
        Float128.Add(Float128.NegativeZero, Float128.NegativeZero).Bits.ShouldBe(Float128.NegativeZero.Bits);
        Float128.Add(Float128.Zero, Float128.NegativeZero).Bits.ShouldBe(Float128.Zero.Bits);
        // x + (-x) = +0.
        Float128.Add(Float128.One, Float128.Negate(Float128.One)).Bits.ShouldBe(Float128.Zero.Bits);
    }

    [Fact]
    public void Subtract_is_add_of_negation()
    {
        Float128 r = Float128.Subtract(Float128.FromDouble(10.0), Float128.FromDouble(3.5));
        Float128.ToDouble(r).ShouldBe(6.5);
    }

    [Theory]
    [InlineData(2.0, 3.0, 6.0)]
    [InlineData(-2.0, 3.0, -6.0)]
    [InlineData(-2.0, -3.0, 6.0)]
    [InlineData(0.5, 0.5, 0.25)]
    [InlineData(1.5, 1.5, 2.25)]
    [InlineData(1.25, 1.25, 1.5625)]      // all exact in binary
    [InlineData(2e10, 3e10, 6e20)]        // exact integer product, narrows back exactly
    [InlineData(123.0, 0.0, 0.0)]
    public void Multiply_basic_cases_round_trip_through_double(double a, double b, double expected)
    {
        Float128 p = Float128.Multiply(Float128.FromDouble(a), Float128.FromDouble(b));
        Float128.ToDouble(p).ShouldBe(expected);
    }

    [Fact]
    public void Multiply_special_values_follow_ieee()
    {
        var inf = Float128.PositiveInfinity;
        Float128.IsNaN(Float128.Multiply(inf, Float128.Zero)).ShouldBeTrue();   // inf * 0 = NaN
        Float128.IsInfinity(Float128.Multiply(inf, Float128.FromDouble(2.0))).ShouldBeTrue();
        Float128.IsNaN(Float128.Multiply(Float128.NaN, Float128.One)).ShouldBeTrue();
        // Sign of zero from sign of factors.
        Float128.Multiply(Float128.FromDouble(-1.0), Float128.Zero).Bits.ShouldBe(Float128.NegativeZero.Bits);
        Float128.Multiply(Float128.FromDouble(-1.0), Float128.NegativeZero).Bits.ShouldBe(Float128.Zero.Bits);
    }

    [Fact]
    public void Operators_and_conversions_behave_like_a_numeric_type()
    {
        // Implicit int/long widening (the `Float128 x = 3;` shape the emitter
        // produces for C integer literals), operators, explicit narrowing.
        Float128 a = 3;          // int → long → Float128 (implicit)
        Float128 b = 4;
        ((int)(a * a + b * b)).ShouldBe(25);   // 9 + 16
        ((int)(a - b)).ShouldBe(-1);
        ((int)(-a)).ShouldBe(-3);

        Float128 d = 2.5;        // double widening (implicit)
        ((double)d).ShouldBe(2.5);
        ((double)(d + d)).ShouldBe(5.0);

        // long round-trip and truncation toward zero.
        ((long)(Float128)9_000_000_000L).ShouldBe(9_000_000_000L);
        ((long)(Float128)2.9).ShouldBe(2L);
        ((long)(Float128)(-2.9)).ShouldBe(-2L);
    }

    [Fact]
    public void Integer_conversions_handle_edges()
    {
        ((long)Float128.FromInt64(long.MaxValue)).ShouldBe(long.MaxValue);
        ((long)Float128.FromInt64(long.MinValue)).ShouldBe(long.MinValue);
        Float128.ToInt64(Float128.NaN).ShouldBe(0L);
        Float128.ToInt64(Float128.PositiveInfinity).ShouldBe(long.MaxValue);
        Float128.ToInt64(Float128.NegativeInfinity).ShouldBe(long.MinValue);
    }

    [Theory]
    [InlineData(6.0, 2.0, 3.0)]
    [InlineData(1.0, 4.0, 0.25)]
    [InlineData(-9.0, 3.0, -3.0)]
    [InlineData(7.0, 2.0, 3.5)]
    public void Divide_basic_cases(double a, double b, double expected)
        => Float128.ToDouble(Float128.Divide(Float128.FromDouble(a), Float128.FromDouble(b))).ShouldBe(expected);

    [Fact]
    public void Divide_special_values_follow_ieee()
    {
        Float128.IsInfinity(Float128.Divide(Float128.One, Float128.Zero)).ShouldBeTrue();   // 1/0 = inf
        Float128.IsNaN(Float128.Divide(Float128.Zero, Float128.Zero)).ShouldBeTrue();         // 0/0 = NaN
        Float128.IsNaN(Float128.Divide(Float128.PositiveInfinity, Float128.PositiveInfinity)).ShouldBeTrue();
        Float128.ToDouble(Float128.Divide(Float128.FromDouble(-1.0), Float128.Zero)).ShouldBe(double.NegativeInfinity);
    }

    [Theory]
    [InlineData(4.0, 2.0)]
    [InlineData(9.0, 3.0)]
    [InlineData(2.0, 1.4142135623730951)]   // sqrt(2) narrowed to double
    [InlineData(0.25, 0.5)]
    [InlineData(1e300, 1e150)]
    public void Sqrt_basic_cases(double x, double expected)
        => Float128.ToDouble(Float128.Sqrt(Float128.FromDouble(x))).ShouldBe(expected);

    [Fact]
    public void Sqrt_special_values()
    {
        Float128.Sqrt(Float128.Zero).Bits.ShouldBe(Float128.Zero.Bits);
        Float128.Sqrt(Float128.NegativeZero).Bits.ShouldBe(Float128.NegativeZero.Bits); // sqrt(-0) = -0
        Float128.IsNaN(Float128.Sqrt(Float128.FromDouble(-1.0))).ShouldBeTrue();
        Float128.IsInfinity(Float128.Sqrt(Float128.PositiveInfinity)).ShouldBeTrue();
    }

    [Fact]
    public void Fma_is_single_rounding()
    {
        // 2*3 + 4 = 10.
        Float128.ToDouble(Float128.FusedMultiplyAdd(
            Float128.FromDouble(2.0), Float128.FromDouble(3.0), Float128.FromDouble(4.0))).ShouldBe(10.0);
        // The product is exact (no intermediate rounding) before the add.
        Float128 a = Float128.FromInt64(3), b = Float128.FromInt64(5), c = Float128.FromInt64(-15);
        Float128.IsZero(Float128.FusedMultiplyAdd(a, b, c)).ShouldBeTrue(); // 15 - 15 = 0
        Float128.IsNaN(Float128.FusedMultiplyAdd(Float128.Zero, Float128.PositiveInfinity, Float128.One)).ShouldBeTrue();
    }

    [Fact]
    public void Fixed_formatting_matches_printf_f()
    {
        Float128.FromDouble(1.5).ToFixedString(3).ShouldBe("1.500");
        Float128.One.ToFixedString(2).ShouldBe("1.00");
        Float128.FromInt64(-25).ToFixedString(0).ShouldBe("-25");
        Float128.FromDouble(1234.5).ToFixedString(1).ShouldBe("1234.5");
        Float128.Zero.ToFixedString(2).ShouldBe("0.00");
        Float128.FromDouble(0.5).ToFixedString(0).ShouldBe("0");      // round-half-to-even → 0
        Float128.FromDouble(1.5).ToFixedString(0).ShouldBe("2");      // ties-to-even → 2
        Float128.IsNaN(Float128.NaN) .ShouldBeTrue();
        Float128.NaN.ToFixedString(2).ShouldBe("nan");
        Float128.NegativeInfinity.ToFixedString(2).ShouldBe("-inf");
    }

    [Fact]
    public void Scientific_and_general_formatting()
    {
        Float128.FromDouble(0.5).ToScientificString(2, upper: false).ShouldBe("5.00e-01");
        Float128.FromDouble(1234.5).ToScientificString(4, upper: false).ShouldBe("1.2345e+03");
        Float128.FromInt64(100000).ToGeneralString(3, upper: false).ShouldBe("1e+05");
        Float128.FromDouble(1234.5).ToGeneralString(6, upper: false).ShouldBe("1234.5");
        Float128.FromDouble(0.0001).ToGeneralString(6, upper: false).ShouldBe("0.0001");
    }

    [Theory]
    [InlineData(2.7, 2.0, 3.0, 2.0, 3.0)]      // floor, ceil, trunc, round
    [InlineData(-2.7, -3.0, -2.0, -2.0, -3.0)]
    [InlineData(2.5, 2.0, 3.0, 2.0, 2.0)]      // round ties-to-even → 2
    [InlineData(3.5, 3.0, 4.0, 3.0, 4.0)]      // ties-to-even → 4
    [InlineData(5.0, 5.0, 5.0, 5.0, 5.0)]      // integral
    public void Integral_functions(double x, double floor, double ceil, double trunc, double round)
    {
        Float128 v = Float128.FromDouble(x);
        Float128.ToDouble(Float128.Floor(v)).ShouldBe(floor);
        Float128.ToDouble(Float128.Ceiling(v)).ShouldBe(ceil);
        Float128.ToDouble(Float128.Truncate(v)).ShouldBe(trunc);
        Float128.ToDouble(Float128.Round(v)).ShouldBe(round);
    }

    [Theory]
    [InlineData(8.0, 2.0)]
    [InlineData(27.0, 3.0)]
    [InlineData(-8.0, -2.0)]     // cbrt preserves sign
    [InlineData(0.125, 0.5)]
    [InlineData(1000.0, 10.0)]
    public void Cbrt_basic_cases(double x, double expected)
        => Float128.ToDouble(Float128.Cbrt(Float128.FromDouble(x))).ShouldBe(expected, 1e-13);

    [Theory]
    [InlineData(3.0, 4.0, 5.0)]
    [InlineData(5.0, 12.0, 13.0)]
    [InlineData(0.0, 7.0, 7.0)]
    public void Hypot_basic_cases(double x, double y, double expected)
        => Float128.ToDouble(Float128.Hypot(Float128.FromDouble(x), Float128.FromDouble(y))).ShouldBe(expected, 1e-13);

    [Fact]
    public void Cbrt_and_Hypot_special_values()
    {
        Float128.Cbrt(Float128.NegativeZero).Bits.ShouldBe(Float128.NegativeZero.Bits);
        // cbrt(-inf) = -inf (infinite and negative).
        Float128.IsInfinity(Float128.Cbrt(Float128.NegativeInfinity)).ShouldBeTrue();
        Float128.IsNegative(Float128.Cbrt(Float128.NegativeInfinity)).ShouldBeTrue();
        Float128.IsInfinity(Float128.Hypot(Float128.PositiveInfinity, Float128.NaN)).ShouldBeTrue(); // hypot(inf,nan)=inf
        Float128.IsNaN(Float128.Hypot(Float128.NaN, Float128.One)).ShouldBeTrue();
    }

    [Fact]
    public void CopySign_and_Fmod()
    {
        Float128.ToDouble(Float128.CopySign(Float128.FromDouble(3.0), Float128.FromDouble(-1.0))).ShouldBe(-3.0);
        Float128.ToDouble(Float128.CopySign(Float128.FromDouble(-3.0), Float128.FromDouble(1.0))).ShouldBe(3.0);
        Float128.ToDouble(Float128.Fmod(Float128.FromDouble(7.5), Float128.FromDouble(2.0))).ShouldBe(1.5);
        Float128.ToDouble(Float128.Fmod(Float128.FromDouble(-7.5), Float128.FromDouble(2.0))).ShouldBe(-1.5);
        Float128.IsNaN(Float128.Fmod(Float128.FromDouble(1.0), Float128.Zero)).ShouldBeTrue();
    }

    [Fact]
    public void Exp_and_Log_basic()
    {
        Float128.ToDouble(Float128.Exp(Float128.Zero)).ShouldBe(1.0);
        Float128.ToDouble(Float128.Exp(Float128.One)).ShouldBe(Math.E, 1e-15);
        Float128.ToDouble(Float128.Log(Float128.One)).ShouldBe(0.0);
        Float128.ToDouble(Float128.Log(Float128.FromDouble(Math.E))).ShouldBe(1.0, 1e-15);
        Float128.ToDouble(Float128.Exp(Float128.FromDouble(2.0))).ShouldBe(Math.Exp(2.0), 1e-13);
        Float128.ToDouble(Float128.Log(Float128.FromDouble(1000.0))).ShouldBe(Math.Log(1000.0), 1e-13);
        // Round-trip: log(exp(x)) ≈ x.
        Float128.ToDouble(Float128.Log(Float128.Exp(Float128.FromDouble(3.25)))).ShouldBe(3.25, 1e-13);
        // Specials.
        Float128.IsInfinity(Float128.Exp(Float128.PositiveInfinity)).ShouldBeTrue();
        Float128.IsZero(Float128.Exp(Float128.NegativeInfinity)).ShouldBeTrue();
        Float128.IsNaN(Float128.Log(Float128.FromDouble(-1.0))).ShouldBeTrue();
        (Float128.ToDouble(Float128.Log(Float128.Zero)) == double.NegativeInfinity).ShouldBeTrue();
    }

    [Fact]
    public void Exp_log_family_and_pow_basic()
    {
        Float128.ToDouble(Float128.Exp2(Float128.FromDouble(10.0))).ShouldBe(1024.0);
        Float128.ToDouble(Float128.Exp10(Float128.FromDouble(3.0))).ShouldBe(1000.0, 1e-12);
        Float128.ToDouble(Float128.Log2(Float128.FromDouble(8.0))).ShouldBe(3.0, 1e-15);
        Float128.ToDouble(Float128.Log10(Float128.FromDouble(1000.0))).ShouldBe(3.0, 1e-15);
        Float128.ToDouble(Float128.Expm1(Float128.Zero)).ShouldBe(0.0);
        Float128.ToDouble(Float128.Expm1(Float128.FromDouble(1.0))).ShouldBe(Math.E - 1.0, 1e-14);
        Float128.ToDouble(Float128.Log1p(Float128.Zero)).ShouldBe(0.0);
        Float128.ToDouble(Float128.Log1p(Float128.FromDouble(1.0))).ShouldBe(Math.Log(2.0), 1e-15);
        // Negative x → atanh of a negative argument (regression: BigInteger >>
        // floors, so the series must terminate on the contribution, not term).
        Float128.ToDouble(Float128.Log1p(Float128.FromDouble(-0.25))).ShouldBe(Math.Log(0.75), 1e-15);

        // pow.
        Float128.ToDouble(Float128.Pow(Float128.FromDouble(2.0), Float128.FromDouble(10.0))).ShouldBe(1024.0);
        Float128.ToDouble(Float128.Pow(Float128.FromDouble(9.0), Float128.FromDouble(0.5))).ShouldBe(3.0, 1e-14);
        Float128.ToDouble(Float128.Pow(Float128.FromDouble(-2.0), Float128.FromDouble(3.0))).ShouldBe(-8.0); // odd int
        Float128.ToDouble(Float128.Pow(Float128.FromDouble(-2.0), Float128.FromDouble(2.0))).ShouldBe(4.0);  // even int
        Float128.IsNaN(Float128.Pow(Float128.FromDouble(-2.0), Float128.FromDouble(0.5))).ShouldBeTrue();    // neg base, frac exp
        Float128.ToDouble(Float128.Pow(Float128.FromDouble(5.0), Float128.Zero)).ShouldBe(1.0);              // x^0 = 1
        Float128.ToDouble(Float128.Pow(Float128.One, Float128.NaN)).ShouldBe(1.0);                            // 1^NaN = 1
    }

    [Fact]
    public void Hyperbolic_functions_basic()
    {
        Float128.ToDouble(Float128.Sinh(Float128.Zero)).ShouldBe(0.0);
        Float128.ToDouble(Float128.Sinh(Float128.One)).ShouldBe(Math.Sinh(1.0), 1e-14);
        Float128.ToDouble(Float128.Cosh(Float128.Zero)).ShouldBe(1.0);
        Float128.ToDouble(Float128.Cosh(Float128.One)).ShouldBe(Math.Cosh(1.0), 1e-14);
        Float128.ToDouble(Float128.Tanh(Float128.One)).ShouldBe(Math.Tanh(1.0), 1e-14);
        Float128.ToDouble(Float128.Tanh(Float128.FromDouble(50.0))).ShouldBe(1.0);   // saturates
        Float128.ToDouble(Float128.Tanh(Float128.FromDouble(-50.0))).ShouldBe(-1.0);
        // Inverses round-trip.
        Float128.ToDouble(Float128.Asinh(Float128.Sinh(Float128.FromDouble(2.0)))).ShouldBe(2.0, 1e-13);
        Float128.ToDouble(Float128.Acosh(Float128.Cosh(Float128.FromDouble(2.0)))).ShouldBe(2.0, 1e-13);
        Float128.ToDouble(Float128.Atanh(Float128.Tanh(Float128.FromDouble(0.5)))).ShouldBe(0.5, 1e-14);
        // Specials.
        Float128.IsInfinity(Float128.Cosh(Float128.PositiveInfinity)).ShouldBeTrue();
        Float128.ToDouble(Float128.Tanh(Float128.PositiveInfinity)).ShouldBe(1.0);
        Float128.IsNaN(Float128.Acosh(Float128.Zero)).ShouldBeTrue();      // x<1
        Float128.IsNaN(Float128.Atanh(Float128.FromDouble(2.0))).ShouldBeTrue(); // |x|>1
        (Float128.ToDouble(Float128.Atanh(Float128.One)) == double.PositiveInfinity).ShouldBeTrue();
    }

    [Fact]
    public void Trig_functions_basic()
    {
        Float128.ToDouble(Float128.Sin(Float128.Zero)).ShouldBe(0.0);
        Float128.ToDouble(Float128.Sin(Float128.FromDouble(1.0))).ShouldBe(Math.Sin(1.0), 1e-14);
        Float128.ToDouble(Float128.Cos(Float128.Zero)).ShouldBe(1.0);
        Float128.ToDouble(Float128.Cos(Float128.FromDouble(1.0))).ShouldBe(Math.Cos(1.0), 1e-14);
        Float128.ToDouble(Float128.Tan(Float128.FromDouble(1.0))).ShouldBe(Math.Tan(1.0), 1e-13);
        // sin²+cos² = 1.
        Float128 a = Float128.FromDouble(0.7);
        Float128 s = Float128.Sin(a), c = Float128.Cos(a);
        Float128.ToDouble(Float128.Add(Float128.Multiply(s, s), Float128.Multiply(c, c))).ShouldBe(1.0, 1e-30);
        // Inverses.
        Float128.ToDouble(Float128.Atan(Float128.FromDouble(1.0))).ShouldBe(Math.Atan(1.0), 1e-14);
        Float128.ToDouble(Float128.Asin(Float128.FromDouble(0.5))).ShouldBe(Math.Asin(0.5), 1e-14);
        Float128.ToDouble(Float128.Acos(Float128.FromDouble(0.5))).ShouldBe(Math.Acos(0.5), 1e-14);
        Float128.ToDouble(Float128.Atan2(Float128.FromDouble(1.0), Float128.FromDouble(1.0))).ShouldBe(Math.PI / 4, 1e-14);
        Float128.ToDouble(Float128.Atan2(Float128.FromDouble(1.0), Float128.FromDouble(-1.0))).ShouldBe(3 * Math.PI / 4, 1e-14);
        // Specials.
        Float128.IsNaN(Float128.Sin(Float128.PositiveInfinity)).ShouldBeTrue();
        Float128.IsNaN(Float128.Asin(Float128.FromDouble(2.0))).ShouldBeTrue();
        Float128.ToDouble(Float128.Atan(Float128.PositiveInfinity)).ShouldBe(Math.PI / 2, 1e-14);
    }

    [Fact]
    public void Ieee_misc_functions_and_constants()
    {
        // Constants.
        Float128.ToDouble(Float128.Pi).ShouldBe(Math.PI, 1e-15);
        Float128.ToDouble(Float128.Tau).ShouldBe(Math.Tau, 1e-15);
        Float128.ToDouble(Float128.E).ShouldBe(Math.E, 1e-15);
        Float128.IsInfinity(Float128.MaxValue).ShouldBeFalse();
        Float128.IsInfinity(Float128.BitIncrement(Float128.MaxValue)).ShouldBeTrue(); // nextUp(max)=inf

        // ScaleB / ILogB.
        Float128.ToDouble(Float128.ScaleB(Float128.FromDouble(3.0), 4)).ShouldBe(48.0);   // 3·2^4
        Float128.ILogB(Float128.FromDouble(1.0)).ShouldBe(0);
        Float128.ILogB(Float128.FromDouble(8.0)).ShouldBe(3);
        Float128.ILogB(Float128.FromDouble(0.5)).ShouldBe(-1);

        // IEEE remainder (nearest), distinct from fmod.
        Float128.ToDouble(Float128.Ieee754Remainder(Float128.FromDouble(5.0), Float128.FromDouble(3.0))).ShouldBe(-1.0); // 5 - 2*3
        Float128.ToDouble(Float128.Fmod(Float128.FromDouble(5.0), Float128.FromDouble(3.0))).ShouldBe(2.0);             // contrast

        // nextUp/nextDown bracket the value.
        (Float128.BitIncrement(Float128.One) > Float128.One).ShouldBeTrue();
        (Float128.BitDecrement(Float128.One) < Float128.One).ShouldBeTrue();
        Float128.ToDouble(Float128.BitIncrement(Float128.Zero)).ShouldBe(0.0); // smallest subnormal narrows to 0
        Float128.IsNegative(Float128.BitDecrement(Float128.Zero)).ShouldBeTrue();

        // RootN.
        Float128.ToDouble(Float128.RootN(Float128.FromDouble(32.0), 5)).ShouldBe(2.0, 1e-13);
        Float128.ToDouble(Float128.RootN(Float128.FromDouble(-32.0), 5)).ShouldBe(-2.0, 1e-13); // odd root of negative
        Float128.IsNaN(Float128.RootN(Float128.FromDouble(-4.0), 2)).ShouldBeTrue();            // even root of negative
    }

    [Fact]
    public void Pi_scaled_and_misc_generic_math()
    {
        Float128.ToDouble(Float128.SinPi(Float128.FromDouble(0.5))).ShouldBe(1.0, 1e-30);
        Float128.IsZero(Float128.SinPi(Float128.FromInt64(3))).ShouldBeTrue();   // exact 0 at integers
        Float128.ToDouble(Float128.CosPi(Float128.FromInt64(2))).ShouldBe(1.0, 1e-30);
        Float128.ToDouble(Float128.Exp2M1(Float128.FromDouble(3.0))).ShouldBe(7.0, 1e-13);   // 2^3-1
        Float128.ToDouble(Float128.Log2P1(Float128.FromDouble(7.0))).ShouldBe(3.0, 1e-14);   // log2(8)
        Float128.ToDouble(Float128.DegreesToRadians(Float128.FromInt64(180))).ShouldBe(Math.PI, 1e-15);
        Float128.ToDouble(Float128.RadiansToDegrees(Float128.Pi)).ShouldBe(180.0, 1e-13);

        // Predicates.
        Float128.IsNormal(Float128.One).ShouldBeTrue();
        Float128.IsSubnormal(Float128.Epsilon).ShouldBeTrue();
        Float128.IsInteger(Float128.FromInt64(5)).ShouldBeTrue();
        Float128.IsInteger(Float128.FromDouble(5.5)).ShouldBeFalse();
        Float128.IsEvenInteger(Float128.FromInt64(4)).ShouldBeTrue();
        Float128.IsOddInteger(Float128.FromInt64(3)).ShouldBeTrue();

        // Min/Max/Clamp/Sign.
        Float128.ToDouble(Float128.Max(Float128.One, Float128.FromInt64(2))).ShouldBe(2.0);
        Float128.IsNaN(Float128.Max(Float128.NaN, Float128.One)).ShouldBeTrue();          // NaN-propagating
        Float128.ToDouble(Float128.MaxNumber(Float128.NaN, Float128.One)).ShouldBe(1.0);  // NaN-ignoring
        Float128.ToDouble(Float128.Clamp(Float128.FromInt64(5), Float128.Zero, Float128.One)).ShouldBe(1.0);
        Float128.Sign(Float128.FromDouble(-3.0)).ShouldBe(-1);
        Float128.Sign(Float128.Zero).ShouldBe(0);
        Should.Throw<ArithmeticException>(() => Float128.Sign(Float128.NaN));
    }

    // Generic helpers — only compile if Float128 satisfies the interfaces.
    private static T GenericSum<T>(T a, T b) where T : INumberBase<T> => a + b;
    private static T GenericSqrt<T>(T x) where T : IRootFunctions<T> => T.Sqrt(x);
    private static T GenericHypot<T>(T a, T b) where T : IRootFunctions<T> => T.Hypot(a, b);
    private static T GenericPiTimesE<T>() where T : IFloatingPointIeee754<T> => T.Pi * T.E;

    [Fact]
    public void Works_through_IBinaryFloatingPointIeee754()
    {
        Float128.ToDouble(GenericSum(Float128.One, Float128.FromInt64(2))).ShouldBe(3.0);
        Float128.ToDouble(GenericSqrt(Float128.FromInt64(2))).ShouldBe(Math.Sqrt(2.0), 1e-15);
        Float128.ToDouble(GenericHypot(Float128.FromInt64(3), Float128.FromInt64(4))).ShouldBe(5.0, 1e-15);
        Float128.ToDouble(GenericPiTimesE<Float128>()).ShouldBe(Math.PI * Math.E, 1e-14);
        // Static-virtual constants/predicates via the interface contract.
        Float128.IsNaN(Float128.NaN).ShouldBeTrue();
        Float128.ToDouble(Float128.MaxValue).ShouldBe(double.PositiveInfinity); // > double range
    }

    [Fact]
    public void Parse_and_format_round_trip()
    {
        Float128.ToDouble(Float128.Parse("3.14159265358979", null)).ShouldBe(3.14159265358979, 1e-15);
        Float128.ToDouble(Float128.Parse("1.5e10", null)).ShouldBe(1.5e10);
        Float128.ToDouble(Float128.Parse("-0.001", null)).ShouldBe(-0.001, 1e-18);
        Float128.IsInfinity(Float128.Parse("inf", null)).ShouldBeTrue();
        Float128.IsNaN(Float128.Parse("NaN", null)).ShouldBeTrue();
        // Full-precision round-trip: format a quad value with > 34 sig digits,
        // parse it back, and require bit-for-bit equality.
        Float128 x = Float128.Divide(Float128.One, Float128.FromInt64(3));
        Float128.Parse(x.ToString("E45", null), null).Bits.ShouldBe(x.Bits);
        Float128.TryParse("not a number", null, out _).ShouldBeFalse();
    }

    [Fact]
    public void Relational_operators_follow_ieee()
    {
        Float128 one = Float128.One, two = Float128.FromInt64(2);
        (one < two).ShouldBeTrue();
        (two < one).ShouldBeFalse();
#pragma warning disable CS1718 // intentional self-comparison: checks `<=` reflexivity (x <= x)
        (one <= one).ShouldBeTrue();
#pragma warning restore CS1718
        (two > one).ShouldBeTrue();
        (Float128.Negate(two) < Float128.Negate(one)).ShouldBeTrue(); // -2 < -1
        (Float128.NegativeInfinity < Float128.PositiveInfinity).ShouldBeTrue();
        // NaN is unordered: every relational operator is false.
        (Float128.NaN < one).ShouldBeFalse();
        (Float128.NaN >= one).ShouldBeFalse();
        (one < Float128.NaN).ShouldBeFalse();
    }
}
