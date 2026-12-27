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

    public static TheoryData<string, string, string> Strings => new()
    {
        // at file scope, in a function: an open, a larger and an exact extent
        { "", "p = (char[]){\"abc\"};", "p = (char[]){97, 98, 99, 0};" },
        { "", "p = (char[8]){\"abc\"};", "p = (char[8]){97, 98, 99, 0};" },
        { "", "p = (char[3]){\"abc\"};", "p = (char[3]){97, 98, 99};" },
        // parentheses, a trailing comma, a qualified and an unsigned element, wide characters
        { "", "p = (char[]){(\"abc\")};", "p = (char[]){97, 98, 99, 0};" },
        { "", "p = (char[]){\"abc\",};", "p = (char[]){97, 98, 99, 0};" },
        { "", "const char *q = (const char[]){\"abc\"}; (void)q;", "const char *q = (const char[]){97, 98, 99, 0}; (void)q;" },
        { "", "unsigned char *q = (unsigned char[]){\"\\xff\"}; (void)q;", "unsigned char *q = (unsigned char[]){255, 0}; (void)q;" },
        { "", "wchar_t *q = (wchar_t[]){L\"ab\"}; (void)q;", "wchar_t *q = (wchar_t[]){97, 98, 0}; (void)q;" },
        // a call argument, a subscript, sizeof
        { "", "n = puts((char[]){\"abc\"});", "n = puts((char[]){97, 98, 99, 0});" },
        { "", "n = (char[]){\"abc\"}[1];", "n = (char[]){97, 98, 99, 0}[1];" },
        { "", "n = sizeof (char[]){\"abc\"};", "n = sizeof (char[]){97, 98, 99, 0};" },
        // file scope
        { "char *g = (char[]){\"abc\"};", "p = g;", "char *g = (char[]){97, 98, 99, 0};" },
    };

    /// <summary>A string that initializes an array compound literal is its characters (GH #392): the program is the one the
    /// same characters written out give, on both targets. A file-scope case names its written-out declaration third.</summary>
    [Theory]
    [MemberData(nameof(Strings))]
    public void A_string_initializes_an_array_literal_with_its_characters(string fileScope, string statement, string writtenOut)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-unnamed-{Guid.NewGuid():N}.c");
        var atFileScope = fileScope.Length > 0;
        string Program(string global, string body) => $$"""
            #include <stdio.h>
            #include <wchar.h>
            char *p;
            {{global}}
            void f(int n) { {{body}} }
            int main(void) { f(0); return 0; }
            """;
        try
        {
            foreach (var emit in new Func<string>[] { () => Compiler.EmitCSharp(new[] { path }), () => Compiler.EmitWat(new[] { path }) })
            {
                File.WriteAllText(path, Program(fileScope, statement));
                var fromString = emit();
                File.WriteAllText(path, atFileScope ? Program(writtenOut, statement) : Program(fileScope, writtenOut));
                fromString.ShouldBe(emit());
            }
        }
        finally { File.Delete(path); }
    }
}
