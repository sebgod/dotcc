#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins that a zig <c>for</c> evaluates its objects once, before the first iteration (GH #406): a bound, an index start or
/// a slice the body could change is read into a temp, and one it cannot (a constant, a <c>const</c>, a parameter) stays in
/// the loop's header. An array is copied when the body could store to it, and walked in place when it cannot (GH #432).
/// End-to-end in the <c>for_objects_evaluated_once</c> and <c>for_walks_array_value</c> zig-oracle programs.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigForOperandsOnceTests
{
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigfor-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body + "\npub fn main() u8 { return 0; }\n");
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_bound_the_body_can_change_is_read_once()
    {
        var cs = EmitZig("export fn f() usize { var n: usize = 3; var t: usize = 0; for (0..n) |i| { n = 1; t += i; } return t; }");
        cs.ShouldContain("ulong __hi = n;");
        cs.ShouldContain("for (ulong i = 0; i < __hi; i++)");
    }

    [Fact]
    public void A_call_as_a_bound_runs_once()
    {
        var cs = EmitZig("fn next() usize { return 3; }\nexport fn f() usize { var t: usize = 0; for (0..next()) |i| t += i; return t; }");
        cs.ShouldContain("ulong __hi = next();");
        cs.ShouldContain("for (ulong i = 0; i < __hi; i++)");
    }

    [Fact]
    public void An_index_start_and_a_slice_variable_are_read_once()
    {
        var cs = EmitZig("""
            export fn f(p: [*]const u8) usize {
                var s: []const u8 = p[0..4]; var st: usize = 5; var t: usize = 0;
                for (s, st..) |x, i| { s = s[0..1]; st = 100; t += x + i; }
                return t;
            }
            """);
        cs.ShouldContain("ulong __lo = st;");
        cs.ShouldContain("ConstSlice<byte> __s = s;");
        cs.ShouldContain("__i < __s.Len");
        cs.ShouldContain("ulong i = __lo + __i;");
    }

    [Fact]
    public void What_cannot_change_stays_in_the_header()
    {
        var cs = EmitZig("""
            fn f(s: []const u8, n: u8) usize {
                const m: usize = s.len; var t: usize = 0;
                for (0..n) |i| t += i;
                for (0..m) |j| t += j;
                for (s) |x| t += x;
                return t;
            }
            export fn g() usize { return f("ab", 3); }
            """);
        cs.ShouldContain("for (ulong i = 0; i < (ulong)n; i++)");
        cs.ShouldContain("for (ulong j = 0; j < m; j++)");
        cs.ShouldContain("__i < s.Len");
        cs.ShouldNotContain("__hi");
    }

    [Theory]
    [InlineData("var a = [_]u8{ 1, 2 }; for (a) |x| { a[1] = 9; t += x; }")]
    [InlineData("var a = [_]u8{ 1, 2 }; const p = &a; for (a) |x| { p[1] = 9; t += x; }")]
    [InlineData("var a = [_]u8{ 1, 2 }; for (a) |x| { poke(&a); t += x; }")]
    [InlineData("for (s.arr) |x| { s.arr[1] = 9; t += x; }")]
    [InlineData("for (s.rows) |row| { s.rows[1][0] = 9; t += row[0]; }")]
    [InlineData("const rows: [][2]u8 = &s.rows; for (rows) |row| { rows[0][0] = 9; t += row[0]; }")]
    [InlineData("var a = [_]u8{ 1, 2 }; inline for (a) |x| { a[1] = 9; t += x; }")]
    public void An_array_the_body_may_store_to_is_copied(string statements)
        => EmitWalk(statements).ShouldContain("__each");

    [Fact]
    public void A_copy_made_in_a_loop_takes_its_storage_once()
    {
        // A stackalloc in the loop would take more of the stack on every turn (GH #455).
        var cs = EmitWalk("var a = [_]u8{ 1, 2 }; while (t < 9) { for (a) |x| { a[1] = 9; t += x; } }");
        cs.ShouldMatch(@"f\(S\* s\)\s*\{\s*byte\* __arr0 = stackalloc byte\[2\];");
        cs.ShouldMatch(@"byte\* __each\d+ = __arr0;");
    }

    [Theory]
    [InlineData("var a = [_]u8{ 1, 2 }; a[0] = 3; for (a) |x| t += x;")]
    [InlineData("var a = [_]u8{ 1, 2 }; var b = [_]u8{ 0, 0 }; for (a, 0..) |x, i| { b[i] = x; if (x > 1) break; } a = b;")]
    [InlineData("const a = [_]u8{ 1, 2 }; for (a) |x| { poke(&s.arr); t += x; }")]
    [InlineData("for (s.arr) |x| t += x;")]
    [InlineData("for (s.rows) |row| { for (row) |x| t += x; }")]
    [InlineData("for (&s.arr) |x| { s.arr[1] = 9; t += x; }")]
    [InlineData("for (&s.arr) |*x| x.* = 9;")]
    public void An_array_the_body_only_reads_is_walked_in_place(string statements)
        => EmitWalk(statements).ShouldNotContain("__each");

    private static string EmitWalk(string statements) => EmitZig($$"""
        const S = struct { arr: [2]u8, rows: [2][2]u8 };
        fn poke(p: *[2]u8) void { p[0] = 7; }
        fn f(s: *S) usize { var t: usize = 0; {{statements}} return t; }
        export fn g() usize { var s = S{ .arr = .{ 1, 2 }, .rows = .{ .{ 1, 2 }, .{ 3, 4 } } }; return f(&s); }
        """);

    [Fact]
    public void A_capture_cannot_be_assigned()
        => Should.Throw<CompileException>(() => EmitWalk("for (s.arr) |x| { x = 1; t += x; }")).Message.ShouldContain("cannot assign to constant 'x'");
}
