#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GNU C's arithmetic on a pointer to <c>void</c> and on a pointer to a function, in steps of one byte (GH #674): C# has none. End
/// to end in the <c>void-pointer-arithmetic/</c> fixture.
/// </summary>
[Collection("VoidPointers")]
public sealed class VoidPointerTests
{
    private static string Emit(string program)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-voidptr-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, program);
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Translation); }
        finally { File.Delete(path); }
    }

    /// <summary>The C# of a function with <paramref name="statement"/> in it.</summary>
    private static string Body(string statement) => Emit($$"""
        struct s { int a; void *p; } g1; void *g; void **look = &g; enum e { ONE = 1 }; int one(void) { return 1; } void use(const void *p);
        int f(void *v, const void *w, char *c, int n, struct s *s, void **pp, int (*fp)(void), enum e k) { {{statement}} return 0; }
        int main(void) { return 0; }
        """);

    [Theory]
    [InlineData("use(v + 2);", "use((void*)((byte*)v + 2));")]
    [InlineData("use(n + v);", "use((void*)((byte*)v + n));")]
    [InlineData("use(v - n);", "use((void*)((byte*)v - n));")]
    [InlineData("use(v - (n + 1));", "use((void*)((byte*)v - (n + 1)));")]
    [InlineData("use(v + n * 2 - 1);", "use((void*)((byte*)(void*)((byte*)v + n * 2) - 1));")]
    [InlineData("n = v - w;", "n = (int)((byte*)v - (byte*)w);")]
    [InlineData("v++;", "v = (void*)((byte*)v + 1);")]
    [InlineData("--v;", "v = (void*)((byte*)v - 1);")]
    [InlineData("v += n;", "v = (void*)((byte*)v + n);")]
    [InlineData("v -= k;", "v = (void*)((byte*)v - (int)k);")]
    [InlineData("s->p++;", "s->p = (void*)((byte*)s->p + 1);")]
    [InlineData("use(++v);", "use(v = (void*)((byte*)v + 1));")]
    [InlineData("use(v++);", "use((void*)((byte*)(v = (void*)((byte*)v + 1)) - 1));")]
    [InlineData("use(&v[n]);", "use((void*)((byte*)v + n));")]
    [InlineData("use(&*v);", "use(v);")]
    [InlineData("g += 2;", "g = (nint)((void*)((byte*)(void*)g + 2));")]
    public void A_void_pointer_steps_by_a_byte_pointer(string statement, string expected) => Body(statement).ShouldContain(expected);

    /// <summary>The places that a pointer leads through are evaluated once.</summary>
    [Fact]
    public void A_place_is_evaluated_once()
    {
        var body = Body("*pp++ += 2;");
        body.Split("pp++").Length.ShouldBe(2);
        body.ShouldContain("(void*)((byte*)");
    }

    [Theory]
    [InlineData("fp = fp + 1;", "fp = (delegate*<int>)((byte*)fp + 1);")]
    [InlineData("fp--;", "fp = (delegate*<int>)((byte*)fp - 1);")]
    [InlineData("fp = one + 1;", "fp = (delegate*<int>)((byte*)(delegate*<int>)(&one) + 1);")]
    [InlineData("n = fp - one;", "n = (int)((byte*)fp - (byte*)(delegate*<int>)(&one));")]
    public void So_does_a_pointer_to_a_function(string statement, string expected) => Body(statement).ShouldContain(expected);

    /// <summary>A pointer that C# steps itself keeps its operators.</summary>
    [Theory]
    [InlineData("c++; c += 2;", "c += 2;")]
    [InlineData("c = c + n;", "c = c + n;")]
    public void Another_pointer_keeps_the_operators_of_CSharp(string statement, string expected)
    {
        var body = Body(statement);
        body.ShouldContain(expected);
        body.ShouldNotContain("(byte*)c");
    }

    [Fact]
    public void The_size_of_void_and_of_a_function_is_one() => Should.NotThrow(() => Emit("""
        typedef int fn(int); typedef void nothing; int f(int); void *v; const void *c; int (*fp)(int);
        _Static_assert(sizeof(void) == 1, "void");
        _Static_assert(sizeof(const void) == 1 && sizeof(nothing) == 1, "qualified, by another name");
        _Static_assert(sizeof *v == 1 && sizeof(*c) == 1 && sizeof v[2] == 1, "what a pointer leads to");
        _Static_assert(sizeof((void)0) == 1, "a void expression");
        _Static_assert(sizeof f == 1 && sizeof(fn) == 1 && sizeof(int(int)) == 1, "a function");
        _Static_assert(sizeof *fp == 1 && sizeof **fp == 1, "what a pointer to one leads to");
        _Static_assert(sizeof fp == 8 && sizeof &f == 8 && sizeof v == 8, "the pointers");
        int main(void) { return 0; }
        """));

    /// <summary>There is no object to read where a <c>void *</c> leads to, and its pointer is still evaluated.</summary>
    [Fact]
    public void Nothing_is_read_through_a_void_pointer()
    {
        Body("*v; (void)*v; v[1]; (void)v[n];").ShouldNotContain("*v");
        Body("(void)*pp++; v = pp;").ShouldContain("pp++");
    }

    /// <summary>An index into the table on wasm, which steps by one.</summary>
    [Fact]
    public void A_pointer_to_a_function_steps_by_one_in_wasm()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-voidptr-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, "int f(int (*p)(void), long n) { p += n; p++; return p - (p - 1); } int g(void) { return 0; } int main(void) { return f(g, 2); }");
        try
        {
            var wat = Compiler.EmitWat(new[] { path });
            var body = wat[wat.IndexOf("(func $f ", StringComparison.Ordinal)..];
            body = body[..body.IndexOf("(func ", 6, StringComparison.Ordinal)];
            body.ShouldContain("i32.wrap_i64");
            body.ShouldContain("i32.const 1");
            body.ShouldNotContain("i32.mul");
            body.ShouldNotContain("i32.div_s");
        }
        finally { File.Delete(path); }
    }
}
