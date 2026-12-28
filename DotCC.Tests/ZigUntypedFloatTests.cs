#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// An untyped number beside a float takes that float's type, as zig's <c>comptime_float</c> and <c>comptime_int</c> do: beside an
/// <c>f32</c> it is the <c>f32</c> nearest to it. C computes in <c>double</c> there, so <c>x == 0.1</c> was false of an <c>f32</c>
/// that holds 0.1, and <c>x * 0.1</c> was rounded twice. That the values are right is the job of the program
/// <c>place_float_beside_a_number</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigUntypedFloatTests
{
    private static string EmitZig(string main)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigfloat-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $"pub fn main() void {{ var k: u8 = 1; _ = &k; const x: f32 = @floatFromInt(k); _ = &x;\n{main}\n}}\n");
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("const y: f32 = x * 0.1; _ = y;", "float y = x * 0.1F;")]
    [InlineData("const y = 0.3 < -x; _ = y;", "0.3F < -x")]
    [InlineData("const y = (x + 0.7) / 0.3; _ = y;", "float y = (x + 0.7F) / 0.3F;")]
    // a constant that stands for one, by itself or in a container, and what is computed of such
    [InlineData("const tenth = 0.1; const y = x / tenth; _ = y;", "float y = x / 0.1F;")]
    [InlineData("const L = struct { const tenth = 0.1; }; const y = x * L.tenth; _ = y;", "float y = x * 0.1F;")]
    [InlineData("const y = x * (0.1 + 0.2); _ = y;", "float y = x * (float)(0.1 + 0.2);")]
    [InlineData("const y = x * @sqrt(2.0); _ = y;", "float y = x * (float)System.Math.Sqrt(2.0);")]
    [InlineData("const y = @max(x, 0.1); _ = y;", "float y = ZigMath.Max(x, 0.1F);")]
    [InlineData("const y = if (k == 1) x else -0.1; _ = y;", "float y = ")]
    // in a part of a constant without a type, settled at compile time, or given to an `anytype`
    [InlineData("const cfg = .{ .scale = 0.7, .n = 3 }; const y = x * cfg.scale; _ = y;", "float y = x * (float)cfg.scale;")]
    [InlineData("const t = .{ 0.7, 3 }; const y = x * t[0]; _ = y;", "float y = x * (float)t.Item1;")]
    [InlineData("const c = comptime 0.1 * 7.0; const y = x * c; _ = y;", "float y = x * ")]
    [InlineData("const s = struct { fn f(v: f32, m: anytype) f32 { return v * m; } }.f; const y = s(x, 0.7) + s(x, -0.1); _ = y;", "return v * 0.7F;")]
    [InlineData("const s = struct { fn f(v: f32, m: anytype) f32 { return v * m; } }.f; const y = s(x, 0.7) + s(x, -0.1); _ = y;", "return v * -0.1F;")]
    // an integer that C# has no conversion for
    [InlineData("const d: f64 = 1; const y = d == 1 << 53; _ = y;", "d == (double)")]
    public void An_untyped_number_takes_the_type_of_the_float_beside_it(string main, string expected)
        => EmitZig(main).ShouldContain(expected);

    [Theory]
    [InlineData("const y = x * @as(f64, 0.1); _ = y;", "double y = x * ")]
    [InlineData("const t: f64 = 0.1; const y = x * t; _ = y;", "double y = x * ")]
    [InlineData("const L = struct { const tenth: f64 = 0.1; }; const y = x * L.tenth; _ = y;", "double y = x * ")]
    [InlineData("const y = 0.1 + 0.2; _ = y;", "double y = 0.1 + 0.2;")]
    [InlineData("const C = struct { wide: f64 }; const c: C = .{ .wide = 0.7 }; const y = x * c.wide; _ = y;", "double y = x * c.wide;")]
    [InlineData("const t: struct { f64, u8 } = .{ 0.7, 3 }; const y = x * t[0]; _ = y;", "double y = x * t.Item1;")]
    [InlineData("const s = struct { fn f(v: f32, m: anytype) f64 { return v * m; } }.f; const y = s(x, @as(f64, 0.7)); _ = y;", "return v * m;")]
    public void A_float_with_a_type_of_its_own_keeps_it(string main, string expected)
        => EmitZig(main).ShouldContain(expected);

    [Theory]
    [InlineData("const n: u8 = @floor(x); _ = n;", "byte n = (byte)System.MathF.Floor(x);")]
    [InlineData("const n: ?i32 = @round(x * 0.1); _ = n;", "(int)ZigMath.RoundAway(x * 0.1F)")]
    [InlineData("const y: f32 = @floor(x); _ = y;", "float y = System.MathF.Floor(x);")]
    public void A_builtin_that_rounds_gives_the_integer_that_is_wanted(string main, string expected)   // zig 0.16 takes an @intFromFloat
        => EmitZig(main).ShouldContain(expected);
}
