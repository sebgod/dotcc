#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins that a source character past U+FFFF, two chars in C#, is one character in every kind of C literal (GH #386): four
/// UTF-8 bytes, two UTF-16 units, one UTF-32 unit. End-to-end in the <c>string-astral-chars/</c> fixture
/// (gcc-oracle-validated) and the <c>astral_char_literals</c> zig-oracle program.
/// </summary>
[Collection("Console")]
public sealed class AstralCharacterTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-astral-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"#include <uchar.h>\nint main(void) {{ {body} }}\n");
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Its_string_keeps_the_character_and_counts_four_bytes()
    {
        var emitted = Emit("const char *s = \"😀\"; int n = sizeof \"😀\"; return n + s[0];");
        emitted.ShouldContain("L(\"😀\\0\"u8)");
        emitted.ShouldContain("int n = (int)(((ulong)((5 * sizeof(byte)))));");
    }

    [Fact]
    public void An_array_and_a_string_with_a_high_byte_hold_its_utf8()
    {
        Emit("char s[] = \"😀\"; return s[0];").ShouldContain("240, 159, 152, 128, 0");
        Emit("const char *s = \"\\xff😀\"; return s[0];").ShouldContain("0xFF, 0xF0, 0x9F, 0x98, 0x80, 0 }");
    }

    [Fact]
    public void Its_constant_is_the_code_point()
        => Emit("char32_t c = U'😀'; return (int)c;").ShouldContain("(uint)128512");

    [Theory]
    [InlineData("char16_t c = u'😀';")]
    [InlineData("wchar_t c = L'😀';")]
    [InlineData("char8_t c = u8'é';")]
    public void A_constant_of_one_code_unit_cannot_hold_two(string declaration)
        => Should.Throw<CompileException>(() => Emit($"{declaration} return (int)c;"))
            .Message.ShouldContain("character too large for enclosing character literal type");

    [Theory]
    [InlineData("char16_t c = u'漢';", "28450")]
    [InlineData("char16_t c = u'\\xFFFF';", "65535")]
    [InlineData("char8_t c = u8'\\xFF';", "255")]
    public void One_that_fits_and_an_escape_are_taken(string declaration, string value)
        => Emit($"{declaration} return (int)c;").ShouldContain(value);
}
