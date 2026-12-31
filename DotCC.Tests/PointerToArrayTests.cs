#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for the address of an array, arithmetic on a pointer to an array and arrays of such
/// pointers on the C# target. An array lowers to its element pointer, so its address is that pointer,
/// whichever array it is (GH #468), and a step over one is a step over its flat elements (GH #469).
/// End to end in the <c>array-address/</c>, <c>vla-address/</c>, <c>array-pointer-arithmetic/</c> and
/// <c>array-of-array-pointers/</c> fixtures.
/// </summary>
[Collection("PointerToArray")]
public sealed class PointerToArrayTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ptrarr-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The emitted line, trimmed, that declares <paramref name="name"/>.</summary>
    private static string Line(string emitted, string name)
    {
        foreach (var line in emitted.Split('\n'))
        {
            if (line.Contains($" {name} = ", System.StringComparison.Ordinal)) { return line.Trim(); }
        }
        return $"no line declares {name}";
    }

    [Theory]
    [InlineData("&a")]
    [InlineData("&(a)")]
    public void address_of_a_local_array_is_the_array(string address)
    {
        var emitted = Emit($$"""
            int main(void) { int a[3] = { 1, 2, 3 }; int (*q)[3] = {{address}}; return (*q)[0]; }
            """);
        Line(emitted, "q").ShouldBe("int* q = a;");
    }

    [Fact]
    public void address_of_a_static_local_array_is_the_array()
    {
        var emitted = Emit("""
            int main(void) { static int a[3]; int (*q)[3] = &a; return (*q)[0]; }
            """);
        Line(emitted, "q").ShouldBe("int* q = a__s0;");
    }

    [Fact]
    public void address_of_a_parenthesized_global_and_row_is_the_array()
    {
        var emitted = Emit("""
            int g[3];
            int main(void) { int m[2][3] = { 0 }; int (*q)[3] = &(g); int (*r)[3] = &(m[1]); return (*q)[0] + (*r)[0]; }
            """);
        Line(emitted, "q").ShouldBe("int* q = g;");
        Line(emitted, "r").ShouldBe("int* r = m + 1 * 3;");
    }

    [Fact]
    public void address_of_an_array_member_is_the_member()
    {
        var emitted = Emit("""
            struct s { int a[3]; };
            int main(void) { struct s x = { { 1 } }; int (*p)[3] = &(x.a); return (*p)[0]; }
            """);
        Line(emitted, "p").ShouldBe("int* p = x.a;");
    }

    [Fact]
    public void address_of_a_string_literal_is_the_literal()
    {
        var emitted = Emit("""
            int main(void) { char (*s)[4] = &"abc"; return (*s)[0]; }
            """);
        Line(emitted, "s").ShouldBe("byte* s = Libc.L(\"abc\\0\"u8);");
    }

    [Fact]
    public void address_of_an_array_compound_literal_is_its_storage()
    {
        var emitted = Emit("""
            int main(void) { int (*p)[3] = &(int[]){ 1, 2, 3 }; return (*p)[0]; }
            """);
        Line(emitted, "p").ShouldBe("int* p = __cl0;");
    }

    [Fact]
    public void address_of_a_variable_length_array_is_the_array()
    {
        var emitted = Emit("""
            #include <string.h>
            int main(void) { int n = 3; int v[n]; int (*p)[] = &v; memset(&v, 0, n * sizeof(int)); return (*p)[0]; }
            """);
        Line(emitted, "p").ShouldBe("int* p = (int*)v;");
        emitted.ShouldNotContain("&v");
    }

    [Fact]
    public void address_of_an_array_parameter_stays_the_address_of_the_variable()
    {
        var emitted = Emit("""
            static int f(int a[3]) { int** p = &a; return (*p)[0]; }
            int main(void) { int a[3] = { 1, 2, 3 }; return f(a); }
            """);
        Line(emitted, "p").ShouldBe("int** p = &a;");
    }

    [Theory]
    [InlineData("int (*qs[2])[3] = { &a, &b };", "int** qs = stackalloc int*[]{ a, b };")]
    [InlineData("int (*qs[4])[3] = { &b };", "int** qs = stackalloc int*[]{ b, null, null, null };")]
    [InlineData("typedef int row3[3]; row3 *qs[2] = { &a, &b };", "int** qs = stackalloc int*[]{ a, b };")]
    [InlineData("int (*qs[2])[3] = { m, &m[1] };", "int** qs = stackalloc int*[]{ m, m + 1 * 3 };")]
    public void an_array_of_pointers_to_arrays_holds_element_pointers(string declaration, string line)
    {
        var emitted = Emit($$"""
            int main(void) { int a[3] = { 1 }, b[3] = { 2 }; int m[2][3] = { { 0 } }; {{declaration}} return (*qs[0])[0]; }
            """);
        Line(emitted, "qs").ShouldBe(line);
    }

    [Fact]
    public void a_two_dimensional_table_of_pointers_to_arrays_is_flat()
    {
        var emitted = Emit("""
            int main(void) { int a[3] = { 1 }; int (*t[2][2])[3] = { { &a } }; return (*t[0][0])[0]; }
            """);
        Line(emitted, "t").ShouldBe("int** t = stackalloc int*[]{ a, null, null, null };");
    }

    /// <summary>A function body over a 4x3 matrix <c>m</c>, a 2x2x3 one <c>c</c>, and pointers to their rows.</summary>
    private static string Rows(string statement) => Emit($$"""
        int main(void) {
            int m[4][3] = { { 0 } }; int c[2][2][3] = { { { 0 } } };
            int (*q)[3] = m; int (*r)[3] = m + 1; int (*d)[2][3] = c;
            int n = 2; unsigned u = 1; long l = 1;
            {{statement}}
            return (*q)[0] + (*r)[0] + (*d)[0][0] + n + u + l;
        }
        """);

    [Theory]
    [InlineData("q = r + n;", "q = r + n * 3;")]
    [InlineData("q = n + r;", "q = n * 3 + r;")]
    [InlineData("q = r - n;", "q = r - n * 3;")]
    [InlineData("q = r + (n + 1);", "q = r + (n + 1) * 3;")]
    [InlineData("q = r + u;", "q = r + u * 3;")]
    [InlineData("q = r - l;", "q = r - l * 3;")]
    [InlineData("n = (int)(q - r);", "n = (int)((q - r) / 3);")]
    [InlineData("q = m + n;", "q = m + n * 3;")]
    [InlineData("n = (int)(q - m);", "n = (int)((q - m) / 3);")]
    [InlineData("d = d + n;", "d = d + n * 6;")]
    [InlineData("d = c + 1;", "d = c + 1 * 6;")]
    [InlineData("n = (int)(d - c);", "n = (int)((d - c) / 6);")]
    [InlineData("q += n;", "q = q + n * 3;")]
    [InlineData("q -= n;", "q = q - n * 3;")]
    [InlineData("d += n;", "d = d + n * 6;")]
    [InlineData("q++;", "q = q + 1 * 3;")]
    [InlineData("++q;", "q = q + 1 * 3;")]
    [InlineData("q--;", "q = q - 1 * 3;")]
    [InlineData("--d;", "d = d - 1 * 6;")]
    [InlineData("r = q++;", "r = (q = q + 1 * 3) - 3;")]
    [InlineData("r = q--;", "r = (q = q - 1 * 3) + 3;")]
    [InlineData("r = --q;", "r = q = q - 1 * 3;")]
    [InlineData("for (q = m; q < m + 4; q++) n++;", "; q = q + 1 * 3)")]
    [InlineData("(q++, n++);", "q = q + 1 * 3;")]
    public void arithmetic_on_a_pointer_to_a_row_steps_by_rows(string statement, string expected)
        => Rows(statement).ShouldContain(expected);

    [Theory]
    [InlineData("int (**pq)[3] = &q; (*pq)++;", "*pq = *pq + 1 * 3;")]
    [InlineData("struct { int (*p)[3]; } x = { m }; x.p++;", "x.p = x.p + 1 * 3;")]
    [InlineData("int (*qs[2])[3] = { m, m }; qs[1]++;", "qs[1] = qs[1] + 1 * 3;")]
    [InlineData("int (*qs[2])[3] = { m, m }; int (**pp)[3] = qs + 1;", "pp = qs + 1;")]
    [InlineData("int (* volatile v)[3] = m; v++;", "(ref *(nint*)&v, (nint)((int*)global::System.Threading.Volatile.Read(ref *(nint*)&v) + 1 * 3));")]
    public void a_row_pointer_is_stepped_wherever_it_is_stored(string statement, string expected)
        => Rows(statement).ShouldContain(expected);

    [Fact]
    public void a_stepped_lvalue_with_a_side_effect_is_evaluated_once()
    {
        var emitted = Emit("""
            static int (**next(void))[3] { static int (*p)[3]; return &p; }
            int main(void) { (*next())++; return 0; }
            """);
        emitted.ShouldContain("*(int**)Libc.EvalOnce(next(), out var __lv0) = *(int**)__lv0 + 1 * 3;");
    }

    [Fact]
    public void a_row_pointer_stored_as_nint_is_cast_back_before_it_is_stepped()
    {
        var emitted = Emit("""
            static int (*gp)[3]; static int (*g2)[3];
            int main(void) { int (**pp)[3] = &gp; g2 = gp++; ++gp; gp += 1; (*pp)--; return 0; }
            """);
        emitted.ShouldContain("g2 = (int*)(gp = (nint)((int*)gp + 1 * 3)) - 3;");
        emitted.ShouldContain("gp = (nint)((int*)gp + 1 * 3);");
        emitted.ShouldContain("*pp = *pp - 1 * 3;");
    }

    [Fact]
    public void a_plain_pointer_stored_as_nint_is_stepped_by_assignment()
    {
        var emitted = Emit("""
            static int *ip;
            int main(void) { int **q = &ip; ip++; return q != 0; }
            """);
        emitted.ShouldContain("ip = (nint)((int*)ip + 1);");
    }

    [Fact]
    public void a_plain_pointer_prints_as_before()
    {
        var emitted = Emit("""
            int main(void) { int a[4] = { 0 }; int *p = a; p++; p += 2; p = p + 1; return (int)(p - a); }
            """);
        emitted.ShouldContain("p++;");
        emitted.ShouldContain("p += 2;");
        emitted.ShouldContain("p = p + 1;");
        emitted.ShouldContain("(int)(p - a)");
    }

    [Theory]
    [InlineData("p++;")]
    [InlineData("--p;")]
    [InlineData("p += 1;")]
    [InlineData("p -= n;")]
    [InlineData("p = p + 1;")]
    [InlineData("p = 1 + p;")]
    [InlineData("p = p - 1;")]
    [InlineData("n = (int)(p - p);")]
    [InlineData("n = p[1][0];")]
    [InlineData("n = p[n][0];")]
    [InlineData("n = (&v + 1) != 0;")]
    public void arithmetic_on_a_pointer_to_an_array_of_unknown_extent_is_an_error(string statement)
    {
        var message = Should.Throw<CompileException>(() => Emit($$"""
            int main(void) { int n = 3; int v[n]; int (*p)[] = &v; {{statement}} return n; }
            """)).Message;
        message.ShouldContain("arithmetic on a pointer to an array of unknown extent");
    }

    [Fact]
    public void the_first_element_of_a_pointer_to_an_array_of_unknown_extent_is_no_step()
        => Emit("""
            int main(void) { int a[3] = { 1 }; int (*p)[] = &a; return p[0][0] + (*p)[1]; }
            """).ShouldContain("p[1]");

    /// <summary>A comptime slice of rows starts <c>lo</c> rows in, which the back end scales once, as a run-time one's
    /// (GH #469).</summary>
    [Fact]
    public void a_zig_slice_of_rows_is_scaled_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ptrarr-{System.Guid.NewGuid():N}.zig");
        File.WriteAllText(path, """
            const cg = [_][3]u8{ .{ 1, 2, 3 }, .{ 4, 5, 6 }, .{ 7, 8, 9 }, .{ 0, 0, 1 } };
            pub fn main() u8 {
                var g = cg;
                var lo: usize = 0;
                lo += 2;
                const tail = g[lo..];
                const c = comptime cg[1..3];
                return tail[0][0] + c[0][0];
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { path });
            emitted.ShouldContain("g + lo * 3");
            emitted.ShouldContain("cg + 1L * 3");
            emitted.ShouldNotContain("cg + 9L");
        }
        finally { File.Delete(path); }
    }
}
