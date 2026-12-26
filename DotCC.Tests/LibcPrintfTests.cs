#nullable enable

using System;
using System.Text;
using DotCC.Libc;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// The printf formatter in memory, through <c>snprintf</c> (the fluent builder) and
/// <c>vsnprintf</c> (a <c>va_list</c>): widths, precisions, <c>*</c>, flags and length
/// modifiers as C has them (C11 7.21.6.1, GH #399). The expected strings are gcc's.
/// </summary>
public sealed unsafe class LibcPrintfTests
{
    /// <summary>What <paramref name="fmt"/> formats to through <c>snprintf</c>, its arguments added by <paramref name="args"/>.</summary>
    private static string Sn(string fmt, Func<SprintfBuilder, SprintfBuilder> args)
    {
        var bytes = Encoding.UTF8.GetBytes(fmt + "\0");
        var dst = stackalloc byte[512];
        fixed (byte* f = bytes)
        {
            var n = args(snprintf(dst, 512, f)).Done();
            return Encoding.Latin1.GetString(dst, n);
        }
    }

    /// <summary>What <paramref name="fmt"/> formats to through <c>vsnprintf</c> with a <c>va_list</c> of <paramref name="args"/>.</summary>
    private static string Vs(string fmt, params VaArg[] args)
    {
        var bytes = Encoding.UTF8.GetBytes(fmt + "\0");
        var dst = stackalloc byte[512];
        fixed (byte* f = bytes)
        {
            var n = vsnprintf(dst, 512, f, new VaList(args));
            return Encoding.Latin1.GetString(dst, n);
        }
    }

    // ---- the four lines of #399 ---------------------------------------

    [Fact]
    public void Precision_and_alternate_form_on_longs()
    {
        Sn("[%.3lu] [%#lx]", b => b.Arg(5UL).Arg(255UL)).ShouldBe("[005] [0xff]");
        Vs("[%.3lu] [%#lx]", 5UL, 255UL).ShouldBe("[005] [0xff]");
    }

    [Fact]
    public void Precision_pads_hex_and_octal()
    {
        Sn("[%.8x] [%.4o]", b => b.Arg(0xabcu).Arg(8u)).ShouldBe("[00000abc] [0010]");
        Vs("[%.8x] [%.4o]", 0xabcu, 8u).ShouldBe("[00000abc] [0010]");
    }

    [Fact]
    public void Star_width_and_precision_take_arguments()
    {
        Sn("[%*d] [%-*d] [%.*f]", b => b.Arg(5).Arg(42).Arg(4).Arg(7).Arg(2).Arg(3.14159))
            .ShouldBe("[   42] [7   ] [3.14]");
        Vs("[%*d] [%-*d] [%.*f]", 5, 42, 4, 7, 2, 3.14159).ShouldBe("[   42] [7   ] [3.14]");
    }

    [Fact]
    public void The_j_and_t_modifiers_are_read()
    {
        Sn("[%jd] [%td]", b => b.Arg(9L).Arg(8L)).ShouldBe("[9] [8]");
        Vs("[%jd] [%td]", 9L, 8L).ShouldBe("[9] [8]");
    }

    // ---- star ----------------------------------------------------------

    [Fact]
    public void A_negative_star_width_left_justifies_and_a_negative_precision_is_none()
    {
        Sn("[%*d] [%.*d]", b => b.Arg(-4).Arg(7).Arg(-1).Arg(0)).ShouldBe("[7   ] [0]");
        Vs("[%*d] [%.*d]", -4, 7, -1, 0).ShouldBe("[7   ] [0]");
    }

    // ---- flags and precision -------------------------------------------

    [Fact]
    public void Zero_flag_goes_after_the_sign_and_the_prefix()
    {
        Sn("[%05d] [%+06d] [%#08x] [% 05d]", b => b.Arg(-42).Arg(42).Arg(255).Arg(7))
            .ShouldBe("[-0042] [+00042] [0x0000ff] [ 0007]");
        Vs("[%05d] [%+06d] [%#08x] [% 05d]", -42, 42, 255, 7).ShouldBe("[-0042] [+00042] [0x0000ff] [ 0007]");
    }

    [Fact]
    public void A_precision_or_minus_turns_the_zero_flag_off()
    {
        Sn("[%08.3d] [%-05d]", b => b.Arg(7).Arg(3)).ShouldBe("[     007] [3    ]");
        Vs("[%08.3d] [%-05d]", 7, 3).ShouldBe("[     007] [3    ]");
    }

    [Fact]
    public void Precision_zero_prints_nothing_for_zero()
    {
        Sn("[%.0d] [%.0x] [%+.0d] [%5.0d]", b => b.Arg(0).Arg(0).Arg(0).Arg(0)).ShouldBe("[] [] [+] [     ]");
        Vs("[%.0d] [%.0x] [%+.0d] [%5.0d]", 0, 0, 0, 0).ShouldBe("[] [] [+] [     ]");
    }

    [Fact]
    public void Alternate_form_leaves_a_zero_alone_and_gives_octal_one_leading_zero()
    {
        Sn("[%#x] [%#X] [%#o] [%#o] [%#.4o] [%#.0o]", b => b.Arg(0).Arg(255).Arg(0).Arg(8).Arg(8).Arg(0))
            .ShouldBe("[0] [0XFF] [0] [010] [0010] [0]");
        Vs("[%#x] [%#X] [%#o] [%#o] [%#.4o] [%#.0o]", 0, 255, 0, 8, 8, 0).ShouldBe("[0] [0XFF] [0] [010] [0010] [0]");
    }

    [Fact]
    public void Plus_and_space_count_for_d_and_i_only()
    {
        Sn("[%+u] [% x] [%+i] [% d]", b => b.Arg(5).Arg(5).Arg(5).Arg(5)).ShouldBe("[5] [5] [+5] [ 5]");
        Vs("[%+u] [% x] [%+i] [% d]", 5, 5, 5, 5).ShouldBe("[5] [5] [+5] [ 5]");
    }

    // ---- the conversion decides the sign -------------------------------

    [Fact]
    public void The_conversion_decides_the_sign_and_hh_h_narrow()
    {
        Sn("[%d] [%u] [%x]", b => b.Arg(4294967295u).Arg(-1).Arg(-1)).ShouldBe("[-1] [4294967295] [ffffffff]");
        Vs("[%d] [%u] [%x]", 4294967295u, -1, -1).ShouldBe("[-1] [4294967295] [ffffffff]");
        Sn("[%hhd] [%hhx] [%hd] [%hu]", b => b.Arg(300).Arg(-1).Arg(70000).Arg(-1)).ShouldBe("[44] [ff] [4464] [65535]");
        Vs("[%hhd] [%hhx] [%hd] [%hu]", 300, -1, 70000, -1).ShouldBe("[44] [ff] [4464] [65535]");
    }

    [Fact]
    public void A_64_bit_argument_keeps_its_bits()
    {
        Sn("[%d] [%llu] [%llx] [%zu]", b => b.Arg(5_000_000_000L).Arg(ulong.MaxValue).Arg(-1L).Arg(7UL))
            .ShouldBe("[5000000000] [18446744073709551615] [ffffffffffffffff] [7]");
        Vs("[%ld] [%llu] [%llx] [%zu]", 5_000_000_000L, ulong.MaxValue, -1L, 7UL)
            .ShouldBe("[5000000000] [18446744073709551615] [ffffffffffffffff] [7]");
    }

    [Fact]
    public void An_int128_above_long_max_keeps_its_value()
    {
        // Only the FILE* builder takes an Int128 (the zig print path goes through it).
        var big = (Int128)ulong.MaxValue;
        var sink = new System.IO.StringWriter();
        new PrintfBuilder(sink, "[%d] [%u] [%x]"u8).Arg(big).Arg(big).Arg(big).Done();
        sink.ToString().ShouldBe("[18446744073709551615] [18446744073709551615] [ffffffffffffffff]");
    }

    // ---- %n, and conversions with nothing to take -----------------------

    [Fact]
    public void Percent_n_stores_the_count_at_the_size_its_modifier_names()
    {
        var i = stackalloc int[1];
        var s = stackalloc short[2];
        var c = stackalloc sbyte[2];
        var l = stackalloc long[1];
        i[0] = -1; s[0] = -1; s[1] = 9; c[0] = -1; c[1] = 9; l[0] = -1;
        var pi = (void*)i; var ps = (void*)s; var pc = (void*)c; var pl = (void*)l;
        Sn("ab%n%hn%hhn%lnc", b => b.Arg(pi).Arg(ps).Arg(pc).Arg(pl)).ShouldBe("abc");
        (i[0], s[0], s[1], c[0], c[1], l[0]).ShouldBe((2, (short)2, (short)9, (sbyte)2, (sbyte)9, 2L));
        i[0] = -1;
        Vs("abc%n", pi).ShouldBe("abc");
        i[0].ShouldBe(3);
    }

    [Fact]
    public void A_conversion_with_no_argument_left_or_an_unknown_one_is_printed_as_it_stands()
    {
        Sn("a %d %5.2d", b => b.Arg(1)).ShouldBe("a 1 %5.2d");
        Sn("%y %d %", b => b.Arg(2)).ShouldBe("%y 2 %");
        Sn("%*d|", b => b.Arg(3)).ShouldBe("%*d|");
        Vs("a %d %5.2d", 1).ShouldBe("a 1 %5.2d");
        Vs("%y %d", 2).ShouldBe("%y 2");
    }

    // ---- other conversions keep working ---------------------------------

    [Fact]
    public void Strings_characters_floats_and_wide_arguments()
    {
        var narrow = L("hi\0"u8);
        Sn("[%-4s] [%.1s] [%3c] [%08.2f]", b => b.Arg(narrow).Arg(narrow).Arg(65).Arg(-1.5))
            .ShouldBe("[hi  ] [h] [  A] [-0001.50]");
        fixed (char* wide = "wide\0")
        {
            Vs("[%s] [%ls] [%lc] [%.1f]", (void*)narrow, (void*)wide, 66, 2.5)
                .ShouldBe("[hi] [wide] [B] [2.5]");
        }
    }

    // ---- the float conversions (GH #275) --------------------------------

    /// <summary>Both routes to the formatter must give <paramref name="expected"/> for doubles.</summary>
    private static void Floats(string fmt, string expected, params double[] values)
    {
        Sn(fmt, b => { foreach (var v in values) { b = b.Arg(v); } return b; }).ShouldBe(expected);
        Vs(fmt, Array.ConvertAll(values, v => (VaArg)v)).ShouldBe(expected);
    }

    [Fact]
    public void G_has_precision_6_and_picks_the_style_from_the_rounded_exponent()
    {
        Floats("[%g] [%g] [%g] [%.3g] [%g] [%e] [%f]",
            "[0.333333] [1.23457e+06] [0.3] [0.333] [100] [3.333333e-01] [0.333333]",
            1.0 / 3, 1234567.0, 0.1 + 0.2, 1.0 / 3, 100.0, 1.0 / 3, 1.0 / 3);
        Floats("[%g] [%g] [%g] [%g]", "[999999] [1e+06] [100000] [1e+06]", 999999.4, 999999.5, 100000.0, 1000000.0);
        Floats("[%g] [%g] [%g] [%g]", "[0.0001] [1e-05] [0.0001] [1e+100]", 0.0001, 0.00001, 0.00009999995, 1e100);
        Floats("[%g] [%g] [%G] [%G]", "[0] [-0] [1E-10] [2.5E+20]", 0.0, -0.0, 1e-10, 2.5e20);
        Floats("[%.0g] [%.0g] [%.1g] [%.10g]", "[2] [0] [1e+01] [0.1]", 2.5, 0.0, 9.6, 0.1);
    }

    [Fact]
    public void E_has_at_least_two_exponent_digits()
    {
        Floats("[%e] [%E] [%e] [%e]", "[3.333333e-01] [1.234568E+04] [0.000000e+00] [-0.000000e+00]",
            1.0 / 3, 12345.678, 0.0, -0.0);
        Floats("[%e] [%e] [%.0e] [%E]", "[1.000000e+100] [1.000000e-100] [2e+00] [4.940656E-324]",
            1e100, 1e-100, 2.5, double.Epsilon);
    }

    [Fact]
    public void The_alternate_form_keeps_the_point_and_the_zeros_of_g()
    {
        Floats("[%#.0e] [%#.0f] [%#e] [%#.0E]", "[3.e+00] [3.] [1.000000e+00] [-3.E+00]", 3.0, 3.0, 1.0, -3.0);
        Floats("[%#g] [%#.3g] [%#g] [%#.0g]", "[1.00000] [100.] [1.00000e+06] [3.]", 1.0, 100.0, 1e6, 3.0);
    }

    [Fact]
    public void Plus_and_space_follow_the_sign_bit()
    {
        Floats("[%+f] [% f] [%+e] [%+g]", "[-0.000000] [-0.000000] [-0.000000e+00] [-0]", -0.0, -0.0, -0.0, -0.0);
        Floats("[%+.1f] [% f]", "[-0.0] [ 0.000000]", -0.04, 0.0);
    }

    [Fact]
    public void The_zero_flag_stays_with_a_precision_and_pads_infinity_with_spaces()
    {
        Floats("[%010.2f] [%+010.2f] [%012.3e] [%010g]", "[-000001.50] [+000001.50] [-001.500e+00] [-0000001.5]",
            -1.5, 1.5, -1.5, -1.5);
        Floats("[%010f] [%+010.3e] [%-010g|] [%010.2G]", "[       inf] [      -inf] [inf       |] [      -INF]",
            double.PositiveInfinity, double.NegativeInfinity, double.PositiveInfinity, double.NegativeInfinity);
    }

    [Fact]
    public void Hex_floats_round_ties_to_even_and_zero_has_no_point()
    {
        Floats("[%a] [%A] [%.2a] [%a]", "[0x0p+0] [-0X0P+0] [0x0.00p+0] [0x1p+0]", 0.0, -0.0, 0.0, 1.0);
        Floats("[%.0a] [%.0a] [%.0a] [%.1a] [%.1a]", "[0x2p+0] [0x1p+1] [0x1p+0] [0x1.0p+0] [0x1.2p+0]",
            1.5, 2.5, 1.25, 1.03125, 1.09375);
        Floats("[%.1a] [%.1a] [%.15a]", "[0x2.0p+0] [0x1.1p+0] [0x1.800000000000000p+0]",
            1.96875, 1.031494140625, 1.5);
        Floats("[%a] [%.3a]", "[0x0.0000000000001p-1022] [0x0.800p-1022]", double.Epsilon, BitConverter.Int64BitsToDouble(0x0008_0000_0000_0000));
        Floats("[%#a] [%#.0a] [%+a] [% a]", "[0x1.p+0] [0x0.p+0] [+0x1.8p+0] [ 0x1.8p+0]", 1.0, 0.0, 1.5, 1.5);
        Floats("[%012a] [%+012.2A] [%-12a|] [%010a]", "[0x00001.8p+0] [+0X001.80P+0] [-0x1p+0     |] [      -inf]",
            1.5, 1.5, -1.0, double.NegativeInfinity);
    }

    [Fact]
    public void A_Float128_is_laid_out_as_a_double_is()
    {
        var third = (Float128)1 / 3;
        Sn("[%Lg] [%Le] [%Lg] [%Lg]", b => b.Arg(third).Arg(third).Arg((Float128)1234567).Arg((Float128)999999.5))
            .ShouldBe("[0.333333] [3.333333e-01] [1.23457e+06] [1e+06]");
        Sn("[%#Lg] [%#.0Le] [%#.0Lf]", b => b.Arg((Float128)1).Arg((Float128)3).Arg((Float128)3))
            .ShouldBe("[1.00000] [3.e+00] [3.]");
        Sn("[%+Lf] [%Le] [%+Lg] [%.0Lf]",
            b => b.Arg(Float128.NegativeZero).Arg(Float128.NegativeZero).Arg(Float128.NegativeZero).Arg((Float128)(-0.25)))
            .ShouldBe("[-0.000000] [-0.000000e+00] [-0] [-0]");
        Sn("[%012.3Lf] [%+012.3Le] [%010Lf] [%+LG]",
            b => b.Arg((Float128)(-1.5)).Arg((Float128)1.5).Arg(Float128.NegativeInfinity).Arg(Float128.PositiveInfinity))
            .ShouldBe("[-0000001.500] [+001.500e+00] [      -inf] [+INF]");
    }
}
