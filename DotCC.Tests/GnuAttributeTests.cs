#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GNU <c>__attribute__((...))</c> in every position gcc takes it, its <c>__attribute</c>
/// spelling and <c>__extension__</c>. End to end in the <c>gnu-attribute-positions/</c>
/// fixture.
/// </summary>
[Collection("Attributes")]
public sealed class GnuAttributeTests
{
    private const string NoReturn = "[System.Diagnostics.CodeAnalysis.DoesNotReturn]";

    private static string Emit(string body, string? std = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gnuattr-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try
        {
            var emitted = std is null
                ? Compiler.EmitCSharp(new[] { path })
                : Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse(std));
            var at = emitted.IndexOf("// ---- Embedded DotCC.Libc runtime", StringComparison.Ordinal);
            return at < 0 ? emitted : emitted[..at];
        }
        finally { File.Delete(path); }
    }

    /// <summary>Whether the method <paramref name="name"/> carries [DoesNotReturn].</summary>
    private static bool IsNoReturn(string cs, string name) => Regex.IsMatch(cs,
        Regex.Escape(NoReturn) + @"\s+(\[[^\]]*\]\s+)*internal static (unsafe )?[\w*]+ " + name + @"\(");

    [Theory]
    [InlineData("int x U = 3, y U, U z = 4;")]
    [InlineData("int *U p;")]
    [InlineData("int *U const q = 0;")]
    [InlineData("void (U *fp)(int);")]
    [InlineData("int (U pn) = 5;")]
    [InlineData("int f(int a U, U int c, int U) { return a + c; }")]
    [InlineData("int f(int (*cb)(int) U, char *U s, int arr[] U) { return 0; }")]
    [InlineData("int f(int U *, int *U); int g(void) { int (*h)(int (U *)(int)); return 0; }")]
    [InlineData("struct U S { int m; }; struct U S *p;")]
    [InlineData("union U X { int i; }; union U X v;")]
    [InlineData("enum U E { E0 }; enum U E v;")]
    [InlineData("typedef struct { int k; } U T; T t;")]
    [InlineData("struct { int w; } U v U = {1};")]
    [InlineData("struct M { int a U, b U; U int c; int d:3 U, :2 U; struct { int q; } U; };")]
    [InlineData("enum E { A U, B U = 4 };")]
    [InlineData("typedef int I U; I v;")]
    [InlineData("extern int e U;")]
    [InlineData("int f(void) { int a U = 1; static int b U = 2; return a + b; }")]
    [InlineData("int f(void) { for (int i U = 0; i < 1; i++) { } return 0; }")]
    [InlineData("int f(void) { int v = 0; goto l; l: U; goto m; m: U v++; return v; }")]
    [InlineData("int f(void) { goto l; l: U int v = 1; return v; }")]
    [InlineData("int f(void) { goto l; l: U register int v = 1; return v; }")]
    [InlineData("int f(void) { int v = 0; __attribute__((fallthrough)); return v; }")]
    [InlineData("int f(void) { return (int U)1 + (int)sizeof(int U); }")]
    [InlineData("__attribute__(()) int f(void) { return 0; }")]
    public void Every_position_parses(string declarations)
    {
        Should.NotThrow(() => Emit($$"""
            #define U __attribute__((unused))
            {{declarations}}
            int main(void) { return 0; }
            """));
    }

    [Theory]
    [InlineData("c17")]
    [InlineData("c23")]
    public void Noreturn_after_a_declarator_marks_only_that_function(string std)
    {
        var cs = Emit("""
            void die(void) __attribute__((noreturn)), fine(void);
            void die(void) { for (;;) { } }
            void fine(void) { }
            int main(void) { fine(); return 0; }
            """, std);
        IsNoReturn(cs, "die").ShouldBeTrue();
        IsNoReturn(cs, "fine").ShouldBeFalse();
    }

    [Fact]
    public void A_leading_attribute_marks_every_declarator()
    {
        var cs = Emit("""
            __attribute__((noreturn)) void a(void), b(void);
            void a(void) { for (;;) { } }
            void b(void) { for (;;) { } }
            int main(void) { return 0; }
            """);
        IsNoReturn(cs, "a").ShouldBeTrue();
        IsNoReturn(cs, "b").ShouldBeTrue();
    }

    [Fact]
    public void Attribute_after_the_comma_or_inside_the_parentheses_marks_that_one()
    {
        var cs = Emit("""
            void a(void), __attribute__((noreturn)) b(void);
            void (__attribute__((noreturn)) c)(void);
            void a(void) { }
            void b(void) { for (;;) { } }
            void c(void) { for (;;) { } }
            int main(void) { return 0; }
            """);
        IsNoReturn(cs, "a").ShouldBeFalse();
        IsNoReturn(cs, "b").ShouldBeTrue();
        IsNoReturn(cs, "c").ShouldBeTrue();
    }

    [Fact]
    public void Always_inline_after_a_declarator_lowers_like_inline()
    {
        var cs = Emit("""
            static int twice(int x) __attribute__((always_inline));
            static int twice(int x) { return 2 * x; }
            int main(void) { return twice(0); }
            """);
        cs.ShouldMatch(@"\[System\.Runtime\.CompilerServices\.MethodImpl\(System\.Runtime\.CompilerServices\.MethodImplOptions\.AggressiveInlining\)\]\s+internal static (unsafe )?int twice\(");
    }

    [Theory]
    [InlineData("int ret(__attribute__((noreturn)) void (*cb)(int)) { return 0; }")]
    [InlineData("int ret(void (*cb)(int) __attribute__((noreturn))) { return 0; }")]
    [InlineData("int ret(void) { struct { __attribute__((noreturn)) int m; } s = {0}; return s.m; }")]
    [InlineData("int ret(void) { return (__attribute__((noreturn)) int)0; }")]
    public void A_parameter_member_or_cast_attribute_does_not_mark_the_function(string definition)
    {
        var cs = Emit($$"""
            {{definition}}
            int main(void) { return 0; }
            """);
        IsNoReturn(cs, "ret").ShouldBeFalse();
    }

    [Fact]
    public void Const_is_an_attribute_name()
    {
        Should.NotThrow(() => Emit("""
            __attribute__((const)) int f(void) { return 0; }
            int g(void) __attribute__((const));
            int main(void) { return f(); }
            """));
    }

    [Fact]
    public void The_attribute_spelling_is_the_same_keyword()
    {
        var cs = Emit("""
            __attribute((noreturn)) void die(void) { for (;;) { } }
            int main(void) { return 0; }
            """);
        IsNoReturn(cs, "die").ShouldBeTrue();
    }

    [Fact]
    public void Extension_is_dropped_before_declarations_and_expressions()
    {
        Should.NotThrow(() => Emit("""
            __extension__ typedef struct { __extension__ int m; } T;
            int main(void) { __extension__ int v = 0; return __extension__ (v); }
            """));
    }

    [Fact]
    public void A_typedef_name_is_an_attribute_name_and_an_argument()
    {
        Should.NotThrow(() => Emit("""
            typedef int unused;
            typedef long T;
            unused v __attribute__((unused));
            int __attribute__((aligned(sizeof(T)))) w;
            struct __attribute__((packed)) T2 { int m; };
            int main(void) { __attribute__((unused)) T t = 0; return (int)t; }
            """));
    }

    [Fact]
    public void A_header_that_defines_attribute_away_wins_in_the_new_positions()
    {
        var cs = Emit("""
            #define __attribute__(x)
            void die(void) __attribute__((noreturn));
            void die(void) { }
            int main(void) { return 0; }
            """);
        cs.ShouldNotContain("DoesNotReturn");
    }

    [Fact]
    public void An_attribute_after_the_declarator_of_a_definition_is_refused()
    {
        // gcc's "attribute should be specified before the declarator in a definition".
        Should.Throw<CompileException>(() => Emit("""
            void f(void) __attribute__((noreturn)) { }
            int main(void) { return 0; }
            """));
    }
}
