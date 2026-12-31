#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A struct, union or enum tag has the scope of its declaration (C11 6.2.1, 6.7.2.3), and a definition in another scope makes
/// another type. The emitted C# has all types in one namespace, so the second <c>struct p</c> is a <c>p__1</c> there. At file
/// scope each file declares its types for itself, and two files have one type where they say the same (GH #660).
/// End-to-end in <c>tag-scopes/</c>, <c>tag-scopes-c99/</c> and <c>unit-types/</c> (gcc-matched).
/// </summary>
[Collection("Tags")]
public sealed class TagScopeTests
{
    private static T With<T>(string[] units, Func<string[], T> compile)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-tags-").FullName;
        try
        {
            var paths = units.Select((text, i) => Path.Combine(folder, $"{(char)('a' + i)}.c")).ToArray();
            foreach (var (path, text) in paths.Zip(units)) { File.WriteAllText(path, text); }
            return compile(paths);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string EmitAs(string std, params string[] units) =>
        With(units, paths => Compiler.EmitCSharp(paths, emit: EmitMode.Translation, dialect: CDialect.Parse(std)));

    private static string Emit(params string[] units) => EmitAs("c17", units);

    private static string Error(params string[] units) => Should.Throw<CompileException>(() => Emit(units)).Message;

    /// <summary>The members of the struct or enum <paramref name="name"/> in C#.</summary>
    private static string Members(string emitted, string name) =>
        Regex.Replace(Regex.Match(emitted, $@"\b(?:struct|enum) {name}\b[^{{]*\{{([^}}]*)\}}").Groups[1].Value, @"(\s|public |unsafe )+", " ").Trim();

    private const string Main = "\nint main(void) { return 0; }\n";

    // ---- in one file -----------------------------------------------------

    [Theory]
    [InlineData("int f(void) { struct p { char c; } x = { 1 }; return x.c; }", "byte c;")]
    [InlineData("int f(void) { { struct p { char c; } x = { 1 }; return x.c; } }", "byte c;")]
    [InlineData("int f(struct p { char c; } x) { return x.c; }", "byte c;")]
    [InlineData("int f(void) { struct p; struct p { char c; } x = { 1 }; return x.c; }", "byte c;")]
    [InlineData("int f(void) { union p { char c; } x = { 1 }; return x.c; }", "[System.Runtime.InteropServices.FieldOffset(0)] byte c;")]
    [InlineData("int f(void) { enum p { A, B } x = B; return x; }", "A = 0, B = 1,")]
    [InlineData("int f(void) { typedef struct { char c; } p; p x = { 1 }; return x.c; }", "byte c;")]
    [InlineData("int f(void) { if (1) return sizeof(struct p { char c; }); return 0; }", "byte c;")]
    [InlineData("int f(void) { for (struct p { char c; } x = { 1 }; ; ) return x.c; }", "byte c;")]
    public void A_tag_declared_again_inside_is_another_type(string function, string members)
    {
        var emitted = Emit("struct p { int a; };\n" + function + "\nint g(struct p y) { return y.a; }" + Main);
        Members(emitted, "p").ShouldBe("int a;");
        Members(emitted, "p__1").ShouldBe(members);
        emitted.ShouldContain("g(p y)");
    }

    /// <summary>What was declared before keeps its type, and in a definition the tag is that definition's own.</summary>
    [Fact]
    public void A_name_means_what_is_in_scope_where_it_stands()
    {
        var emitted = Emit("""
            struct p { int a; };
            int f(struct p *o) {
                struct hold { struct p *before; } h = { o };
                struct p { struct p *next; struct hold *up; } x = { 0, &h };
                struct p *q = &x;
                return q->up->before->a + (q->next == 0);
            }
            """ + Main);
        emitted.ShouldContain("f(p* o)");
        Members(emitted, "hold").ShouldBe("p* before;");
        Members(emitted, "p__1").ShouldBe("p__1* next; hold* up;");
        emitted.ShouldContain("p__1* q = &x;");
    }

    /// <summary>Two blocks beside each other, or two statements without braces, have nothing to do with one another.</summary>
    [Fact]
    public void Each_block_has_its_own()
    {
        var emitted = Emit("""
            int f(int c) {
                { struct p { int a; } x = { 1 }; c += x.a; }
                { struct p { char b; } x = { 2 }; c += x.b; }
                if (c) c = sizeof(struct p { short s; }); else c = sizeof(struct p { double d; });
                return c;
            }
            """ + Main);
        new[] { "p", "p__1", "p__2", "p__3" }.Select(name => Members(emitted, name)).ShouldBe(["int a;", "byte b;", "short s;", "double d;"]);
    }

    /// <summary>C has tags and ordinary names apart, and C# does not. The tag's type keeps the name.</summary>
    [Theory]
    [InlineData("typedef struct { int a; } p; struct p { char c; };")]
    [InlineData("struct p { char c; }; typedef struct { int a; } p;")]
    public void A_typedef_of_an_untagged_struct_is_no_tag(string types)
    {
        var emitted = Emit(types + " int f(p x, struct p y) { return x.a + y.c; }" + Main);
        emitted.ShouldContain("f(p__1 x, p y)");
        Members(emitted, "p__1").ShouldBe("int a;");
    }

    /// <summary>The number goes past a name that the program has.</summary>
    [Fact]
    public void A_name_that_is_taken_is_not_given()
    {
        var emitted = Emit("struct p { int a; }; struct p__1 { int b; }; int f(void) { struct p { char c; } x = { 1 }; return x.c; }" + Main);
        Members(emitted, "p__1").ShouldBe("int b;");
        Members(emitted, "p__2").ShouldBe("byte c;");
    }

    /// <summary>One scope can have a definition twice from C23 on, if both say the same, and dotcc takes it in every
    /// dialect.</summary>
    [Theory]
    [InlineData("struct p { int a; }; struct p { int a; };", null)]
    [InlineData("struct p { int a; }; struct p { signed a; };", null)]
    [InlineData("enum e { A, B }; enum e { A, B };", null)]
    [InlineData("struct p { int a; }; struct p { char a; };", "redefinition of 'struct p'")]
    [InlineData("struct p { int a; }; struct p { int b; };", "redefinition of 'struct p'")]
    [InlineData("union p { int a; }; union p { int a, b; };", "redefinition of 'union p'")]
    [InlineData("enum e { A, B }; enum e { A, B = 2 };", "redeclaration of 'enum e'")]
    [InlineData("struct p { int a; }; union p { int a; };", "'p' defined as wrong kind of tag")]
    [InlineData("struct p { int a; }; enum p { A };", "'p' defined as wrong kind of tag")]
    [InlineData("struct p { int a; }; union p *q;", "'p' defined as wrong kind of tag")]
    [InlineData("enum p { A }; struct p *q;", "'p' defined as wrong kind of tag")]
    [InlineData("int f(void) { struct p { int a; }; struct p { char a; }; return 0; }", "redefinition of 'struct p'")]
    public void One_scope_has_one_type_of_a_name(string types, string? error)
    {
        if (error is null) { Emit(types + Main); }
        else { Error(types + Main).ShouldContain(error); }
    }

    // C23 6.2.7p1 (N3037): types with the same tag and the same members are compatible, also from two scopes of a file.
    [Theory]
    [InlineData("c17", "struct p { int a; struct p *n; }", 2)]
    [InlineData("c23", "struct p { int a; struct p *n; }", 1)]
    [InlineData("c23", "struct p { int b; }", 2)]
    [InlineData("c17", "enum p { A, B }", 2)]
    [InlineData("c23", "enum p { A, B }", 1)]
    public void C23_has_one_type_for_two_scopes_that_say_the_same(string std, string inner, int types)
    {
        var outer = inner.Replace("int b", "int a");
        var emitted = EmitAs(std, $"{outer}; int f(void) {{ {inner} x = {{ 0 }}; return sizeof x; }}" + Main);
        Regex.Matches(emitted, @"\b(struct|enum) p(__\d)?\b").Count.ShouldBe(types);
    }

    /// <summary>The same words are another type where a name in them means another thing.</summary>
    [Fact]
    public void C23_tells_types_with_the_same_words_apart_by_what_they_mean()
    {
        var emitted = EmitAs("c23", "typedef int T; struct p { T a; }; int f(void) { typedef char T; struct p { T a; } x = { 1 }; return x.a; }" + Main);
        Members(emitted, "p").ShouldBe("int a;");
        Members(emitted, "p__1").ShouldBe("byte a;");
    }

    [Theory]
    [InlineData("struct p x = { 1 }; { struct p { int a; } y = { 2 }; x = y; } return x.a;", "incompatible types when assigning to type 'struct p' from type 'struct p'")]
    [InlineData("struct p x = { 1 }; struct p { int a; } y = x; return y.a;", "incompatible types when initializing type 'struct p' using type 'struct p'")]
    [InlineData("struct q y = { 1 }; return take(y);", "incompatible types when passing argument 1 to 'take', 'struct p' from 'struct q'")]
    [InlineData("take(give()); r y = give(); return y.b;", "incompatible types when initializing type 'r' using type 'struct p'")]
    public void A_struct_does_not_convert_to_another(string body, string error) =>
        Error("struct p { int a; }; struct q { int a; }; typedef struct { int b; } r; int take(struct p x); struct p give(void); int f(void) { " + body + " }" + Main)
            .ShouldContain(error);

    [Fact]
    public void A_function_returns_the_struct_it_says() =>
        Error("struct p { int a; }; struct p f(void) { union u { int a; } y = { 1 }; return y; }" + Main)
            .ShouldContain("incompatible types when returning type 'union u' but 'struct p' was expected");

    // ---- the runtime's types ---------------------------------------------

    /// <summary>The IR knows a type of the runtime by its C name, so a type of the program's own goes by another.</summary>
    [Theory]
    [InlineData("struct tm { char c; };", "tm")]
    [InlineData("struct FILE { char c; };", "FILE")]
    [InlineData("typedef struct { char c; } div_t;", "div_t")]
    public void A_type_named_like_one_of_the_runtime_s_gets_another_name(string type, string name)
    {
        var emitted = Emit(type + Main);
        Members(emitted, name + "__1").ShouldBe("byte c;");
        emitted.ShouldNotContain($"struct {name}\n");
    }

    [Fact]
    public void Another_file_can_have_the_runtime_s_type()
    {
        var emitted = Emit("struct tm { char c; }; int f(struct tm *t) { return t->c; }", "#include <time.h>\nint g(struct tm *t) { return t->tm_year; }", Main);
        emitted.ShouldContain("f(tm__1* t)");
        emitted.ShouldContain("g(tm* t)");
    }

    // ---- in several files ------------------------------------------------

    /// <summary>Two files' types are one where the definitions have the same words, and each name in these means the same.</summary>
    [Theory]
    [InlineData("struct p { int a; };", "struct p { int a; };", 1)]
    [InlineData("struct p { int a; };", "struct p { char a; };", 2)]
    [InlineData("typedef int T; struct p { T a; };", "typedef int T; struct p { T a; };", 1)]
    [InlineData("typedef int T; struct p { T a; };", "typedef char T; struct p { T a; };", 2)]
    [InlineData("typedef int T; typedef T U; struct p { U a; };", "typedef char T; typedef T U; struct p { U a; };", 2)]
    [InlineData("enum { N = 1 }; struct p { int a[N]; };", "enum { N = 2 }; struct p { int a[N]; };", 2)]
    [InlineData("constexpr int N = 1; struct p { int a[N]; };", "constexpr int N = 2; struct p { int a[N]; };", 2)]
    [InlineData("struct q { int a; }; struct p { struct q *a; };", "struct q { char a; }; struct p { struct q *a; };", 2)]
    [InlineData("struct p { struct q *a; }; struct q { int a; };", "struct p { struct q *a; }; struct q { char a; };", 2)]
    [InlineData("struct p { struct q *a; };", "struct p { struct q *a; }; struct q { char a; };", 1)]
    [InlineData("struct p { struct p *a; };", "struct p { struct p *a; };", 1)]
    [InlineData("struct q; struct p { struct q *a; }; struct q { struct p *b; };", "struct q; struct p { struct q *a; }; struct q { struct p *b; };", 1)]
    [InlineData("struct q; struct p { struct q *a; }; struct q { struct p *b; };", "struct q; struct p { struct q *a; }; struct q { struct p *b, *c; };", 2)]
    [InlineData("#pragma pack(1)\nstruct p { char a; int b; };", "struct p { char a; int b; };", 2)]
    [InlineData("struct p { int a; };", "union p { int a; };", 2)]
    [InlineData("typedef struct { int a; } p;", "typedef struct { int a; } p;", 1)]
    [InlineData("typedef struct { int a; } p;", "typedef struct { char a; } p;", 2)]
    [InlineData("struct p { struct { int a; }; };", "struct p { struct { int a; }; };", 1)]
    [InlineData("enum p { A, B };", "enum p { A, B };", 1)]
    [InlineData("enum p { A, B };", "enum p { B, A };", 2)]
    public void Files_share_a_type_that_means_the_same_in_both(string first, string second, int types) =>
        Regex.Matches(EmitAs("c23", first, second, Main), @"\b(struct|enum) p(__\d)?\b").Count.ShouldBe(types);

    /// <summary>A third file shares with the one that agrees with it, whichever came first.</summary>
    [Fact]
    public void A_file_finds_the_type_it_shares_among_several()
    {
        const string one = "struct q; struct p { struct q *a; }; struct q { struct p *b; int c; };", other = "struct q; struct p { struct q *a; }; struct q { struct p *b; char c; };";
        var emitted = Emit(one + "int f(struct p *x) { return x->a->c; }", other + "int g(struct p *x) { return x->a->c; }",
            other + "int h(struct p *x) { return x->a->c; }", one + "int i(struct p *x) { return x->a->c; }", Main);
        emitted.ShouldContain("f(p* x)");
        emitted.ShouldContain("g(p__1* x)");
        emitted.ShouldContain("h(p__1* x)");
        emitted.ShouldContain("i(p* x)");
    }

    /// <summary>A header's type that has no name but in a pointer or an array is one type for all that include it.</summary>
    [Theory]
    [InlineData("typedef struct { int a; } *P;")]
    [InlineData("typedef struct { int a; } *P, V;")]
    [InlineData("typedef struct { int a; } P[1];")]
    public void A_header_s_untagged_type_is_one(string type)
    {
        var emitted = Emit(type + " int f(P x) { return x->a; }", type + " int f(P x); int g(P x) { return f(x); }", Main);
        Regex.Matches(emitted, @"\bstruct __Anon\d").Count.ShouldBe(1);
        emitted.ShouldContain("return f(x);");
    }

    // ---- what goes from file to file -------------------------------------

    private const string Opaque = "struct s; struct s *make(int v); int get(const struct s *x); int each(int (*f)(struct s *), struct s *x); extern struct s *now;\n";
    private const string Private = "struct s { double d; int v; }; int other(void) { struct s x = { 1, 2 }; return x.v; }";
    private const string Real = """
        struct s { int v; }; static struct s one; struct s *now;
        struct s *make(int v) { one.v = v; now = &one; return now; }
        int get(const struct s *x) { return x->v; }
        int each(int (*f)(struct s *), struct s *x) { return f(x); }
        """;

    /// <summary>A file that only points to a struct has a type for it, and the file that defines it another one, once a third file
    /// has a private struct of that name. A pointer that goes from one to the other is cast.</summary>
    [Theory]
    [InlineData("return get(make(1));", "return get((s__1*)(s*)make(1));")]
    [InlineData("struct s *x = make(1); return get(x);", "s* x = (s*)make(1);\n        return get((s__1*)x);")]
    [InlineData("make(1); return get(0);", "make(1);\n        return get(null);")]
    [InlineData("void *v = make(1); return get(v);", "void* v = (s*)make(1);\n        return get((s__1*)(v));")]
    [InlineData("now = now; return get(now);", "now = (nint)((s*)now);\n        return get((s__1*)(s*)now);")]
    [InlineData("struct s **x = &now; return get(*x);", "return get((s__1*)*x);")]
    [InlineData("int (*g)(const struct s *) = get; return g(now);", "delegate*<s*, int> g = (delegate*<s*, int>)(delegate*<s__1*, int>)&get;\n        return g((s*)now);")]
    [InlineData("return each(mine, now);", "return each((delegate*<s__1*, int>)(delegate*<s*, int>)&mine, (s__1*)(s*)now);")]
    public void A_pointer_to_a_struct_that_one_file_defines_is_cast(string body, string expected)
    {
        var emitted = Emit(Opaque + "static int mine(struct s *x) { return x != 0; } int f(void) { " + body + " }", Private, Real, Main);
        emitted.ShouldContain(expected);
        emitted.ShouldContain("get(s__1* x)");
    }

    /// <summary>With no other struct of the name, the first file's type is completed by the one that defines it.</summary>
    [Fact]
    public void Without_a_private_type_there_is_one()
    {
        var emitted = Emit(Opaque + "int f(void) { return get(make(1)); }", Real, Main);
        emitted.ShouldContain("return get(make(1));");
        emitted.ShouldNotContain("s__1");
    }

    /// <summary>Two files that define one type in other words exchange its values too.</summary>
    [Theory]
    [InlineData("return add(g, g).b;", "return System.Runtime.CompilerServices.Unsafe.BitCast<p__1, p>(add(System.Runtime.CompilerServices.Unsafe.BitCast<p, p__1>(System.Runtime.CompilerServices.Unsafe.As<p__1, p>(ref g)), ")]
    [InlineData("g.a = 1; return 0;", "System.Runtime.CompilerServices.Unsafe.As<p__1, p>(ref g).a = 1;")]
    [InlineData("return t[1].b;", "return ((p*)t)[1].b;")]
    [InlineData("return next(ONE) == TWO;", "(e)next((e__1)(e.ONE))")]
    public void A_value_of_a_type_that_two_files_define_is_converted(string body, string expected) =>
        Emit("struct p { int a, b; }; enum e { ONE, TWO }; extern struct p g, t[]; struct p add(struct p x, struct p y); enum e next(enum e x);\nint f(void) { " + body + " }",
            "struct p { int a; int b; }; enum e { ONE = 0, TWO = 1 }; struct p g, t[2]; struct p add(struct p x, struct p y) { x.a += y.a; return x; } enum e next(enum e x) { return x + 1; }", Main)
            .ShouldContain(expected);

    // ---- separate compilation --------------------------------------------

    /// <summary>Two objects can each have a type of a block's. At file scope the linker still wants one type of a name.</summary>
    [Theory]
    [InlineData("int f(void) { struct p { int a; } x = { 1 }; return x.a; }", "int g(void) { struct p { char a, b; } x = { 1, 2 }; return x.b; }", true)]
    [InlineData("int f(void) { typedef struct { int a; } *P; return sizeof *(P)0; }", "int g(void) { typedef struct { char a, b; } *P; return sizeof *(P)0; }", true)]
    [InlineData("struct p { int a; }; int f(struct p *x) { return x->a; }", "struct p { char a; }; int g(struct p *x) { return x->a; }", false)]
    public void Objects_keep_the_types_of_blocks_apart(string first, string second, bool links)
    {
        string Link() => With([first, second, Main], paths => Compiler.LinkObjects(paths.Select(path =>
        {
            var obj = Path.ChangeExtension(path, ".cs");
            File.WriteAllText(obj, Compiler.EmitObject(path));
            return obj;
        }).ToArray()));
        if (links) { Link().ShouldContain("static int main()"); }
        else { Should.Throw<CompileException>(Link).Message.ShouldContain("type 'p' is defined differently"); }
    }
}
