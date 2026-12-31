#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The qualifiers of an array are those of its elements (C11 6.7.3p9): <c>const row r;</c> with <c>row</c> an array type, and an
/// array in a <c>const</c> or <c>volatile</c> struct, have <c>const</c> or <c>volatile</c> elements.
/// </summary>
[Collection("ArrayQualifiers")]
public sealed class ArrayQualifierTests
{
    private const string Types = "typedef int row[3]; typedef row grid[2]; struct s { int arr[3]; char t[4]; int m[2][2]; int *p[2]; const int k[2]; };\n";

    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-arrayquals-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, Types + body + "\nint main(void) { return 0; }\n");
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Translation, dialect: CDialect.Parse("c17")); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("const row r = { 0 }; r[0] = 1;", "assignment")]
    [InlineData("row const r = { 0 }; r[0] = 1;", "assignment")]
    [InlineData("static const row r; r[2]++;", "increment")]
    [InlineData("const grid g = { 0 }; g[1][2] = 1;", "assignment")]
    [InlineData("const row g[2] = { 0 }; *g[1] = 1;", "assignment")]
    [InlineData("fixed[0]--;", "decrement")]
    [InlineData("q->arr[0] = 1;", "assignment")]
    [InlineData("*q->arr = 1;", "assignment")]
    [InlineData("(*q).t[1] = 'x';", "assignment")]
    [InlineData("q->m[1][0] += 2;", "assignment")]
    [InlineData("q->p[0] = 0;", "assignment")]
    [InlineData("o->k[1] = 1;", "assignment")]
    public void An_element_of_a_const_array_is_read_only(string statement, string store) =>
        Should.Throw<CompileException>(() => Emit("const row fixed; void f(const struct s *q, struct s *o) { " + statement + " }"))
            .Message.ShouldContain($"{store} of read-only location");

    [Theory]
    [InlineData("*q->p[0] = 1; o->arr[1] = 1; o->m[1][1]++; row r; r[0] = 1; const row *rows = 0; rows++;")]
    [InlineData("_Static_assert(_Generic(&fixed[0], const int *: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(q->arr, const int *: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(&q->t, const char (*)[4]: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(v->m[1], volatile int *: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(q->p[0], int *: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(&q->p[0], int *const *: 1, default: 0), \"\");")]
    [InlineData("_Static_assert(_Generic(o->arr, int *: 1, default: 0), \"\");")]
    public void The_rest_keeps_its_type(string statement) =>
        Emit("const row fixed; void f(const struct s *q, volatile struct s *v, struct s *o) { " + statement + " }");

    /// <summary>An element of a volatile array is read and written as a volatile object, and the array itself is not.</summary>
    [Fact]
    public void An_element_of_a_volatile_array_is_volatile()
    {
        var emitted = Emit("volatile row live; int f(volatile struct s *v, int *x) { live[1] = 2; v->arr[2] = 3; v->p[1] = x; int *volatile *all = v->p; return v->arr[1] + live[0] + (all == 0); }");
        emitted.ShouldContain("Volatile.Write(ref live[1], 2)");
        emitted.ShouldContain("Volatile.Write(ref v->arr[2], 3)");
        emitted.ShouldContain("Volatile.Read(ref v->arr[1])");
        emitted.ShouldContain("Volatile.Read(ref live[0])");
        emitted.ShouldNotContain("VolatileLoad");
    }
}
