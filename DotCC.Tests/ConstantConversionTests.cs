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
/// different types by value, so the C binder asks for the conversion. Every row is checked
/// against gcc.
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
    public void The_operands_take_their_common_type(string condition)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-constconv-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"enum {{ NEG = -1 }};\n_Static_assert({condition}, \"conversion\");\nint main(void) {{ return 0; }}\n");
        try { Should.NotThrow(() => Compiler.EmitCSharp(new[] { path })); }
        finally { File.Delete(path); }
    }
}
