#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins that an enum takes part in arithmetic as its underlying integer (C11 6.7.2.2p4, GH #387): the type of a mixed
/// expression is the one the usual arithmetic conversions give for that integer, in the C# and in the wat back end, and an
/// enum stores into every arithmetic type. End-to-end in the <c>enum-arithmetic/</c> and <c>enum-fixed-arithmetic/</c>
/// fixtures (gcc-oracle-validated).
/// </summary>
[Collection("Runtime")]
public sealed class EnumArithmeticTests
{
    private const string Prelude =
        "enum color { RED = 3, GREEN = 4 };\nenum wide : long long { W = 5000000000LL };\nenum small : unsigned char { S = 200 };\n";

    /// <summary>Compile <paramref name="body"/> after the enums above, with <paramref name="compile"/>; <c>main</c> returns
    /// <paramref name="result"/> (the wat back end drops a function that nothing calls).</summary>
    private static string Emit(string body, Func<string[], string> compile, string result = "0")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-enumarith-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, Prelude + body + $"\nint main(void) {{ return {result}; }}\n");
        try { return compile([path]); }
        finally { File.Delete(path); }
    }

    private static string EmitCs(string body) => Emit(body, files => Compiler.EmitCSharp(files, dialect: CDialect.Parse("c23")));

    [Fact]
    public void An_enum_operand_converts_as_its_underlying_integer()
    {
        var color = new CType.Enum("color", CType.Int);
        var wide = new CType.Enum("wide", CType.LongLong);
        var small = new CType.Enum("small", CType.UChar);
        CType.UsualArithmetic(color, CType.Double).ShouldBe(CType.Double);
        CType.UsualArithmetic(CType.LongLong, color).ShouldBe(CType.LongLong);
        CType.UsualArithmetic(color, CType.UInt).ShouldBe(CType.UInt);
        CType.UsualArithmetic(color, color).ShouldBe(CType.Int);
        CType.UsualArithmetic(wide, CType.Int).ShouldBe(CType.LongLong);
        CType.UsualArithmetic(small, small).ShouldBe(CType.Int);
        CType.IntegerPromote(color).ShouldBe(CType.Int);
        CType.IntegerPromote(small).ShouldBe(CType.Int);
        CType.IntegerPromote(wide).ShouldBe(CType.LongLong);
    }

    [Theory]
    // The product is a double, so storing it in an int is a conversion.
    [InlineData("int f(enum color c) { int i = c * 0.5; return i; }", "int i = (int)((int)c * 0.5);")]
    [InlineData("int f(enum color c, long long l) { int i = c * l; return i; }", "int i = (int)((int)c * l);")]
    // An operator's result is the integer, not the enum, so it converts back.
    [InlineData("void f(enum color c) { enum color d = -c; }", "color d = (color)(")]
    [InlineData("void f(enum color c) { enum color d = c << 1; }", "color d = (color)(")]
    [InlineData("double f(enum color c) { double d = c; return d; }", "double d = (int)c;")]
    [InlineData("void f(enum color c) { _Bool b = c; }", "CBool b = (int)c;")]
    [InlineData("void f(enum wide c) { int i = c; }", "int i = (int)((long)c);")]
    public void The_csharp_backend_sees_the_mixed_type(string function, string expected)
        => EmitCs(function).ShouldContain(expected);

    [Fact]
    public void A_constant_expression_folds_in_the_mixed_type()
        => EmitCs("int a[(int)(sizeof(GREEN + 1.0) + sizeof(1 ? GREEN : 1LL))];\n_Static_assert(sizeof a == 16 * sizeof(int), \"\");")
            .ShouldNotBeEmpty();

    [Fact]
    public void The_wat_backend_multiplies_doubles()
    {
        // It truncated 0.5 to 0 and multiplied integers.
        var wat = Emit("double f(enum color c, double d) { return d * c; }", files => Compiler.EmitWat(files, dialect: CDialect.Parse("c23")), "f(RED, 0.5) > 1");
        wat.ShouldContain("f64.mul");
        wat.ShouldNotContain("i32.trunc_sat_f64_s");
    }
}
