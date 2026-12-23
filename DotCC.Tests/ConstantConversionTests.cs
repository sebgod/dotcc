#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// C's usual arithmetic conversions (C11 6.3.1.8) in an integer constant expression: the
/// operands of an arithmetic, relational or equality operator, and the arms of <c>?:</c>, take
/// their common type before the operation, so a negative <c>int</c> beside an unsigned operand
/// is a large value. The evaluator is shared with the zig front end, which compares integers of
/// different types by value, so the C binder asks for the conversion. A cast converts as a store
/// does, and a unary operator's operand is promoted. Every row is checked against gcc, with
/// <c>-funsigned-char</c> for a row whose plain <c>char</c> has its top bit set.
/// </summary>
[Collection("ConstantConversion")]
public sealed class ConstantConversionTests
{
    [Theory]
    [InlineData("!(-1 < 4u)")]
    [InlineData("!(-1 < 4ul)")]
    [InlineData("!(-1 < sizeof(int))")]
    [InlineData("-1 == 4294967295u")]
    [InlineData("~0 == 0xFFFFFFFFu")]
    [InlineData("-1 / 2u == 2147483647u")]
    [InlineData("-1 % 16u == 15")]
    [InlineData("(1 ? -1 : 0u) > 0")]
    [InlineData("!(NEG < sizeof(int))")]
    // Both operands signed, or the signed type wide enough for the unsigned one's values.
    [InlineData("-1 < 4")]
    [InlineData("-1L < 4u")]
    [InlineData("NEG < 3")]
    [InlineData("(unsigned char)200 > -1")]
    [InlineData("-1.0 < 4u")]
    // A shift's operands do not take a common type.
    [InlineData("(-8 >> 1u) == -4")]
    public void The_operands_take_their_common_type(string condition) => Holds(condition);

    [Theory]
    [InlineData("(char)300 == 44")]
    [InlineData("(char)200 == 200")]
    [InlineData("(char)-1 == 255")]
    [InlineData("(unsigned char)300 == 44")]
    [InlineData("(signed char)200 == -56")]
    [InlineData("(short)70000 == 4464")]
    [InlineData("(unsigned)-1 == 4294967295u")]
    [InlineData("(enum Small)300 == 44")]
    // To _Bool: whether the value is 0, whatever its low bits or its fraction.
    [InlineData("(_Bool)5 == 1")]
    [InlineData("(_Bool)256 == 1")]
    [InlineData("(_Bool)0.5 == 1")]
    [InlineData("(_Bool)2 + (_Bool)3 == 2")]
    // From and to a floating type.
    [InlineData("(unsigned char)200.5 == 200")]
    [InlineData("(int)-3.9 == -3")]
    [InlineData("(float)0.1 != 0.1")]
    [InlineData("(float)16777217 == 16777216.0")]
    public void A_cast_converts_to_its_type(string condition) => Holds(condition);

    [Theory]
    [InlineData("~(unsigned char)0 == -1")]
    [InlineData("-(unsigned char)1 < 0")]
    [InlineData("(long long)-1u == 4294967295LL")]
    [InlineData("(long long)~0u == 4294967295LL")]
    [InlineData("-(_Bool)5 == -1")]
    public void A_unary_operand_is_promoted(string condition) => Holds(condition);

    /// <summary>Checks that <paramref name="condition"/> is a constant expression dotcc finds true.</summary>
    private static void Holds(string condition)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-constconv-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"enum {{ NEG = -1 }};\nenum Small : unsigned char {{ NONE }};\n_Static_assert({condition}, \"conversion\");\nint main(void) {{ return 0; }}\n");
        try { Should.NotThrow(() => Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23"))); }
        finally { File.Delete(path); }
    }
}
