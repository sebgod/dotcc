#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GCC's alternate keywords (<c>__inline__</c>, <c>__const</c>, <c>__typeof__</c>, ...; GH #676): each is the ordinary keyword, in
/// every dialect. And <c>__alignof__</c> of an expression, which only GNU C has. End to end in the <c>gnu-alternate-keywords/</c>
/// fixture.
/// </summary>
[Collection("GnuKeywords")]
public sealed class GnuKeywordTests
{
    private static string Emit(string body, string std = "c17", WarningFlags warnings = WarningFlags.Default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gnukw-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Translation, dialect: CDialect.Parse(std), warnings: warnings).Replace(Path.GetFileName(path), "main.c"); }
        finally { File.Delete(path); }
    }

    private static void Refuses(string body, string message, string std = "c17", WarningFlags warnings = WarningFlags.Default)
        => Should.Throw<CompileException>(() => Emit(body, std, warnings)).Message.ShouldContain(message);

    [Theory]
    [InlineData("inline", "__inline", "static K int f(int x) { return x; } K static int g(void) { return f(1); } int K h(void) { return g(); }")]
    [InlineData("const", "__const", "K int a = 1; static int K b = 2; int f(K char *s, char K *t, char *K u) { return *s + *t + *u + a + b + (int)sizeof(K long); }")]
    [InlineData("volatile", "__volatile", "K int a; struct s { K int m; int K n; } v; int *K p; int f(K struct s *q) { return q->m + v.n + *(K int *)p + a; }")]
    [InlineData("signed", "__signed", "K char a; K b; char K c; unsigned char d; typedef K short t; struct s { K int x : 3; K y : 2; }; int f(void) { return (K char)d + (t)b + a + c; }")]
    [InlineData("typeof", "__typeof", "int x; K(x) y; K(int *) p; K(p[0]) a[2]; static const K(a) b; int f(void) { K(f()) r = (K(y))1.5; return r + b[0]; }")]
    [InlineData("_Complex", "__complex", "double K z; K float w; double K f(void) { return z + w; }")]
    [InlineData("_Alignof", "__alignof", "struct s { char c; double d; }; int a = K(int), b = K(struct s) * 2; char pad[K(double)]; int f(void) { return (int)K(void *); }")]
    public void An_alternate_keyword_is_the_keyword(string keyword, string alternate, string program)
    {
        string With(string word) => Emit(program.Replace("K", word) + " int main(void) { return 0; }", "c23");
        var plain = With(keyword);
        With(alternate).ShouldBe(plain);
        With(alternate + "__").ShouldBe(plain);
    }

    [Theory]
    [InlineData("static __inline__ int f(void) { return 1; } __const__ int c = 1; __volatile__ int v; __signed__ char s; __typeof__(c) t; int a = __alignof__(c) + __alignof__(int);")]
    [InlineData("static __inline int f(void) { return 1; } __const int c = 1; __volatile int v; __signed char s; __typeof(c) t; int a = __alignof(c) + __alignof(int);")]
    public void They_are_keywords_in_every_dialect(string program)
    {
        foreach (var std in new[] { "c90", "c99", "c11", "c17" })
        {
            Should.NotThrow(() => Emit(program + " int main(void) { return 0; }", std, WarningFlags.Default | WarningFlags.PedanticErrors));
        }
    }

    /// <summary>C90 has the plain words as names.</summary>
    [Fact]
    public void They_leave_the_plain_words_alone() => Should.NotThrow(() => Emit(
        "static __inline__ int f(int inline, int typeof, int alignof) { return inline + typeof + alignof; } int main(void) { return f(0, 0, 0); }",
        "c90", WarningFlags.Default | WarningFlags.PedanticErrors));

    [Theory]
    [InlineData("__complex__ double z; int main(void) { return 0; }", "c90", "`_Complex` is a C99 feature")]
    [InlineData("int main(void) { return (int)_Alignof(int); }", "c99", "`_Alignof` is a C11 feature")]
    [InlineData("int main(void) { int x; return (int)_Alignof(x); }", "c17", "ISO C does not allow '_Alignof (expression)'")]
    public void A_strict_mode_still_says_what_is_new(string program, string std, string message) =>
        Refuses(program, message, std, WarningFlags.Default | WarningFlags.PedanticErrors);

    /// <summary>Macros are expanded first, so a header that defines one of them away, or the plain word as one, gets what it
    /// says.</summary>
    [Fact]
    public void A_macro_of_that_name_wins()
    {
        var emitted = Emit("""
            #define __inline__
            #define __const long
            #define inline __inline
            static __inline__ int f(void) { return 1; }
            static inline int g(void) { return 2; }
            __const wide;
            int main(void) { return f() + g(); }
            """, "c90");
        emitted.ShouldContain("long wide");
        emitted.Split("AggressiveInlining").Length.ShouldBe(2);
        emitted.IndexOf("AggressiveInlining", StringComparison.Ordinal).ShouldBeGreaterThan(emitted.IndexOf(" f()", StringComparison.Ordinal));
    }

    /// <summary>GNU names two attributes as keywords: <c>const</c>, and the old <c>volatile</c> for <c>noreturn</c>.</summary>
    [Fact]
    public void An_attribute_may_have_the_name_of_one()
    {
        Emit("__attribute__((__const__)) int f(int x) { return x; } int g(int) __attribute__((__const)); int main(void) { return 0; }").ShouldNotContain("DoesNotReturn");
        Emit("void stop(void) __attribute__((__volatile__)); int main(void) { stop(); } void stop(void) { for (;;) ; }").ShouldContain("DoesNotReturn");
    }

    [Theory]
    [InlineData("c", 1)]
    [InlineData("(h)", 2)]
    [InlineData("c + h", 4)]
    [InlineData("1.5", 8)]
    [InlineData("array", 4)]
    [InlineData("array[1]", 4)]
    [InlineData("*pc", 1)]
    [InlineData("pc", 8)]
    [InlineData("s", 8)]
    [InlineData("s.c", 1)]
    [InlineData("s.d", 8)]
    [InlineData("s.a", 2)]
    [InlineData("s.in.x", 4)]
    [InlineData("(&s)->d", 8)]
    [InlineData("packed", 1)]
    [InlineData("packed.i", 1)]
    [InlineData("over.i", 16)]
    [InlineData("capped.d", 2)]
    [InlineData("main", 1)]
    [InlineData("&main", 8)]
    [InlineData("\"text\"", 1)]
    [InlineData("(struct wide){ 0 }", 8)]
    public void The_alignment_of_an_expression_is_that_of_the_object(string operand, int alignment) => Should.NotThrow(() => Emit($$"""
        struct wide { char c; double d; short a[3]; struct { int x; } in; } s;
        struct __attribute__((packed)) { char c; int i; } packed;
        struct { char c; int i __attribute__((aligned(16))); } over;
        #pragma pack(push, 2)
        struct { char c; double d; } capped;
        #pragma pack(pop)
        char c, *pc = &c; short h; int array[3];
        int main(void) { _Static_assert(__alignof__ ({{operand}}) == {{alignment}}, "alignment"); return 0; }
        """));

    /// <summary>As of <c>sizeof</c>: a unary expression, and no cast.</summary>
    [Fact]
    public void The_operand_is_a_unary_expression() => Should.NotThrow(() => Emit("""
        int x; char c;
        _Static_assert(__alignof__ x + 1 == 5, "sum");
        _Static_assert(__alignof__(int) * 2 == 8, "product, not a cast");
        _Static_assert(__alignof__ -c == 4, "promoted");
        _Static_assert(__alignof__ sizeof c == 8, "size_t");
        int main(void) { return 0; }
        """));

    [Fact]
    public void The_operand_is_not_evaluated() =>
        Emit("int f(void); int main(void) { int n = 0; return (int)__alignof__(n++) + (int)__alignof__(f()) + n; }").ShouldNotContain("n++");

    [Theory]
    [InlineData("struct { int b : 3; } s; int a = __alignof__(s.b);", "'__alignof' applied to a bit-field")]
    [InlineData("struct u; extern struct u x; int a = __alignof__(x);", "invalid application of '__alignof__' to incomplete type 'struct u'")]
    [InlineData("struct u; int a = __alignof__(struct u);", "invalid application of '__alignof__' to incomplete type 'struct u'")]
    public void An_operand_without_an_alignment_is_an_error(string program, string message) => Refuses(program + " int main(void) { return 0; }", message);
}
