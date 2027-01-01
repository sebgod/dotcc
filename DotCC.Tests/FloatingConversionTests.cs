#nullable enable

using System;
using System.IO;
using System.Numerics;
using DotCC;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The conversions C# does not do by itself. Between <c>_Bool</c> and the other
/// arithmetic types and enums (GH #458): the emitted text of each kind of store,
/// and the operators of <see cref="CBool"/>, end-to-end in <c>bool-to-floating/</c>
/// and <c>bool-wide/</c>. Between a 128-bit integer and the floating types (GH
/// #441): the emitted text and the runtime's <c>Libc.ToFloat</c>, end-to-end in
/// <c>int128-floating/</c>. From a <c>_Float128</c> into a narrower type, and its
/// conditions (GH #442): the emitted text, end-to-end in <c>float128-stores/</c>;
/// the runtime's operators are in <see cref="Float128Tests"/>.
/// </summary>
public sealed class FloatingConversionTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-fconv-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>A program whose <c>main</c> holds a <c>_Bool b</c> and then <paramref name="statements"/>.</summary>
    private static string EmitInMain(string statements) => Emit($$"""
        enum E { E0, E1 };
        struct S { double d; unsigned char u; };
        void take(double x, unsigned char y) { (void)x; (void)y; }
        int main(int argc, char **argv)
        {
            _Bool b = argc;
            {{statements}}
            return 0;
        }
        """);

    [Theory]
    [InlineData("int c = argc; double d = (_Bool)c;", "double d = (double)((CBool)c);")]
    [InlineData("float f = (_Bool)5;", "float f = (float)(")]
    [InlineData("double d = 1; d += b;", "d += (double)(b);")]
    [InlineData("unsigned char u = b;", "byte u = (byte)(b);")]
    public void statements_of_the_issue(string source, string expected)
        => EmitInMain(source).ShouldContain(expected);

    [Theory]
    [InlineData("signed char x = b;", "sbyte x = (sbyte)(b);")]
    [InlineData("short x = b;", "short x = (short)(b);")]
    [InlineData("unsigned short x = b;", "ushort x = (ushort)(b);")]
    [InlineData("unsigned x = b;", "uint x = (uint)(b);")]
    [InlineData("unsigned long x = b;", "ulong x = (ulong)(b);")]
    [InlineData("int x = b;", "int x = b;")]
    [InlineData("long x = b;", "long x = b;")]
    [InlineData("__int128 x = b; b = x;", "System.Int128 x = b;")]
    [InlineData("_Float128 x = b; b = x;", "Float128 x = b;")]
    [InlineData("unsigned char x = 0; x = b;", "x = (byte)(b);")]
    [InlineData("take(b, b);", "take((double)(b), (byte)(b));")]
    [InlineData("struct S s = { b, b };", "new S { d = (double)(b), u = (byte)(b) }")]
    [InlineData("struct S s; s.u = b;", "s.u = (byte)(b);")]
    [InlineData("unsigned char x[2] = { b, 0 };", "stackalloc byte[]{ (byte)(b), 0 }")]
    [InlineData("unsigned char x[2]; x[1] = b;", "x[1] = (byte)(b);")]
    [InlineData("enum E e = b;", "E e = (E)(int)(b);")]
    [InlineData("enum E e = (enum E)b;", "E e = (E)(int)(b);")]
    [InlineData("_Atomic double a = 0; a = b;", "Atomic.Store<double>(ref a, (double)(b));")]
    [InlineData("_Atomic double a = 0; a += b;", "Atomic.AddFetch<double>(ref a, (double)(b));")]
    [InlineData("_Atomic enum E a = E0; a = b;", "Atomic.Store<E>(ref a, (E)(int)(b));")]
    [InlineData("_Atomic _Bool a = 0; a = (enum E)argc;", "Atomic.Store<CBool>(ref a, (int)(E)argc);")]
    public void each_kind_of_store(string source, string expected)
        => EmitInMain(source).ShouldContain(expected);

    [Fact]
    public void return_of_a_bool_and_of_an_enum_into_a_bool()
    {
        var emitted = Emit("""
            enum E { E0, E1 };
            double as_double(_Bool b) { return b; }
            _Bool from_enum(enum E e) { return (_Bool)e; }
            int main(void) { return (int)as_double(from_enum(E1)); }
            """);
        emitted.ShouldContain("return (double)(b);");
        emitted.ShouldContain("return (CBool)(int)e;");
    }

    [Fact]
    public void float_and_double_read_zero_or_one()
    {
        ((float)(CBool)5).ShouldBe(1f);
        ((double)(CBool)5).ShouldBe(1.0);
        ((double)(CBool)0).ShouldBe(0.0);
    }

    /// <summary>A program whose <c>main</c> holds 128-bit integers <c>x</c> and <c>u</c>, a double <c>d</c>, a float
    /// <c>f</c> and an int <c>i</c>, and then <paramref name="statements"/>.</summary>
    private static string EmitWide(string statements) => Emit($$"""
        enum E { E0, E1 };
        void take(double a, float b) { (void)a; (void)b; }
        int main(int argc, char **argv)
        {
            __int128 x = argc;
            unsigned __int128 u = argc;
            double d = argc;
            float f = argc;
            int i = argc;
            enum E e = E1;
            {{statements}}
            return 0;
        }
        """);

    [Theory]
    // Operands, in both orders, of an operator and of a comparison.
    [InlineData("double r = x * 0.5;", "(double)(x) * 0.5")]
    [InlineData("double r = 0.5 - x;", "0.5 - (double)(x)")]
    [InlineData("float r = u / f;", "Libc.ToFloat(u) / f")]
    [InlineData("float r = f + x;", "f + Libc.ToFloat(x)")]
    [InlineData("int r = x < d;", "(double)(x) < d")]
    [InlineData("int r = f == u;", "f == Libc.ToFloat(u)")]
    // Stores and arguments.
    [InlineData("double r = x;", "double r = (double)(x);")]
    [InlineData("float r = u;", "float r = Libc.ToFloat(u);")]
    [InlineData("float r = (float)x;", "float r = Libc.ToFloat(x);")]
    [InlineData("take(x, x);", "take((double)(x), Libc.ToFloat(x));")]
    [InlineData("_Atomic float a; a = x;", "Atomic.Store<float>(ref a, Libc.ToFloat(x));")]
    // Compound assignments.
    [InlineData("x *= 0.5;", "x = (System.Int128)((double)(x) * 0.5);")]
    [InlineData("u += f;", "u = (System.UInt128)(Libc.ToFloat(u) + f);")]
    [InlineData("d += x;", "d += (double)(x);")]
    [InlineData("f += u;", "f += Libc.ToFloat(u);")]
    // Another pair keeps the text it had.
    [InlineData("double r = i * d;", "double r = i * d;")]
    // Enums go through their underlying integer.
    [InlineData("e = x;", "e = (E)(int)x;")]
    [InlineData("__int128 r = (__int128)e;", "System.Int128 r = (System.Int128)(int)e;")]
    public void a_wide_integer_and_a_floating_type(string source, string expected)
        => EmitWide(source).ShouldContain(expected);

    /// <summary>A program whose <c>main</c> holds a <c>_Float128 q</c>, a float <c>f</c>, an int <c>i</c>, a
    /// <c>__int128 x</c>, an <c>unsigned long u</c> and an enum <c>e</c>, and then <paramref name="statements"/>.</summary>
    private static string EmitQuad(string statements) => Emit($$"""
        enum E { E0, E1 };
        void take(double a, float b, int c) { (void)a; (void)b; (void)c; }
        float narrow(_Float128 q) { return q; }
        int main(int argc, char **argv)
        {
            _Float128 q = argc;
            float f = argc;
            int i = argc;
            __int128 x = argc;
            unsigned long u = argc;
            enum E e = E1;
            {{statements}}
            return 0;
        }
        """);

    [Theory]
    // The statements of the issue.
    [InlineData("f = f * q;", "f = (float)(f * q);")]
    [InlineData("i = i * q;", "i = (int)(i * q);")]
    // Each kind of store.
    [InlineData("float r = q;", "float r = (float)q;")]
    [InlineData("double r = q;", "double r = (double)q;")]
    [InlineData("long double r = q;", "double r = (double)q;")]
    [InlineData("unsigned char r = q;", "byte r = (byte)q;")]
    [InlineData("unsigned long r = q;", "ulong r = Float128.ToUInt64(q);")]
    [InlineData("__int128 r = q;", "System.Int128 r = Float128.ToInt128(q);")]
    [InlineData("_Bool r = q;", "CBool r = q;")]
    [InlineData("enum E r = q;", "E r = (E)(int)q;")]
    [InlineData("e = (enum E)q;", "e = (E)(int)q;")]
    [InlineData("q = e;", "q = (int)e;")]
    [InlineData("take(q, q, q);", "take((double)q, (float)q, (int)q);")]
    [InlineData("volatile float r; r = q;", "Volatile.Write(ref r, (float)q);")]
    [InlineData("_Atomic float a; a = q;", "Atomic.Store<float>(ref a, (float)q);")]
    // Operands: the runtime's operators take these as they are.
    [InlineData("q = q + u;", "q = q + u;")]
    [InlineData("q = x - q;", "q = x - q;")]
    [InlineData("q += u;", "q += u;")]
    [InlineData("q *= x;", "q *= x;")]
    // Compound assignments into a narrower type.
    [InlineData("f *= q;", "f = (float)(f * q);")]
    [InlineData("i += q;", "i = (int)(i + q);")]
    [InlineData("x -= q;", "x = Float128.ToInt128(x - q);")]
    // Conditions.
    [InlineData("if (q) { i = 1; }", "if (q != 0)")]
    [InlineData("while (q) { break; }", "while (q != 0)")]
    [InlineData("i = !q;", "(q != 0 ? 0 : 1)")]
    [InlineData("i = q && f;", "q != 0 && f != 0")]
    public void a_quad_converts_and_is_a_condition(string source, string expected)
        => EmitQuad(source).ShouldContain(expected);

    [Fact]
    public void a_quad_is_returned_as_a_float()
        => EmitQuad("f = narrow(q);").ShouldContain("return (float)q;");

    [Fact]
    public void a_wide_integer_rounds_to_float_once()
    {
        // 2^100 + 2^76 is halfway between 2^100 and the next float, 2^100 + 2^77.
        var one = UInt128.One;
        var tie = (one << 100) + (one << 76);
        var low = (float)Math.ScaleB(1.0, 100);
        var next = MathF.BitIncrement(low);

        Libc.Libc.ToFloat(tie).ShouldBe(low);              // to even
        Libc.Libc.ToFloat(tie + 1).ShouldBe(next);         // above the tie
        Libc.Libc.ToFloat(tie - 1).ShouldBe(low);          // below it
        Libc.Libc.ToFloat(tie + (one << 77)).ShouldBe(MathF.BitIncrement(MathF.BitIncrement(low)));  // to even, upwards
        Libc.Libc.ToFloat((Int128)(tie + 1)).ShouldBe(next);
        Libc.Libc.ToFloat(-(Int128)(tie + 1)).ShouldBe(-next);
        Libc.Libc.ToFloat(-(Int128)tie).ShouldBe(-low);

        Libc.Libc.ToFloat((UInt128)0).ShouldBe(0f);
        Libc.Libc.ToFloat((Int128)(-7)).ShouldBe(-7f);
        Libc.Libc.ToFloat(UInt128.MaxValue).ShouldBe(float.PositiveInfinity);
        Libc.Libc.ToFloat(Int128.MaxValue).ShouldBe((float)Math.ScaleB(1.0, 127));
        Libc.Libc.ToFloat(Int128.MinValue).ShouldBe(-(float)Math.ScaleB(1.0, 127));
    }

    [Fact]
    public void the_wide_and_complex_types_convert_both_ways()
    {
        CBool one = 1;

        Int128 signedWide = one;
        UInt128 unsignedWide = one;
        Float128 quad = one;
        Complex complex = one;
        signedWide.ShouldBe((Int128)1);
        unsignedWide.ShouldBe((UInt128)1);
        ((double)quad).ShouldBe(1.0);
        complex.ShouldBe(Complex.One);

        ((int)(CBool)((Int128)1 << 100)).ShouldBe(1);
        ((int)(CBool)(Int128)0).ShouldBe(0);
        ((int)(CBool)((UInt128)1 << 127)).ShouldBe(1);
        ((int)(CBool)(UInt128)0).ShouldBe(0);
        ((int)(CBool)Float128.FromDouble(0.25)).ShouldBe(1);
        ((int)(CBool)Float128.FromDouble(double.NaN)).ShouldBe(1);
        ((int)(CBool)Float128.FromDouble(-0.0)).ShouldBe(0);
        ((int)(CBool)new Complex(0, 2)).ShouldBe(1);
        ((int)(CBool)Complex.Zero).ShouldBe(0);
    }
}
