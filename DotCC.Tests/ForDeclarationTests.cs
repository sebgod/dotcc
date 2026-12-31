#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #463: the first clause of a C <c>for</c> may declare arrays, and variables of different types. A C# <c>for</c> holds
/// one declaration of one type, so any other goes ahead of the loop, in a block that keeps its names the loop's (C11
/// 6.8.5p3). End-to-end in <c>for-declarations/</c> (gcc-matched).
/// </summary>
[Collection("ForDeclaration")]
public sealed class ForDeclarationTests
{
    private static string Emit(string statements)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-fordecl-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            int use(int *p) { return p[0]; }
            void f(int n) { {{statements}} }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("for (int b[2] = { 1, 2 }, i = 0; i < n; i++) use(b);",
        @"\{\s*int\* b = stackalloc int\[\]\{ 1, 2 \};\s*int i = 0;\s*for \(; i < n; i\+\+\)")]
    [InlineData("for (char *s = 0, c = 1; s; s++) n += c;",
        @"\{\s*byte\* s = null;\s*byte c = 1;\s*for \(; s != null; s\+\+\)")]
    // One statement, so it can be the body of another.
    [InlineData("if (n) for (int i = 0, *p = &i; i < n; i++) use(p);",
        @"if \(n != 0\)\s*\{\s*int i = 0;\s*int\* p = &i;\s*for \(; i < n; i\+\+\)")]
    // The array is reached again on every pass of the outer loop (GH #455).
    [InlineData("while (n--) for (int b[2] = { n }, i = 0; i < 2; i++) use(b);",
        @"\{\s*int\* b = Libc\.FillArray<int>\(__arr0, 2, \[n\]\);\s*int i = 0;\s*for \(; i < 2; i\+\+\)")]
    public void A_clause_that_CSharp_cannot_hold_goes_ahead_of_the_loop(string statement, string expected)
        => Emit(statement).ShouldMatch(expected);

    [Theory]
    [InlineData("for (int i = 0, j = n; i < j; i++) n--;", "for (int i = 0, j = n; i < j; i++)")]
    [InlineData("for (int *p = &n, *q = p; n; n--) use(q);", "for (int* p = &n, q = p; n != 0; n--)")]
    [InlineData("for (static int i = 0; i < n; i++) use(&n);", "for (; i__s0 < n; i__s0++)")]
    public void A_clause_of_one_type_stays_in_the_loop(string statement, string expected)
        => Emit(statement).ShouldContain(expected);

    /// <summary>C takes any expression as the first and the third clause, and C# assignments, steps and calls (GH #655).
    /// End-to-end in <c>for-clauses/</c> (gcc-matched).</summary>
    [Theory]
    // What has no effect is left out.
    [InlineData("int i; for (n, i = 0; i < 3; n, i++) ;", "for (i = 0; i < 3; i++)")]
    [InlineData("int i = 0; for (i; i < 3; i, (void)0) i++;", "for (; i < 3; )")]
    // A comma in parentheses is one more list.
    [InlineData("int i, j; for ((i = 0, j = 9); i < j; (i++, j--)) ;", "for (i = 0, j = 9; i < j; i++, j--)")]
    [InlineData("int i, j; for (i = 0; i < 3; i++, (void)(j = i, n)) ;", "for (i = 0; i < 3; i++, j = i)")]
    // Any other value goes into a discard.
    [InlineData("int a[3] = { 1, 2 }, *p; for (p = a; *p; *p++) ;", "for (p = a; *p != 0; _ = *p++)")]
    [InlineData("for (use(&n) + 1; n; n ? use(&n) : 1) ;", "for (_ = use(&n) + 1; n != 0; _ = (n != 0 ? use(&n) : 1))")]
    [InlineData("for (use(&n); n; (long)use(&n)) ;", "for (use(&n); n != 0; _ = (long)use(&n))")]
    public void A_clause_whose_value_nobody_reads_is_a_list_of_effects(string statement, string expected)
        => Emit(statement).ShouldContain(expected);

    /// <summary>A choice between calls that return nothing is an <c>if</c> as a statement, and has a <c>Unit</c> for its value
    /// where only an expression can stand.</summary>
    [Fact]
    public void A_clause_that_chooses_between_calls_without_a_value_is_an_expression()
        => Emit("void g(int); for (; n; n ? g(1) : (void)0) ;").ShouldMatch(@"for \(; n != 0; _ = \(n != 0 \? .*g\(__a0\).* : Unit\.Of\(0\)\)\)");
}
