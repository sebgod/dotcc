#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #465: C gives a compound literal an object of its own (C11 6.5.2.5p5), and a returned struct whose array member is used
/// (6.2.4p8). C# has only the value, so dotcc makes the object: a local ahead of the statement where one can go there, storage
/// the function takes once per call elsewhere. End-to-end in <c>literal-objects/</c> (gcc-matched).
/// </summary>
[Collection("UnnamedObject")]
public sealed class UnnamedObjectTests
{
    private static string Emit(string statements, string fileScope = "")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-unnamed-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            struct s { int i; };
            struct arr { int a[3]; };
            int use(struct s *p) { return p->i; }
            struct arr make(void) { struct arr r = { { 1 } }; return r; }
            {{fileScope}}
            void f(int n, struct s *p) { {{statements}} }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    // Each operand of a comma statement is a statement of the block around it, where the object lives.
    [InlineData("n++, p = &(struct s){ n };", @"n\+\+;\s*s __cl0 = new s \{ i = n \};\s*p = &__cl0;")]
    [InlineData("if (n) n++, p = &(struct s){ n }; else n--;", @"\{\s*n\+\+;\s*s __cl0 = new s \{ i = n \};\s*p = &__cl0;\s*\}\s*else\s*n--;")]
    // No statement can go before these.
    [InlineData("while (use(&(struct s){ n })) n--;", @"\{\s*s\* __arr0 = stackalloc s\[1\];\s*while \(use\(&Libc\.FillArray<s>\(__arr0, 1, \[new s \{ i = n \}\]\)\[0\]\) != 0\)")]
    [InlineData("p = n ? &(struct s){ n++ } : 0;", @"p = \(n != 0 \? &Libc\.FillArray<s>\(__arr0, 1, \[new s \{ i = n\+\+ \}\]\)\[0\] : null\);")]
    [InlineData("struct s *q[1] = { &(struct s){ n } };", @"stackalloc s\*\[\]\{ &Libc\.FillArray<s>\(__arr0, 1, \[new s \{ i = n \}\]\)\[0\] \};")]
    [InlineData("while (make().a[1] < n) n--;", @"while \(Libc\.FillArray<arr>\(__arr0, 1, \[make\(\)\]\)\[0\]\.a\[1\] < n\)")]
    public void It_is_made_where_the_expression_stands(string statement, string expected)
        => Emit(statement).ShouldMatch(expected);

    [Fact]
    public void At_file_scope_it_lives_as_long_as_the_program()
        => Emit("", "struct s *g = &(struct s){ 5 };").ShouldContain("s* g = &Libc.GlobalArrayFrom<s>(new s[]{ new s { i = 5 } })[0];");
}
