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
    private static string EmitInit(string cType, string literal)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-lit-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"int main(void){{ {cType} x = {literal}; return 0; }}");
        try { return Compiler.EmitCSharp(new[] { path }); }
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
}
