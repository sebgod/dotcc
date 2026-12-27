#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for integer-constant typing per C99 6.4.4.1 — the type of a literal
/// is the first in its candidate list (keyed on base + suffix) that can hold the
/// value. dotcc's model collapses the standard's lists to int / unsigned (32-bit)
/// long / unsigned long and long long / unsigned long long (64-bit both, two types
/// that only <c>_Generic</c> and the conversion ranks tell apart). Observed here via
/// <c>_Generic</c> and via the C# backend's literal suffix (<c>RenderIntLit</c> = digits + type suffix):
/// none = int, <c>u</c> = unsigned, <c>L</c> = long, <c>UL</c> = unsigned long.
/// The C# backend previously masked mis-typed literals (C# re-types the text); the
/// wat backend exposed it, so this pins the front-end rule directly.
/// </summary>
[Collection("IntLiteralTyping")]
public sealed class IntLiteralTypingTests
{
    /// <summary>Emit a program whose <c>main</c> declares a local initialised by the
    /// literal, so the literal surfaces (with its type suffix) in the C# output.</summary>
    private static string EmitInit(string cType, string literal) =>
        EmitSource($"int main(void){{ {cType} x = {literal}; return 0; }}");

    /// <summary>Emit <paramref name="source"/>, under <c>-std=c90 -pedantic-errors</c> when asked.</summary>
    private static string EmitSource(string source, bool pedanticC90 = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-lit-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, source);
        try
        {
            return pedanticC90
                ? Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c90"), warnings: WarningFlags.Default | WarningFlags.PedanticErrors)
                : Compiler.EmitCSharp(new[] { path });
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void a_small_decimal_literal_stays_int()
    {
        EmitInit("int", "42").ShouldContain("= 42;");
    }

    [Fact]
    public void a_decimal_over_int_max_becomes_long()
    {
        // Decimal, unsuffixed: int → long. 10000000000 > INT_MAX → long ("L").
        EmitInit("long", "10000000000").ShouldContain("10000000000L");
    }

    [Fact]
    public void a_decimal_between_int_and_uint_max_is_long_not_uint()
    {
        // An unsuffixed DECIMAL constant never picks unsigned: 4000000000 (> INT_MAX,
        // < UINT_MAX) is long, not unsigned int.
        var cs = EmitInit("long", "4000000000");
        cs.ShouldContain("4000000000L");
        cs.ShouldNotContain("4000000000u");
    }

    [Fact]
    public void a_hex_constant_may_pick_unsigned_without_a_suffix()
    {
        // Hex/octal candidate lists include the unsigned types: 0xFFFFFFFF (> INT_MAX,
        // ≤ UINT_MAX) is unsigned int ("u"), where the same decimal value would be long.
        EmitInit("unsigned", "0xFFFFFFFF").ShouldContain("0xFFFFFFFFu");
    }

    [Fact]
    public void the_u_suffix_forces_unsigned()
    {
        EmitInit("unsigned", "7u").ShouldContain("7u");
    }

    [Fact]
    public void the_ll_suffix_is_spelled_as_a_csharp_long()
    {
        // long long is its own type in the front end; C# has one 64-bit signed type ("L").
        EmitInit("long", "5ll").ShouldContain("= 5L;");
    }

    // The numbers name the types the way gcc 64-bit Linux picks them (C11 6.4.4.1).
    private const int IntType = 1, UnsignedType = 2, LongType = 3, ULongType = 4, LongLongType = 5, ULongLongType = 6;

    [Theory]
    [InlineData("1", IntType)]
    [InlineData("1L", LongType)]
    [InlineData("1UL", ULongType)]
    [InlineData("1LL", LongLongType)]
    [InlineData("1ll", LongLongType)]
    [InlineData("0x7FFFFFFFFFFFFFFFLL", LongLongType)]
    [InlineData("0xFFFFFFFFLL", LongLongType)]
    [InlineData("0777777777777777777777LL", LongLongType)]
    [InlineData("1ULL", ULongLongType)]
    [InlineData("1LLU", ULongLongType)]
    [InlineData("0xFFFFFFFFFFFFFFFFLL", ULongLongType)]
    [InlineData("01777777777777777777777LL", ULongLongType)]
    [InlineData("0xFFFFFFFFFFFFFFFF", ULongType)]
    [InlineData("0xFFFFFFFFFFFFFFFFL", ULongType)]
    [InlineData("4294967296", LongType)]
    [InlineData("0xFFFFFFFF", UnsignedType)]
    public void a_constant_has_the_type_of_its_suffix_and_value(string constant, int expected)
    {
        EmitInit("int", $"_Generic({constant}, int: 1, unsigned: 2, long: 3, unsigned long: 4, long long: 5, unsigned long long: 6)")
            .ShouldContain($"int x = {expected};");
    }

    [Theory]
    [InlineData("1lL")]
    [InlineData("1Ll")]
    [InlineData("1LLL")]
    [InlineData("1uu")]
    [InlineData("1lul")]
    [InlineData("0x1ulu")]
    public void a_suffix_c_does_not_have_is_rejected(string constant)
    {
        Should.Throw<CompileException>(() => EmitInit("int", constant))
            .Message.ShouldContain("invalid suffix");
    }

    [Fact]
    public void a_suffix_c_does_not_have_is_rejected_in_an_if_condition()
    {
        Should.Throw<CompileException>(() => EmitSource("#if 1lL\n#endif\nint main(void){ return 0; }"))
            .Message.ShouldContain("invalid suffix");
    }

    [Theory]
    [InlineData("1u")]
    [InlineData("1l")]
    [InlineData("1uL")]
    [InlineData("1Lu")]
    [InlineData("1uLL")]
    [InlineData("1llU")]
    public void every_suffix_c_has_is_accepted(string constant)
    {
        EmitSource($"#if {constant}\n#endif\nint main(void){{ return (int){constant}; }}").ShouldContain("return");
    }

    [Theory]
    [InlineData("1LL")]
    [InlineData("0x1ull")]
    public void an_ll_constant_is_gated_as_c99_under_pedantic(string constant)
    {
        Should.Throw<CompileException>(() => EmitSource($"int main(void){{ return (int){constant}; }}", pedanticC90: true))
            .Message.ShouldContain("long long");
    }

    [Fact]
    public void an_l_constant_is_not_gated_under_c90_pedantic()
    {
        EmitSource("int main(void){ return (int)1UL; }", pedanticC90: true).ShouldContain("return");
    }
}
