#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for taking the address of a static-field-backed variable. A C
/// global / static-local of value type lowers to a C# <c>static</c> field, which
/// is a MOVEABLE variable — a bare <c>&amp;field</c> is CS0212. dotcc hands the
/// (stable) address back via <c>Unsafe.AsPointer(ref field)</c>. A genuine LOCAL
/// is a fixed variable, so its <c>&amp;</c> stays the plain form. End-to-end in
/// the <c>addr-of-global/</c> fixture.
/// </summary>
[Collection("AddrOfGlobal")]
public sealed class AddrOfGlobalTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-addr-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void address_of_global_scalar_uses_unsafe_aspointer()
    {
        var emitted = Emit("""
            int g = 0;
            int* take(void) { return &g; }
            int main(void) { return *take(); }
            """);
        emitted.ShouldContain("(int*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref g)");
        emitted.ShouldNotContain("(&g)");
    }

    [Fact]
    public void address_of_global_struct_uses_unsafe_aspointer()
    {
        var emitted = Emit("""
            typedef struct { int a; } S;
            static S s;
            S* take(void) { return &s; }
            int main(void) { return take()->a; }
            """);
        emitted.ShouldContain("(S*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref s)");
    }

    [Fact]
    public void address_of_static_local_uses_unsafe_aspointer()
    {
        var emitted = Emit("""
            int next(void) { static int seed = 1; int* p = &seed; (*p)++; return seed; }
            int main(void) { return next(); }
            """);
        emitted.ShouldContain("Unsafe.AsPointer(ref seed__s0)");
    }

    [Fact]
    public void address_of_a_plain_local_stays_the_bare_form()
    {
        // Guard: a real local is a fixed variable — its `&` must NOT be rewritten.
        var emitted = Emit("""
            int main(void) { int x = 5; int* p = &x; return *p; }
            """);
        emitted.ShouldContain("&x");
        emitted.ShouldNotContain("Unsafe.AsPointer(ref x)");
    }

    /// <summary>A pointer whose address is taken has an <c>nint</c> for its slot. The value of an assignment to it is the pointer all
    /// the same: <c>q = g = p</c> did not compile, and <c>(g = p) != 0</c> was true of a null pointer.</summary>
    [Theory]
    [InlineData("p = g = p;", "p = (int*)(g = (nint)(p));")]
    [InlineData("n = *(g = p);", "n = *(int*)(g = (nint)(p));")]
    [InlineData("n = (g = p)[1];", "n = ((int*)(g = (nint)(p)))[1];")]
    [InlineData("while ((g = p)) n++;", "while ((int*)(g = (nint)(p)) != null)")]
    [InlineData("return !(g = p);", "return ((int*)(g = (nint)(p)) != null ? 0 : 1);")]
    [InlineData("p = g += k;", "p = (int*)(g = (nint)((int*)g + (int)k));")]
    [InlineData("p = ++g;", "p = (int*)(g = (nint)((int*)g + 1));")]
    [InlineData("p = g++;", "p = (int*)(g = (nint)((int*)g + 1)) - 1;")]
    // Nothing reads the value of a statement, which takes no cast in C#.
    [InlineData("g = p;", " g = (nint)(p);")]
    [InlineData("g += n;", " g = (nint)((int*)g + n);")]
    [InlineData("g++;", " g = (nint)((int*)g + 1);")]
    [InlineData("for (g = p; n; g += n) { }", "for (g = (nint)(p); n != 0; g = (nint)((int*)g + n))")]
    public void the_value_of_an_assignment_is_the_pointer(string statement, string expected) => Emit($$"""
        enum e { ONE = 1 }; static int *g; static int **seen = &g;
        int f(int *p, int n, enum e k) { {{statement}} return 0; }
        int main(void) { int x = 0; return f(&x, 1, ONE) + (seen != 0); }
        """).ShouldContain(expected);

    /// <summary>C# steps a pointer by no enum.</summary>
    [Fact]
    public void a_pointer_steps_by_an_enum()
    {
        var emitted = Emit("enum e { ONE = 1 }; int f(int *p, enum e k) { p += k; p -= ONE; return *(p + k); } int main(void) { int a[3] = { 0 }; return f(a, ONE); }");
        emitted.ShouldContain("p += (int)k;");
        emitted.ShouldContain("p -= (int)e.ONE;");
    }
}
