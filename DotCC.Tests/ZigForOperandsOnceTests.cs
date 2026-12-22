#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins that a zig <c>for</c> evaluates its objects once, before the first iteration (GH #406): a bound, an index start or
/// a slice the body could change is read into a temp, and one it cannot (a constant, a <c>const</c>, a parameter) stays in
/// the loop's header. End-to-end in the <c>for_objects_evaluated_once</c> zig-oracle program.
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
}
