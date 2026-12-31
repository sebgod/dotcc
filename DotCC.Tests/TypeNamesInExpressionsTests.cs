#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// C has a name space for tags alone, while in C# a variable or a function hides the type of its name. Where a type's name
/// begins an expression, before an enumerator or the initializer of a struct with an array, the back end writes
/// <c>global::color</c> if anything else in the program has the name (GH #653). End-to-end in <c>tags-and-names/</c>
/// (gcc-matched).
/// </summary>
[Collection("TypeNamesInExpressions")]
public sealed class TypeNamesInExpressionsTests
{
    private static T With<T>(string source, string extension, Func<string, T> compile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-tags-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return compile(path); }
        finally { File.Delete(path); }
    }

    private static string Emit(string source, EmitMode mode = EmitMode.File) => With(source, ".c", path => Compiler.EmitCSharp([path], emit: mode));

    private const string Color = "enum color { RED, GREEN }; ";
    private const string Pair = "struct pair { int a[2]; }; ";

    [Theory]
    [InlineData("static int f(int color) { return color + GREEN; } int main(void) { return f(1); }")]
    [InlineData("int main(void) { int color = 1; return color + GREEN; }")]
    [InlineData("static int color(void) { return 1; } int main(void) { return color() + GREEN; }")]
    [InlineData("int color = 1; int main(void) { return color + GREEN; }")]
    [InlineData("static int f(int (*color)(void)) { return color(); } int main(void) { return GREEN; }")]
    public void An_enumerator_beside_something_with_the_name_of_its_type(string rest)
        => Emit(Color + rest).ShouldContain("(int)global::color.GREEN");

    [Theory]
    [InlineData("static int f(int pair) { struct pair p = { { 1, 2 } }; return p.a[pair]; } int main(void) { return f(1); }")]
    [InlineData("int main(void) { struct pair p = { { 1, 2 } }; int pair = 1; return p.a[pair]; }")]
    [InlineData("static int pair(void) { return 1; } int main(void) { struct pair p = { { 1, 2 } }; return p.a[pair()]; }")]
    [InlineData("int pair = 1; int main(void) { struct pair p = { { 1, 2 } }; return p.a[pair]; }")]
    public void The_initializer_of_a_struct_beside_something_with_its_name(string rest)
        => Emit(Pair + rest).ShouldContain("global::pair.__dotcc_init(new pair {  }, a: [1, 2])");

    /// <summary>Members and labels are apart in both languages, and a <c>static</c> local is a field with a name of its own.</summary>
    [Theory]
    [InlineData("int main(void) { return GREEN; }")]
    [InlineData("struct s { int color; }; int main(void) { struct s s = { 1 }; return s.color + GREEN; }")]
    [InlineData("int main(void) { goto color; color: return GREEN; }")]
    [InlineData("int main(void) { static int color; return color + GREEN; }")]
    public void A_name_that_only_the_type_has_stays_bare(string rest)
    {
        var emitted = Emit(Color + rest);
        emitted.ShouldContain("(int)color.GREEN");
        emitted.ShouldNotContain("global::color");
    }

    /// <summary>For C# <c>@record</c> is <c>record</c>, the name that a variable needs no escape for.</summary>
    [Theory]
    [InlineData("record", "global::@record.B")]
    [InlineData("new", "global::@new.B")]
    [InlineData("System", "__dotcc_tag_System.B")]
    public void A_tag_that_is_written_otherwise(string name, string enumerator)
        => Emit($"enum {name} {{ A, B }}; static int f(int {name}) {{ return {name} + B; }} int main(void) {{ return f(1); }}").ShouldContain("(int)" + enumerator);

    /// <summary>An object is linked with others, and any of them can have an <c>int color</c>.</summary>
    [Fact]
    public void An_object_says_so_always()
        => With(Color + Pair + "int main(void) { struct pair p = { { 1, 2 } }; return p.a[GREEN]; }", ".c", path => Compiler.EmitObject(path))
            .ShouldContain("pair p = global::pair.__dotcc_init(new pair {  }, a: [1, 2]);");

    /// <summary>What is found by its bare name stays so: the program's functions and objects come before the types of their
    /// names, in a library too.</summary>
    [Theory]
    [InlineData(EmitMode.File)]
    [InlineData(EmitMode.SharedLib)]
    public void A_function_or_an_object_named_like_a_type_is_bare(EmitMode mode)
    {
        var emitted = Emit(Color + Pair + "int color = 1; static int pair(int x) { return x; } int (*f)(int) = pair; int main(void) { return f(color); }", mode);
        emitted.ShouldContain("f(color)");
        emitted.ShouldContain("f = &pair;");
        // The imports that find them are inside the namespace; the types are outside.
        var from = emitted.IndexOf("namespace DotCcUser\n{\nusing static DotCcGlobals;\nusing static DotCc", StringComparison.Ordinal);
        from.ShouldBeGreaterThan(0);
        emitted.IndexOf("static class DotCcGlobals", StringComparison.Ordinal).ShouldBeGreaterThan(from);
    }

    /// <summary>A zig type is emitted under the names of what it is declared in.</summary>
    [Fact]
    public void A_zig_type_beside_a_parameter_with_its_emitted_name()
        => With("""
            const S = struct { const Color = enum { red, green }; };
            fn f(S__Color: u8) u8 { return S__Color + @intFromEnum(S.Color.green); }
            pub fn main() u8 { return f(41); }
            """, ".zig", path => Compiler.EmitCSharp([path])).ShouldContain("(byte)global::S__Color.green");
}
