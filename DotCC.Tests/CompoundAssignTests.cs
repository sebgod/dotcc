#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Emit pins for C's compound assignment (GH #385): <c>x op= y</c> computes in the common type of both operands and
/// converts the result to <c>x</c>'s type (C11 6.5.16.2p3), where C#'s operator converts <c>y</c> to <c>x</c>'s type first.
/// It stays C#'s operator where that is the same, and is written out as the plain assignment where it is not, with the
/// target still evaluated once. End-to-end in the <c>compound-assign-conversions/</c>, <c>volatile-compound-assign/</c> and
/// <c>atomic-compound-assign/</c> fixtures (gcc-oracle-validated).
/// </summary>
[Collection("Runtime")]
public sealed class CompoundAssignTests
{
    private static string Emit(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-compound-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, source + "\nint main(void) { return 0; }\n");
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    // Divided or multiplied in the target's type, each of these is another number.
    [InlineData("int x, long long y", "x /= y;", "x = (int)(x / y);")]
    [InlineData("int x, long long y", "x %= y;", "x = (int)(x % y);")]
    [InlineData("int x, unsigned y", "x /= y;", "x = (int)((uint)(x) / y);")]
    [InlineData("short x", "x %= 100000;", "x = (short)(x % 100000);")]
    [InlineData("int x, double y", "x *= y;", "x = (int)(x * y);")]
    [InlineData("int x, float y", "x += y;", "x = (int)(x + y);")]
    [InlineData("float x, double y", "x *= y;", "x = (float)(x * y);")]
    // C# takes no 128-bit integer beside a double without a cast (GH #441).
    [InlineData("__int128 x", "x *= 0.5;", "x = (System.Int128)((double)(x) * 0.5);")]
    // Nor a _Float128 into a narrower type (GH #442).
    [InlineData("float x, _Float128 y", "x *= y;", "x = (float)(x * y);")]
    [InlineData("int x, _Float128 y", "x += y;", "x = (int)(x + y);")]
    // A _Bool stores whether the result is 0, so its right operand is not converted to 0 or 1 first.
    [InlineData("_Bool x", "x &= 2;", "x = (CBool)((int)(x) & 2);")]
    public void One_that_csharp_would_compute_in_another_type_is_written_out(string parameters, string statement, string expected)
        => Emit($"void f({parameters}) {{ {statement} }}").ShouldContain(expected);

    [Theory]
    [InlineData("int x, int y", "x /= y;", "x /= y;")]
    [InlineData("double x, float y", "x *= y;", "x *= y;")]
    [InlineData("float x, int y", "x += y;", "x += y;")]
    // A _Float128 takes every type by itself.
    [InlineData("_Float128 x, unsigned long y", "x += y;", "x += y;")]
    [InlineData("unsigned long x, unsigned y", "x %= y;", "x %= y;")]
    // The low bits of a sum, a product or a mask do not depend on the high ones.
    [InlineData("int x, long long y", "x += y;", "x += (int)(y);")]
    [InlineData("unsigned char x, int y", "x &= y;", "x &= (byte)(y);")]
    // A positive constant that fits divides the same in either type.
    [InlineData("unsigned char x", "x /= 7;", "x /= (byte)(7);")]
    // The count of a shift takes no part in its type.
    [InlineData("int x, unsigned y", "x >>= y;", "x >>= (int)(y);")]
    public void One_that_csharp_computes_the_same_stays_its_operator(string parameters, string statement, string expected)
        => Emit($"void f({parameters}) {{ {statement} }}").ShouldContain(expected);

    [Fact]
    public void An_enum_target_is_written_out()
        => Emit("enum e { A = 1, B }; void f(enum e x) { x += 1; }").ShouldContain("x = (e)(");

    [Fact]
    public void A_target_with_a_side_effect_is_evaluated_once()
    {
        var emitted = Emit("""
            struct S { int b : 7; int a[3]; };
            struct S *get(void);
            int next(void);
            void f(int *p, long long y) { *p++ /= y; get()->b /= y; get()->a[next()] /= y; }
            """);
        emitted.ShouldContain("*(int*)Libc.EvalOnce(p++, out var __lv0) = (int)(*(int*)__lv0 / y);");
        // A bit-field has no address, but the struct it is in has.
        emitted.ShouldContain("((S*)Libc.EvalOnce(get(), out var __lv1))->b = (int)(((S*)__lv1)->b / y);");
        emitted.ShouldContain("*(int*)Libc.EvalOnce(&((int*)((byte*)get() + 4))[next()], out var __lv2) = (int)(*(int*)__lv2 / y);");
    }

    [Fact]
    public void A_target_without_one_is_named_twice()
    {
        var emitted = Emit("struct S { int a[3]; }; void f(struct S *q, int i, long long y) { q->a[i] /= y; }");
        emitted.ShouldContain("q->a[i] = (int)(q->a[i] / y);");
    }

    [Theory]
    [InlineData("volatile int x", "x /= 3LL;", "Volatile.Write(ref x, (int)(global::System.Threading.Volatile.Read(ref x) / 3L));")]
    [InlineData("volatile unsigned long x, int y", "x += y;", "Volatile.Read(ref x) + (ulong)(y));")]
    // ++ on a type narrower than int computes in int too (GH #389).
    [InlineData("volatile unsigned char x", "x++;", "Volatile.Write(ref x, (byte)(global::System.Threading.Volatile.Read(ref x) + 1));")]
    [InlineData("volatile unsigned char x", "--x;", "Volatile.Write(ref x, (byte)(global::System.Threading.Volatile.Read(ref x) - 1));")]
    public void A_volatile_target_is_read_and_written_once(string parameters, string statement, string expected)
        => Emit($"void f({parameters}) {{ {statement} }}").ShouldContain(expected);

    [Theory]
    [InlineData("x += 5LL;", "Atomic.AddFetch<int>(ref x, (int)(5L));")]
    [InlineData("x *= 3;", "Atomic.UpdateFetch<int, int>(ref x, 3, static (__old, __arg) => __old * __arg);")]
    [InlineData("x -= 0.5;", "Atomic.UpdateFetch<int, double>(ref x, 0.5, static (__old, __arg) => (int)(__old - __arg));")]
    [InlineData("x <<= 1;", "Atomic.UpdateFetch<int, int>(ref x, 1, static (__old, __arg) => __old << __arg);")]
    public void An_atomic_target_is_one_read_modify_write(string statement, string expected)
        => Emit($"_Atomic int x; void f(void) {{ {statement} }}").ShouldContain(expected);

    [Fact]
    public void UpdateFetch_returns_the_new_value()
    {
        int x = 7;
        DotCC.Libc.Atomic.UpdateFetch(ref x, 0.5, static (old, arg) => (int)(old * arg)).ShouldBe(3);
        x.ShouldBe(3);
    }
}
