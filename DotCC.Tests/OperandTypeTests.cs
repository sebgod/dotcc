#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Operands of two kinds at one operator (GH #672), and how C# is made to take them too. The rows are examples out of a table of every
/// operator over 66 kinds of operands, in which dotcc and gcc 15 agree. End to end in the fixtures <c>operand-kinds/</c>, <c>operand-kinds-gnu/</c> and <c>int128-counts/</c>.
/// </summary>
[Collection("Console")]
public sealed class OperandTypeTests
{
    /// <summary>The C# for <paramref name="program"/>, and what compiling it writes to stderr.</summary>
    private static (string Emitted, string Warnings) Compile(string program)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-operands-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, program);
        var (prior, stderr) = (Console.Error, new StringWriter());
        Console.SetError(stderr);
        try { return (Compiler.EmitCSharp([path], emit: EmitMode.Translation, dialect: CDialect.Parse("c17")), stderr.ToString()); }
        finally
        {
            Console.SetError(prior);
            File.Delete(path);
        }
    }

    /// <summary>A function with <paramref name="statement"/> in it, and an operand of every kind.</summary>
    private static string Function(string statement) => $$"""
        struct s { int a; int bits : 5; struct { int in; }; }; union u { int i; float f; }; struct o { int a; }; struct inc; enum e { E0, E1 };
        int fn(int x); void vf(void); struct s fs(void);
        void t(int i, unsigned k, char c, double d, float f, _Bool b, enum e e, double _Complex z, int *p, const int *cp, char *q, void *v, const void *w,
               struct s *ps, struct s **pps, struct inc *px, int (*pr)[3], int (*pf)(int), enum e *pe) {
            struct s st = { 0 }; union u un = { 0 }; struct o ot = { 0 }; int a[4] = { 0 };
            {{statement}}
        }
        int main(void) { return 0; }
        """;

    [Theory]
    [InlineData("i = p == 1;")]
    [InlineData("i = 1 != p;")]
    [InlineData("i = p < e;")]
    [InlineData("i = b >= pf;")]
    [InlineData("i = a <= i;")]
    public void A_pointer_beside_an_integer_is_worth_a_warning(string statement)
        => Compile(Function(statement)).Warnings.ShouldContain("comparison between pointer and integer");

    // ---- what C# is given -------------------------------------------------

    [Theory]
    [InlineData("if (fn) i = 1;", "if (true)")]
    [InlineData("i = !&fn;", "i = (true ? 0 : 1);")]
    [InlineData("i = fn && i;", "(true && i != 0)")]
    [InlineData("i = p == 1;", "(p == (int*)1)")]
    [InlineData("i = p != e;", "(p != (int*)(int)e)")]
    [InlineData("i = b < p;", "((int*)(int)b < p)")]
    [InlineData("i = (void *)0 <= (void *)0;", "((void*)null <= null)")]
    [InlineData("v = (void *)e;", "v = (void*)(int)e;")]
    [InlineData("v = (void *)(i > 2);", "v = (void*)(int)((CBool)(i > 2));")]
    [InlineData("e = (enum e)v;", "e = (e)(int)v;")]
    [InlineData("i = pe - p;", "(pe - (e*)p)")]
    [InlineData("p = i ? p : pe;", "p = (i != 0 ? p : (int*)pe);")]
    [InlineData("w = i ? w : fn;", "w = (i != 0 ? w : (void*)(delegate*<int, int>)&fn);")]
    [InlineData("v = i ? fn : v;", "v = (i != 0 ? (void*)(delegate*<int, int>)&fn : v);")]
    [InlineData("z = i ? z : 3;", "z = (i != 0 ? z : (System.Numerics.Complex)3);")]
    [InlineData("z = i ? e : z;", "z = (i != 0 ? (System.Numerics.Complex)(double)e : z);")]
    [InlineData("z += e;", "z += (double)e;")]
    [InlineData("z = ~z;", "z = System.Numerics.Complex.Conjugate(z);")]
    [InlineData("un = (union u)f;", "un = new u { f = f };")]
    [InlineData("st = (struct s)st;", "st = st;")]
    public void A_conversion_that_CSharp_does_not_make_is_written_out(string statement, string emitted) => Compile(Function(statement)).Emitted.ShouldContain(emitted);

    [Theory]
    [InlineData("p += wide;", "p += (long)wide;")]
    [InlineData("p = wide + p;", "p = (long)wide + p;")]
    [InlineData("p = p - wide;", "p = p - (long)wide;")]
    [InlineData("i = p[wide] + wide[p];", "p[(long)wide] + p[(long)wide]")]
    [InlineData("p = (int *)wide;", "p = (int*)(long)wide;")]
    public void A_pointer_moves_by_a_128_bit_integer_as_by_a_long(string statement, string emitted)
        => Compile($"void t(int i, int *p, __int128 wide) {{ {statement} }}\nint main(void) {{ return 0; }}").Emitted.ShouldContain(emitted);
}
