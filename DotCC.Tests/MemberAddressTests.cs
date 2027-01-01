#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The address of a member through a pointer (GH #682): the pointer plus the member's offset, where C#'s <c>&amp;p-&gt;m</c> reads a byte
/// at <c>p</c>, and a constant where the pointer is one. End to end in the fixtures <c>member-address/</c> and
/// <c>member-address-kinds/</c>.
/// </summary>
public sealed class MemberAddressTests
{
    private const string Types = """
        #include <stddef.h>
        #include <stdarg.h>
        #include <time.h>
        struct in { char c; int n[4]; double d; };
        struct s { int a; int arr[3]; long b; char name[8]; struct in in; struct in pair[2]; struct { short x; long v; }; struct s *next; int *ptrs[2]; int grid[2][3]; };
        union u { int a; char b[8]; struct in in; };
        struct head { int n; long data[]; };
        struct after { char c; struct head h; int y; };
        struct list { char c; va_list args; int y; };

        """;

    private static string With(string source, Func<string, string> compile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ma-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, Types + source);
        try { return compile(path); }
        finally { File.Delete(path); }
    }

    private static string Emit(string source) => With(source, path => Compiler.EmitCSharp(new[] { path }));

    [Theory]
    [InlineData("long *", "&p->b", "(long*)((byte*)p + 16)")]
    [InlineData("int *", "&p->a", "(int*)p")]
    [InlineData("long *", "&(*p).b", "(long*)((byte*)p + 16)")]
    [InlineData("long *", "&p[i].b", "(long*)((byte*)&p[i] + 16)")]
    [InlineData("long *", "&p->next->b", "(long*)((byte*)p->next + 16)")]
    [InlineData("double *", "&p->in.d", "(double*)((byte*)p + 56)")]
    [InlineData("long *", "&p->v", "(long*)((byte*)p + 136)")]
    [InlineData("struct s **", "&p->next", "(s**)((byte*)p + 144)")]
    [InlineData("int *", "p->arr", "(int*)((byte*)p + 4)")]
    [InlineData("int *", "p->in.n", "(int*)((byte*)p + 36)")]
    [InlineData("struct in *", "p->pair", "(@in*)((byte*)p + 64)")]
    [InlineData("int *", "&p->arr[i]", "&((int*)((byte*)p + 4))[i]")]
    [InlineData("int *", "p->pair[i].n", "(int*)((byte*)&((@in*)((byte*)p + 64))[i] + 4)")]
    [InlineData("int (*)[3]", "&p->arr", "(int*)((byte*)p + 4)")]
    // One cast says what the pointer is.
    [InlineData("char *", "p->name", "(byte*)p + 24")]
    [InlineData("char *", "(char *)&p->b", "(byte*)p + 16")]
    [InlineData("struct in *", "(struct in *)&p->b", "(@in*)((byte*)p + 16)")]
    public void The_address_of_a_member_through_a_pointer_is_an_addition(string type, string expression, string expected)
    {
        var declared = type.Contains("(*)", StringComparison.Ordinal) ? type.Replace("(*)", "(*f(struct s *p, int i))") : $"{type}f(struct s *p, int i)";
        Emit($"{declared} {{ return {expression}; }}\nint main(void) {{ return 0; }}\n").ShouldContain($"return {expected};");
    }

    [Theory]
    // An element that is read or written is named where it is, which for a pointer to no object is an access in C as well.
    [InlineData("return p->arr[i];", "return p->arr[i];")]
    [InlineData("p->arr[i] = 1; return 0;", "p->arr[i] = 1;")]
    [InlineData("return p->a;", "return p->a;")]
    [InlineData("return *p->ptrs[i];", "return *((int**)((byte*)p + 152))[i];")]
    [InlineData("return p->grid[i][1];", "return ((int*)((byte*)p + 168) + i * 3)[1];")]
    // The address of a member of an object needs no pointer.
    [InlineData("struct s v; int *q = &v.a; *q = 1; return v.a;", "int* q = &v.a;")]
    public void An_access_stays_as_it_is(string body, string expected)
        => Emit($"int f(struct s *p, int i) {{ {body} }}\nint main(void) {{ return 0; }}\n").ShouldContain(expected);

    [Fact]
    public void A_member_of_a_union_is_where_the_union_is()
    {
        var emitted = Emit("char *f(union u *p) { return p->b; }\ndouble *g(union u *p) { return &p->in.d; }\nint main(void) { return 0; }\n");
        emitted.ShouldContain("return (byte*)p;");
        emitted.ShouldContain("return (double*)((byte*)p + 24);");
    }

    /// <summary>A flexible array is left out of the C# struct, so .NET aligns a struct that holds one to less than C does. The offset is
    /// the one of the field in the C# struct.</summary>
    [Fact]
    public void The_offset_is_the_one_of_the_emitted_struct()
        => Emit("int *f(struct after *p) { return &p->y; }\nint main(void) { return 0; }\n").ShouldContain("return (int*)((byte*)p + 12);");

    /// <summary>Only .NET knows where a field is that comes after one it alone sizes, or in a struct of the runtime.</summary>
    [Theory]
    [InlineData("int *f(struct list *p) { return &p->y; }", "return &p->y;")]
    [InlineData("int *f(struct tm *p) { return &p->tm_year; }", "return &p->tm_year;")]
    public void A_field_whose_offset_is_not_known_is_left_to_CSharp(string function, string expected)
        => Emit(function + "\nint main(void) { return 0; }\n").ShouldContain(expected);

    private const string HandWritten = """
        #define OFF(T, m) ((size_t)&((T *)0)->m)
        enum at { B = OFF(struct s, b), ELEMENT = OFF(struct s, pair[1].n[2]), ARRAY = (size_t)((struct s *)0)->arr, V = OFF(struct s, v),
               SECOND = (size_t)&((struct s *)0)[1].a, SIXTEEN = (size_t)&((struct s *)16)->b, IN_UNION = OFF(union u, in.d), DEREF = (size_t)&(*(struct s *)0).b,
               APART = (char *)&((struct s *)0)->b - (char *)0, ELEMENTS = &((struct s *)0)->arr[2] - ((struct s *)0)->arr, ADDED = (size_t)((long *)0 + 3) };
        _Static_assert(OFF(struct s, in.d) == offsetof(struct s, in.d), "");
        _Static_assert(&((struct s *)0)->a == 0 && &((struct s *)0)->b != 0, "");
        static char sized[OFF(struct s, b)];
        struct bits { unsigned w : OFF(struct s, arr); };
        static int *null_member = &((struct s *)0)->a;
        int main(void) { return sizeof sized + B + ELEMENT + ARRAY + V + SECOND + SIXTEEN + IN_UNION + DEREF + APART + ELEMENTS + ADDED + (null_member != 0); }

        """;

    [Fact]
    public void Through_a_pointer_that_is_a_constant_it_is_one()
    {
        var emitted = Emit(HandWritten);
        foreach (var (name, value) in new[]
        {
            ("B", 16), ("ELEMENT", 108), ("ARRAY", 4), ("V", 136), ("SECOND", 192), ("SIXTEEN", 32), ("IN_UNION", 24), ("DEREF", 16), ("APART", 16), ("ELEMENTS", 2), ("ADDED", 24),
        })
        {
            emitted.ShouldContain($"{name} = {value},");
        }
        emitted.ShouldContain("byte* sized = Libc.GlobalArrayZeroed<byte>(16);");
    }

    [Fact]
    public void It_is_a_constant_on_the_wasm_target_too() => With(HandWritten, path => Compiler.EmitWat(new[] { path })).ShouldContain("i32.const 108");

    /// <summary>A pointer that is no constant makes none.</summary>
    [Theory]
    [InlineData("static struct s v; enum { A = (size_t)&v.b };")]
    [InlineData("static struct s *p; enum { A = (size_t)&p->b };")]
    [InlineData("enum { A = ((struct s *)0)->b };")]
    public void The_address_of_an_object_is_no_integer_constant(string declaration)
        => Should.Throw<Exception>(() => Emit(declaration + "\nint main(void) { return A; }\n")).Message.ShouldContain("non-constant");
}
