#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #445: <c>sizeof</c> of a variable-length array is the size its declaration computed, not a pointer's. The bound
/// runs once, where the array is declared (C11 6.7.6.2p5). End-to-end in <c>vla-sizeof/</c> (gcc-matched).
/// </summary>
[Collection("VlaSizeof")]
public sealed class VlaSizeofTests
{
    private static string Emit(string source, string includes = "")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-vlasizeof-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, includes + source);
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    /// <summary>The emitted <c>f(int n)</c>, up to its closing brace.</summary>
    private static string Emitted(string function, string includes = "")
    {
        var emitted = Emit(function + "\nint main(void) { return f(1); }\n", includes);
        var start = emitted.IndexOf("int f(int n)", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = emitted.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return emitted.Substring(start, end - start);
    }

    private static int Count(string method, string text) => Regex.Matches(method, Regex.Escape(text)).Count;

    [Fact]
    public void Sizeof_is_the_element_count_times_the_element_size()
    {
        var method = Emitted("""
            static int f(int n) {
                int a[n];
                n = 100;
                return (int)(sizeof a + sizeof (a));
            }
            """);
        method.ShouldContain("ulong __vla_a = ");
        method.ShouldContain("stackalloc int[(int)(__vla_a)]");
        Count(method, "__vla_a * ((ulong)(sizeof(int)))").ShouldBe(2, method);
    }

    [Theory]
    [InlineData("int a[g()];", "g()")]
    [InlineData("int a[n++];", "n++")]
    public void A_bound_with_a_side_effect_runs_once(string declaration, string bound)
    {
        var method = Emitted(
            "static int g(void) { return 3; }\nstatic int f(int n) { " + declaration + " return (int)sizeof a; }");
        Count(method, bound).ShouldBe(1, method);
    }

    [Fact]
    public void Nested_arrays_of_one_name_each_have_their_own_count()
    {
        var method = Emitted("""
            static int f(int n) {
                int r = 0;
                {
                    int a[n];
                    r += (int)sizeof a;
                    {
                        char a[n + 1];
                        r += (int)sizeof a;
                    }
                }
                return r;
            }
            """);
        Regex.Matches(method, @"ulong (__vla_a\w*) = ").Count.ShouldBe(2, method);
        Regex.Matches(method, @"ulong (__vla_a\w*) = ")[0].Groups[1].Value
            .ShouldNotBe(Regex.Matches(method, @"ulong (__vla_a\w*) = ")[1].Groups[1].Value);
    }

    [Fact]
    public void A_multi_declarator_line_declares_each_count_before_its_array()
    {
        var method = Emitted("""
            static int f(int n) {
                int i = 0, a[n], j = 1, b[n + 1];
                return (int)(sizeof a + sizeof b) + i + j;
            }
            """);
        method.IndexOf("__vla_a = ", StringComparison.Ordinal).ShouldBeLessThan(method.IndexOf("* a = stackalloc", StringComparison.Ordinal));
        method.IndexOf("__vla_b = ", StringComparison.Ordinal).ShouldBeLessThan(method.IndexOf("* b = stackalloc", StringComparison.Ordinal));
    }

    [Fact]
    public void A_for_clause_declares_the_array_ahead_of_the_loop()
    {
        var method = Emitted("""
            static int f(int n) {
                int r = 0;
                for (int a[n], i = 0; i < 2; i++) { r += (int)sizeof a; }
                return r;
            }
            """);
        method.IndexOf("stackalloc int", StringComparison.Ordinal).ShouldBeGreaterThan(0, method);
        method.IndexOf("stackalloc int", StringComparison.Ordinal).ShouldBeLessThan(method.IndexOf("for (", StringComparison.Ordinal), method);
        method.ShouldContain("int i = 0");
    }

    [Fact]
    public void An_array_in_a_loop_takes_its_count_each_time_round()
    {
        var method = Emitted("""
            static int f(int n) {
                int r = 0;
                for (int k = 1; k <= n; k++) {
                    int a[k];
                    r += (int)sizeof a;
                }
                return r;
            }
            """);
        method.IndexOf("for (", StringComparison.Ordinal).ShouldBeLessThan(method.IndexOf("ulong __vla_a = ", StringComparison.Ordinal), method);
    }

    [Fact]
    public void A_constant_bound_only_the_target_knows_has_no_hidden_count()
    {
        var method = Emitted("""
            static int f(int n) {
                char b[sizeof(jmp_buf)];
                return (int)sizeof b + n;
            }
            """, "#include <setjmp.h>\n");
        method.ShouldNotContain("__vla_");
        method.ShouldContain("sizeof(byte)");
    }

    [Fact]
    public void A_parameter_written_as_an_array_is_a_pointer()
    {
        // The bound names a file-scope variable: an earlier parameter is not in scope in a bound yet, which is
        // its own gap ("'n' undeclared"), with or without this feature.
        var emitted = Emit("""
            static int n = 4;
            static int g(int a[n]) { return (int)sizeof a; }
            int main(void) { int x[4]; return g(x); }
            """);
        emitted.ShouldContain("sizeof(int*)");
        emitted.ShouldNotContain("__vla_");
    }

    [Theory]
    [InlineData("typeof(a) b;")]
    [InlineData("return (int)sizeof(typeof((a)));")]
    public void Typeof_of_the_array_is_refused(string statement)
    {
        var error = Should.Throw<IrUnsupportedException>(() => Emitted(
            "static int f(int n) { int a[n]; " + statement + " return 0; }"));
        error.Message.ShouldContain("variable-length array 'a'");
    }

    [Theory]
    [InlineData("n")]
    [InlineData("sizeof(jmp_buf)")]
    public void An_element_that_is_itself_an_array_is_refused(string bound)
    {
        var error = Should.Throw<IrUnsupportedException>(() => Emitted(
            "typedef int Row[16];\nstatic int f(int n) { Row a[" + bound + "]; return (int)sizeof a; }",
            "#include <setjmp.h>\n"));
        error.Message.ShouldContain("multi-dimensional array with a non-constant dimension");
    }

    [Fact]
    public void Typeof_of_an_element_still_works()
    {
        var method = Emitted("""
            static int f(int n) {
                int a[n];
                typeof(a[0]) x = 1;
                typeof(&a[0]) p = a;
                p[0] = x;
                return p[0];
            }
            """);
        method.ShouldContain("int* p = a");
    }

    [Fact]
    public void A_malloc_of_the_arrays_size_is_not_made_a_fixed_buffer()
    {
        var method = Emitted("""
            static int f(int n) {
                int a[n];
                char *p = malloc(sizeof a);
                p[0] = 1;
                int r = p[0];
                free(p);
                return r;
            }
            """, "#include <stdlib.h>\n");
        method.ShouldContain("malloc(");
        method.ShouldNotContain("stackalloc byte");
    }

    [Fact]
    public void A_count_after_a_backward_goto_is_assigned_before_the_array_is_made()
    {
        var method = Emitted("""
            static int f(int n) {
            again:;
                if (n > 9) { n /= 2; goto again; }
                int a[n];
                return (int)sizeof a;
            }
            """);
        var assigned = Regex.Match(method, @"(?<!ulong )__vla_a = ");
        assigned.Success.ShouldBeTrue(method);
        assigned.Index.ShouldBeGreaterThan(method.IndexOf("goto again;", StringComparison.Ordinal), method);
        assigned.Index.ShouldBeLessThan(method.IndexOf("stackalloc int", StringComparison.Ordinal), method);
    }
}
