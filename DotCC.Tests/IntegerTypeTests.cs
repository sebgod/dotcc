#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The rules for integer types that <c>DotCC.Lib/Ir/CType.Integers.cs</c> keeps for both front ends: which values a type of
/// N bits has, what a conversion to it makes of any other value, and the type that two operands meet at, which C and zig
/// decide differently. Each rule is held against a count over every value of the small types, and C's against gcc.
/// </summary>
public sealed class IntegerTypeTests
{
    private static CType.Prim U(int bits) => CType.IntegerOf(bits, signed: false);
    private static CType.Prim I(int bits) => CType.IntegerOf(bits, signed: true);

    /// <summary>Every integer type of up to <paramref name="bits"/> bits.</summary>
    private static IEnumerable<CType.Prim> TypesUpTo(int bits) =>
        Enumerable.Range(1, bits).SelectMany(n => new[] { U(n), I(n) });

    /// <summary>Every value of a small type, counted from its width alone.</summary>
    private static List<int> ValuesOf(CType.Prim t)
    {
        var count = 1 << t.Bits;
        return Enumerable.Range(t.Signed ? -count / 2 : 0, count).ToList();
    }

    [Fact]
    public void A_width_that_C_has_a_type_of_is_that_type()
    {
        U(8).ShouldBe(CType.UChar);
        I(8).ShouldBe(CType.SChar);
        U(16).ShouldBe(CType.UShort);
        I(16).ShouldBe(CType.Short);
        U(32).ShouldBe(CType.UInt);
        I(32).ShouldBe(CType.Int);
        U(64).ShouldBe(CType.ULong);
        I(64).ShouldBe(CType.Long);
        U(128).ShouldBe(CType.UInt128);
        I(128).ShouldBe(CType.Int128);
    }

    [Fact]
    public void Any_other_width_is_a_type_of_its_own()
    {
        U(21).ShouldBe(U(21));
        U(21).ShouldNotBe(I(21));
        U(21).ShouldNotBe(U(32));
        U(21).Name.ShouldBe("u21");
        CType.UnsignedOf(I(21)).ShouldBe(U(21));
        CType.UnsignedOf((CType.Prim)CType.LongLong).ShouldBe(CType.ULongLong);
        Should.Throw<ArgumentOutOfRangeException>(() => I(0));   // zig: "signed integer cannot have bit width 0"
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(5, 1, false)]
    [InlineData(8, 1, true)]
    [InlineData(9, 2, false)]
    [InlineData(16, 2, true)]
    [InlineData(17, 4, false)]
    [InlineData(32, 4, true)]
    [InlineData(33, 8, false)]
    [InlineData(64, 8, true)]
    [InlineData(65, 16, false)]
    [InlineData(128, 16, true)]
    public void A_type_is_stored_in_the_smallest_machine_integer_that_holds_it(int bits, int bytes, bool fills)
    {
        foreach (var t in new[] { U(bits), I(bits) })
        {
            t.Bytes.ShouldBe(bytes);
            t.FillsStorage.ShouldBe(fills);
            // What a machine computes in: C's `int` for anything narrower, else the standard type of that size.
            t.Computed.ShouldBe(bytes < 4 ? CType.Int : CType.IntegerOf(bytes * 8, t.Signed));
        }
    }

    [Fact]
    public void A_type_holds_the_values_its_bits_can_write()
    {
        foreach (var t in TypesUpTo(9))
        {
            var values = ValuesOf(t);
            t.Range.ShouldBe((values.Min(), values.Max()));
            for (var v = -600; v <= 600; v++) { t.Holds(v).ShouldBe(values.Contains(v), $"{t.Name} {v}"); }
        }
        U(64).Range.Max.ShouldBe(ulong.MaxValue);
        I(64).Range.ShouldBe((long.MinValue, long.MaxValue));
        U(0).Range.ShouldBe((0, 0));
    }

    [Fact]
    public void A_conversion_keeps_the_value_modulo_two_to_the_width()
    {
        foreach (var t in TypesUpTo(9))
        {
            for (var v = -1100; v <= 1100; v++)
            {
                var wrapped = t.Wrap(v);
                t.Holds(wrapped).ShouldBeTrue($"{t.Name} {v}");
                ((v - wrapped) % (1 << t.Bits)).ShouldBe(0, $"{t.Name} {v}");
            }
        }
        foreach (var v in new long[] { 0, -1, 127, 128, 255, 256, -129, 40000, -40000, int.MinValue, uint.MaxValue, long.MinValue, long.MaxValue })
        {
            I(8).Wrap(v).ShouldBe(unchecked((sbyte)v));
            U(16).Wrap(v).ShouldBe(unchecked((ushort)v));
            I(32).Wrap(v).ShouldBe(unchecked((int)v));
            U(64).Wrap(v).ShouldBe(unchecked((ulong)v));
        }
        U(0).Wrap(7).ShouldBe(0);
    }

    [Fact]
    public void A_checked_operator_stops_at_the_nearest_value_or_says_that_it_wrapped()
    {
        foreach (var t in TypesUpTo(5))
        {
            var values = ValuesOf(t);
            var (min, max) = (values.Min(), values.Max());
            foreach (var (a, b) in values.SelectMany(a => values.Select(b => (a, b))))
            {
                foreach (var (op, exact) in new[] { (BinOp.Add, a + b), (BinOp.Sub, a - b), (BinOp.Mul, a * b), (BinOp.Shl, a << (b & 7)) })
                {
                    var right = op == BinOp.Shl ? b & 7 : b;
                    t.Saturated(op, a, right).ShouldBe(Math.Clamp(exact, min, max), $"{t.Name} {a} {op} {right}");
                    t.WithOverflow(op, a, right).ShouldBe((t.Wrap(exact), !values.Contains(exact)), $"{t.Name} {a} {op} {right}");
                }
            }
        }
    }

    [Fact]
    public void A_checked_operator_is_exact_where_its_result_is_past_an_Int128()
    {
        U(64).Saturated(BinOp.Mul, ulong.MaxValue, ulong.MaxValue).ShouldBe(ulong.MaxValue);
        U(64).WithOverflow(BinOp.Mul, ulong.MaxValue, ulong.MaxValue).ShouldBe((1, true));
        U(64).Saturated(BinOp.Shl, 1, uint.MaxValue).ShouldBe(ulong.MaxValue);
        U(64).Saturated(BinOp.Shl, 0, uint.MaxValue).ShouldBe(0);
        I(128).Saturated(BinOp.Add, Int128.MaxValue, 1).ShouldBe(Int128.MaxValue);
        I(128).WithOverflow(BinOp.Add, Int128.MaxValue, 1).ShouldBe((Int128.MinValue, true));
        U(128).WithOverflow(BinOp.Mul, Int128.One << 100, Int128.One << 101).ShouldBe((0, true));
        // The upper half of a u128 is out of reach, and no answer is better than a wrong one.
        U(128).Saturated(BinOp.Add, Int128.MaxValue, 1).ShouldBeNull();
        U(128).WithOverflow(BinOp.Sub, 1, 2).ShouldBeNull();
        U(128).WithOverflow(BinOp.Add, Int128.MinValue, 1).ShouldBeNull();   // how a u128 of 2^127 reads in an Int128
    }

    [Fact]
    public void The_narrowest_type_of_a_range_holds_it_and_none_narrower_does()
    {
        for (var min = -40; min <= 40; min++)
        {
            for (var max = min; max <= 40; max++)
            {
                var t = CType.IntegerFitting(min, max);
                t.Signed.ShouldBe(min < 0);
                (t.Holds(min) && t.Holds(max)).ShouldBeTrue($"{t.Name} {min}..{max}");
                if (t.Bits > 1)
                {
                    var narrower = CType.IntegerOf(t.Bits - 1, t.Signed);
                    (narrower.Holds(min) && narrower.Holds(max)).ShouldBeFalse($"{narrower.Name} {min}..{max}");
                }
            }
        }
        CType.IntegerFitting(0, 0).ShouldBe(U(0));
    }

    /// <summary>C11 6.3.1.8, as gcc answers <c>_Generic(a + b, …)</c> on x86-64 Linux: the row and the column are the
    /// operands' types, the number is the sum's, all in the order of <see cref="ArithmeticTypes"/>.</summary>
    private static readonly int[][] GccUsualConversions =
    [
        [0, 1, 2, 3, 4, 5],
        [1, 1, 2, 3, 4, 5],
        [2, 2, 2, 3, 4, 5],
        [3, 3, 3, 3, 5, 5],
        [4, 4, 4, 5, 4, 5],
        [5, 5, 5, 5, 5, 5],
    ];

    private static readonly CType[] ArithmeticTypes = [CType.Int, CType.UInt, CType.Long, CType.ULong, CType.LongLong, CType.ULongLong];

    [Fact]
    public void Operands_in_C_meet_at_the_type_gcc_gives_them()
    {
        for (var a = 0; a < ArithmeticTypes.Length; a++)
        {
            for (var b = 0; b < ArithmeticTypes.Length; b++)
            {
                CType.UsualArithmetic(ArithmeticTypes[a], ArithmeticTypes[b]).ShouldBe(ArithmeticTypes[GccUsualConversions[a][b]],
                    $"{ArithmeticTypes[a].Describe()} + {ArithmeticTypes[b].Describe()}");
            }
        }
        // Everything narrower is promoted to int first, whatever its sign.
        foreach (var small in new[] { CType.Bool, CType.Char, CType.UChar, CType.SChar, CType.Short, CType.UShort })
        {
            CType.IntegerPromote(small).ShouldBe(CType.Int);
            CType.UsualArithmetic(small, small).ShouldBe(CType.Int);
            CType.UsualArithmetic(small, CType.UInt).ShouldBe(CType.UInt);
        }
    }

    [Fact]
    public void An_integer_in_zig_widens_into_a_type_that_holds_all_its_values()
    {
        foreach (var from in TypesUpTo(7))
        {
            foreach (var to in TypesUpTo(7))
            {
                CType.Widens(from, to).ShouldBe(ValuesOf(from).All(v => to.Holds(v)), $"{from.Name} to {to.Name}");
            }
        }
    }

    [Fact]
    public void Operands_in_zig_meet_at_the_one_the_other_widens_into()
    {
        foreach (var a in TypesUpTo(7))
        {
            foreach (var b in TypesUpTo(7))
            {
                var peer = CType.PeerInteger(a, b);
                peer.ShouldBe(CType.Widens(a, b) ? b : CType.Widens(b, a) ? a : null, $"{a.Name} and {b.Name}");
                CType.PeerInteger(b, a).ShouldBe(peer);
            }
        }
        // zig promotes nothing: two u8 are a u8, where C has an int.
        CType.PeerInteger(U(8), U(8)).ShouldBe(U(8));
        CType.PeerInteger(I(16), U(16)).ShouldBeNull();
        CType.PeerInteger((CType.Prim)CType.ComptimeInt, U(5)).ShouldBe(U(5));
    }

    [Fact]
    public void A_comparison_is_known_when_every_value_answers_it_alike()
    {
        BinOp[] comparisons = [BinOp.Eq, BinOp.Ne, BinOp.Lt, BinOp.Le, BinOp.Gt, BinOp.Ge];
        static bool Holds(BinOp op, int a, int b) => op switch
        {
            BinOp.Eq => a == b, BinOp.Ne => a != b, BinOp.Lt => a < b, BinOp.Le => a <= b, BinOp.Gt => a > b, _ => a >= b,
        };
        foreach (var t in TypesUpTo(4).Append(U(0)))
        {
            var values = ValuesOf(t);
            for (var known = -20; known <= 20; known++)
            {
                foreach (var op in comparisons)
                {
                    var answers = values.Select(x => Holds(op, known, x)).Distinct().ToList();
                    CType.OnlyAnswer(op, known, t).ShouldBe(answers.Count == 1 ? answers[0] : null, $"{known} {op} {t.Name}");
                }
            }
        }
        // The upper half of a u128 is beyond what the rule can see, so it does not claim to know.
        CType.OnlyAnswer(BinOp.Ge, Int128.MaxValue, U(128)).ShouldBeNull();
        CType.OnlyAnswer(BinOp.Lt, -1, U(128)).ShouldBe(true);
    }
}
