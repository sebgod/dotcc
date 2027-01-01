#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GNU <c>__attribute__((packed))</c> and <c>aligned(N)</c>, and <c>_Alignas</c> on a member:
/// the emitted layout, the folded <c>sizeof</c> / <c>offsetof</c> / <c>_Alignof</c>, and the
/// errors and warnings. End to end in the <c>gnu-packed/</c> fixture.
/// </summary>
[Collection("Console")]
public sealed class GnuLayoutAttributeTests
{
    private const string Layout = "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.";

    /// <summary>The program without the runtime, and what was warned on the way.</summary>
    private static (string Cs, string Stderr) Compile(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gnulayout-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        var prior = Console.Error;
        var sw = new StringWriter();
        Console.SetError(sw);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { path });
            var at = emitted.IndexOf("// ---- Embedded DotCC.Libc runtime", StringComparison.Ordinal);
            return (at < 0 ? emitted : emitted[..at], sw.ToString());
        }
        finally { Console.SetError(prior); File.Delete(path); }
    }

    private static string Emit(string body) => Compile(body).Cs;

    /// <summary>An array whose extent is the constant under test, so the emitted
    /// <c>stackalloc</c> shows the folded value.</summary>
    private static int Folded(string declarations, string expression)
    {
        var cs = Emit($$"""
            #include <stddef.h>
            {{declarations}}
            int main(void) { char probe[1000 + (int)({{expression}})]; probe[0] = 0; return probe[0]; }
            """);
        var m = System.Text.RegularExpressions.Regex.Match(cs, @"stackalloc byte\[(\d+)\]");
        m.Success.ShouldBeTrue(cs);
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 1000;
    }

    /// <summary>The layout of a struct is computed once for the one around it. Computed twice, for its size and its alignment, the work
    /// doubles at each level: this program was never done, and CPython's, with its nested runtime state, took ten minutes.</summary>
    [Fact]
    public async Task The_layout_of_a_deeply_nested_struct_takes_one_walk()
    {
        const int depth = 60;
        var nested = string.Concat(Enumerable.Range(1, depth).Select(i => $"struct s{i} {{ struct s{i - 1} in; }};\n"));
        var source = $"struct s0 {{ char c; int a; }};\n{nested}int main(void) {{ struct s{depth} x = {{ 0 }}; return (int)__alignof__(x); }}\n";
        var emitted = Task.Run(() => Emit(source), TestContext.Current.CancellationToken);
        (await Task.WhenAny(emitted, Task.Delay(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken))).ShouldBe(emitted);
        (await emitted).ShouldContain("return (int)4UL;");
    }

    [Fact]
    public void A_packed_struct_is_sequential_with_pack_one()
    {
        var cs = Emit("""
            struct S { char a; int b; } __attribute__((packed));
            int main(void) { struct S s = { 1, 2 }; return s.b; }
            """);
        cs.ShouldContain(Layout + "Sequential, Pack = 1, Size = 5)]\nstruct S");
        cs.ShouldNotContain("FieldOffset");
    }

    [Fact]
    public void A_packed_member_gives_the_fields_their_offsets()
    {
        var cs = Emit("""
            struct S { char a; int b __attribute__((packed)); double d; };
            int main(void) { struct S s = { 1, 2, 3 }; return s.b; }
            """);
        cs.ShouldContain(Layout + "Explicit, Pack = 8, Size = 16)]");
        cs.ShouldContain("[System.Runtime.InteropServices.FieldOffset(1)]\n    public int b;");
        cs.ShouldContain("[System.Runtime.InteropServices.FieldOffset(8)]\n    public double d;");
    }

    [Fact]
    public void A_struct_holding_an_over_aligned_one_places_it_explicitly()
    {
        var cs = Emit("""
            struct Over { char a; int b; } __attribute__((aligned(16)));
            struct Holds { char a; struct Over that; char z; };
            int main(void) { struct Holds h; h.z = 1; return h.z; }
            """);
        cs.ShouldContain(Layout + "Sequential, Size = 16)]\nstruct Over");
        cs.ShouldContain("[System.Runtime.InteropServices.FieldOffset(16)]\n    public Over that;");
        cs.ShouldContain("[System.Runtime.InteropServices.FieldOffset(32)]\n    public byte z;");
    }

    [Theory]
    // .NET aligns the held struct by the fields it keeps: `In` by its chars, `Hdr` by its int.
    [InlineData("struct Msg { char tag; struct In in __attribute__((aligned(8))); };", "in", 8, 24)]
    [InlineData("struct Msg { char tag; struct Hdr in __attribute__((aligned(8))); };", "in", 8, 16)]
    [InlineData("struct Msg { char tag; struct In in[2] __attribute__((aligned(8))); };", "in", 8, 40)]
    [InlineData("struct Msg { char tag; struct In in; int x __attribute__((aligned(4))); };", "x", 24, 32)]
    // .NET makes `Mid` and `U` smaller than the model has them, so what follows one is placed too.
    [InlineData("struct Msg { struct Mid m; char t; int x __attribute__((aligned(4))); };", "t", 24, 32)]
    [InlineData("struct Msg { union U u; char t; int x __attribute__((aligned(4))); };", "t", 8, 16)]
    public void A_member_beside_a_left_out_array_is_placed_where_the_model_has_it(string holder, string member, int offset, int size)
    {
        var declarations = $$"""
            struct In { char b; long z[0]; char c; };
            struct Hdr { int len; long data[]; };
            struct Mid { char a; struct In in; };
            union U { long z[0]; char c; };
            {{holder}}
            """;
        Folded(declarations, $"offsetof(struct Msg, {member})").ShouldBe(offset);
        Folded(declarations, "sizeof(struct Msg)").ShouldBe(size);
        var cs = Emit(declarations + "\nint main(void) { struct Msg m; return sizeof m != 0; }");
        var msg = cs[cs.IndexOf("Explicit, Pack = 8, Size = " + size + ")]\nstruct Msg\n", StringComparison.Ordinal)..];
        System.Text.RegularExpressions.Regex.IsMatch(msg, $@"FieldOffset\({offset}\)\]\s+public \w+ @?{member};").ShouldBeTrue(msg);
    }

    [Theory]
    [InlineData("struct S { char a; int b; } __attribute__((packed));", "sizeof(struct S)", 5)]
    [InlineData("struct __attribute__((__packed__)) S { char a; int b; };", "offsetof(struct S, b)", 1)]
    [InlineData("struct S { char a; __attribute__((packed)) int b; };", "offsetof(struct S, b)", 1)]
    [InlineData("struct S { char a; int b __attribute__((aligned(16))); };", "sizeof(struct S)", 32)]
    [InlineData("struct S { char a; int b; char c; } __attribute__((packed, aligned(4)));", "sizeof(struct S)", 8)]
    [InlineData("struct S { char a; } __attribute__((aligned));", "_Alignof(struct S)", 16)]
    [InlineData("struct S { char a; int b __attribute__((aligned(4))); } __attribute__((packed));", "sizeof(struct S)", 8)]
    [InlineData("union S { char a[9]; double d; } __attribute__((packed));", "sizeof(union S)", 9)]
    [InlineData("#pragma pack(2)\nstruct S { char a; int b __attribute__((aligned(8))); };", "sizeof(struct S)", 6)]
    [InlineData("struct S { _Alignas(16) int x; char c; };", "sizeof(struct S)", 16)]
    [InlineData("struct S { char c; _Alignas(double) char d; };", "offsetof(struct S, d)", 8)]
    [InlineData("struct S { char a; int b; } __attribute__((aligned(2)));", "sizeof(struct S)", 8)]
    [InlineData("typedef struct { char a; long long v; } __attribute__((packed)) S;", "sizeof(S)", 9)]
    [InlineData("struct S { char a; struct { int i; char c; } __attribute__((packed)); int tail; };", "offsetof(struct S, tail)", 8)]
    [InlineData("struct S { char a; struct { struct { int i; }; } __attribute__((packed)); };", "offsetof(struct S, i)", 1)]
    public void Sizeof_and_offsetof_are_folded_from_the_same_layout(string declaration, string expression, int expected)
        => Folded(declaration, expression).ShouldBe(expected);

    [Theory]
    [InlineData("_Alignas(0) struct { int a; };", 8, 0)]
    [InlineData("_Alignas(8) struct { int a; };", 16, 8)]
    [InlineData("_Alignas(double) union { int a; char c; };", 16, 8)]
    [InlineData("struct { int a; } const;", 8, 0)]
    [InlineData("const struct { int a; };", 8, 0)]
    [InlineData("volatile union { int a; char c; };", 8, 0)]
    [InlineData("const _Alignas(8) struct { int a; };", 16, 8)]
    public void A_specifier_before_an_anonymous_member_keeps_the_member(string member, int size, int offset)
    {
        // An aligned member goes after `y`, so that its offset shows the alignment.
        var declaration = offset == 0 ? $"struct S {{ {member} int y; }};" : $"struct S {{ int y; {member} }};";
        Folded(declaration, "sizeof(struct S)").ShouldBe(size);
        Folded(declaration, "offsetof(struct S, a)").ShouldBe(offset);
        var (cs, stderr) = Compile(declaration + "\nint main(void) { struct S s = { 0 }; return s.a; }");
        stderr.ShouldNotContain("warning");
        // The member's `volatile` is its fields' too, so that read is a volatile one.
        var read = member.StartsWith("volatile", System.StringComparison.Ordinal)
            ? @"return global::System\.Threading\.Volatile\.Read\(ref s\.__anon_\w+\.a\);"
            : @"return s\.__anon_\w+\.a;";
        System.Text.RegularExpressions.Regex.IsMatch(cs, read).ShouldBeTrue(cs);
    }

    [Theory]
    [InlineData("__attribute__((aligned(8))) struct { int a; };", "aligned", 4)]
    [InlineData("const __attribute__((aligned(8))) union { int a; char c; };", "aligned", 4)]
    [InlineData("struct { int a; } const __attribute__((aligned(8)));", "aligned", 4)]
    [InlineData("__attribute__((packed)) struct { int a; };", "packed", 4)]
    [InlineData("__attribute__((aligned(16))) _Alignas(8) struct { int a; };", "aligned", 8)]
    public void A_gnu_attribute_among_an_anonymous_members_specifiers_is_ignored(string member, string attribute, int offset)
    {
        // gcc 15.2 ignores it without a word: only `_Alignas` aligns such a member.
        var declaration = $"struct S {{ char x; {member} }};";
        Folded(declaration, "offsetof(struct S, a)").ShouldBe(offset);
        var (_, stderr) = Compile(declaration + "\nint main(void) { struct S s = { 0 }; return s.a; }");
        stderr.ShouldContain($"'{attribute}' attribute ignored");
    }

    [Theory]
    [InlineData("const struct { int a; };")]
    [InlineData("union { int a; char c; } const;")]
    public void A_member_of_a_const_anonymous_one_is_read_only(string member)
        => Should.Throw<CompileException>(() => Compile($"struct S {{ {member} int y; }};\nint main(void) {{ struct S s = {{ 0 }}; s.a = 1; return s.a; }}"))
            .Message.ShouldContain("read-only");

    [Theory]
    [InlineData("tm", 64)]
    [InlineData("timespec", 32)]
    public void A_runtime_struct_with_a_body_takes_the_attribute(string tag, int offset)
    {
        var declaration = $"#include <time.h>\nstruct S {{ struct {tag} t; char x __attribute__((aligned(32))); }};";
        Folded(declaration, "offsetof(struct S, x)").ShouldBe(offset);
        Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldNotContain("warning");
    }

    [Fact]
    public void Offsetof_a_two_dimensional_array_member_takes_the_buffer_address()
        => Emit("""
            #include <stddef.h>
            struct S { int a; char rows[2][4]; };
            int main(void) { return (int)offsetof(struct S, rows); }
            """).ShouldNotContain("&((S*)Libc.OffsetOfBase)->rows");

    [Theory]
    [InlineData("enum __attribute__((packed)) E { A, B };", "byte")]
    [InlineData("enum E { A, B = 300 } __attribute__((packed));", "ushort")]
    [InlineData("enum E { A = -1, B = 200 } __attribute__((packed));", "short")]
    [InlineData("enum E { A = -1, B = 100 } __attribute__((packed));", "sbyte")]
    public void A_packed_enum_takes_the_smallest_type(string declaration, string underlying)
        => Emit(declaration + "\nint main(void) { enum E e = B; return e; }").ShouldContain("enum E : " + underlying + "\n");

    [Fact]
    public void A_packed_enum_constant_is_still_an_int()
        => Folded("enum E { A } __attribute__((packed));", "sizeof(A) * 10 + sizeof(enum E)").ShouldBe(41);

    [Theory]
    [InlineData("int n; struct S { int x __attribute__((aligned(n))); };", "requested alignment is not an integer constant")]
    [InlineData("struct S { int x __attribute__((aligned(3))); };", "requested alignment is not a positive power of 2")]
    [InlineData("struct S { int x; } __attribute__((aligned(0)));", "requested alignment is not a positive power of 2")]
    [InlineData("int x __attribute__((aligned(5)));", "requested alignment is not a positive power of 2")]
    [InlineData("void f(int x __attribute__((aligned(-8)))) { }", "requested alignment is not a positive power of 2")]
    public void A_bad_alignment_is_an_error(string declaration, string message)
        => Should.Throw<CompileException>(() => Emit(declaration + "\nint main(void) { return 0; }"))
            .Message.ShouldContain(message);

    [Theory]
    [InlineData("__attribute__((packed)) struct S { char a; int b; } x;", "'packed' attribute ignored")]
    [InlineData("typedef struct S { char a; int b; } T __attribute__((packed));", "'packed' attribute ignored")]
    [InlineData("int x __attribute__((packed));", "'packed' attribute ignored")]
    [InlineData("void f(int x __attribute__((packed))) { }", "'packed' attribute ignored")]
    [InlineData("struct S { int a; }; struct __attribute__((packed)) S *p;", "'packed' attribute ignored")]
    [InlineData("typedef int T __attribute__((aligned(16)));", "'aligned' attribute on typedef 'T' ignored")]
    [InlineData("struct S { unsigned a : 3, b : 30; char c; } __attribute__((packed));", "so the size is 9 where gcc's is 6")]
    [InlineData("struct S { unsigned v : 4, h : 4; unsigned char t; } __attribute__((packed));", "so the size is 5 where gcc's is 2")]
    public void What_is_not_done_is_warned_about(string declaration, string warning)
        => Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldContain(warning);

    [Fact]
    public void A_member_after_an_mtx_t_gets_its_own_offset()
    {
        var cs = Emit("#include <threads.h>\n"
            + "struct W { char c; int v __attribute__((aligned(64))); mtx_t m; int x; int y; };\n"
            + "int main(void) { struct W w; w.x = 1; return sizeof(struct W) != 0; }");
        cs.ShouldMatch(@"FieldOffset\(68\)\]\s+public mtx_t m;");
        cs.ShouldMatch(@"FieldOffset\(72\)\]\s+public int x;");
    }

    [Theory]
    [InlineData("struct W { char c; int v __attribute__((aligned(64))); va_list m; int x; };", "'va_list'")]
    [InlineData("struct W { char c; va_list m; int x; } __attribute__((packed));", "'va_list'")]
    [InlineData("struct V { va_list m; }; struct W { struct V v; int x __attribute__((aligned(32))); };", "'va_list'")]
    [InlineData("struct V { int v __attribute__((aligned(16))); }; struct W { va_list a; struct V v; int x; };", "'va_list'")]
    public void A_layout_past_a_type_of_unknown_size_is_not_applied(string declaration, string what)
    {
        var (cs, stderr) = Compile("#include <setjmp.h>\n#include <stdarg.h>\n" + declaration + "\nint main(void) { return 0; }");
        stderr.ShouldContain("dotcc does not know the size of " + what);
        cs[cs.IndexOf("struct W\n", StringComparison.Ordinal)..].ShouldNotContain("FieldOffset");
    }

    [Fact]
    public void Each_declaration_warns_for_itself()
        => Compile("int x __attribute__((packed));\nint y __attribute__((packed));\nint main(void) { return 0; }")
            .Stderr.Split("'packed' attribute ignored").Length.ShouldBe(3);

    [Fact]
    public void A_type_of_unknown_size_alone_warns_of_nothing()
        => Compile("#include <stdarg.h>\nstruct W { va_list m; int x; };\nint main(void) { return 0; }")
            .Stderr.ShouldNotContain("warning");

    [Theory]
    [InlineData("struct sz { int b : 32; unsigned long : 0; } __attribute__((packed));", "so the size is 4 where gcc's is 8")]
    [InlineData("struct sz { int b0 : 10; unsigned long : 0; } __attribute__((packed));", "so the size is 4 where gcc's is 8")]
    public void A_trailing_zero_width_bit_field_sizes_the_struct(string declaration, string warning)
        => Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldContain(warning);

    [Theory]
    [InlineData("_Generic(A, int: 1, unsigned char: 2, default: 3)", 1)]
    [InlineData("sizeof(A)", 4)]
    public void A_packed_enum_constant_has_the_type_int(string expression, int expected)
        => Folded("enum E { A } __attribute__((packed));", expression).ShouldBe(expected);

    [Theory]
    [InlineData("typeof(A) x = 300;")]
    [InlineData("auto x = A;")]
    public void A_packed_enum_constant_declares_an_int_under_c23(string declaration)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gnulayout-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"enum E {{ A }} __attribute__((packed));\nint main(void) {{ {declaration} return x; }}");
        try { Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")).ShouldContain("int x = "); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("[[gnu::packed]] struct S { char a; int b; };", "'packed' attribute ignored")]
    [InlineData("[[gnu::__packed__]] int x;", "'packed' attribute ignored")]
    [InlineData("[[gnu::aligned(16)]] typedef int T;", "'aligned' attribute on typedef 'T' ignored")]
    [InlineData("[[gnu::aligned(16)]] struct S { char a; };", "'aligned' attribute ignored")]
    [InlineData("void g(void) { [[gnu::aligned(16)]] typedef int T; }", "'aligned' attribute on typedef 'T' ignored")]
    [InlineData("void g(void) { [[gnu::packed]] int x = 0; }", "'packed' attribute ignored")]
    public void The_bracket_spelling_warns_as_the_gnu_one_does(string declaration, string warning)
        => Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldContain(warning);

    [Theory]
    [InlineData("[[gnu::aligned(16)]] int x;")]
    [InlineData("[[gnu::aligned(16)]] void g(void) { typedef int T; }")]
    public void The_bracket_spelling_is_silent_where_the_gnu_one_is(string declaration)
        => Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldNotContain("warning");

    [Theory]
    [InlineData("struct S { char a; int b; } __attribute__((packed));")]
    [InlineData("struct S { unsigned char a : 4, b : 4; unsigned short s; } __attribute__((packed));")]
    [InlineData("struct S { char a; int b __attribute__((aligned(16))); };")]
    [InlineData("typedef struct { char a; } __attribute__((aligned(16))) T;")]
    [InlineData("typedef int T __attribute__((aligned(4)));")]
    [InlineData("int x __attribute__((aligned(16)));")]
    public void A_layout_that_is_right_warns_of_nothing(string declaration)
        => Compile(declaration + "\nint main(void) { return 0; }").Stderr.ShouldNotContain("warning");
}
