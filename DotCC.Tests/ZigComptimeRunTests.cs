#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// <c>comptime f()</c> of a function that gives nothing back (<c>void</c>, <c>!void</c>, GH #606) and of one that gives an error
/// union (GH #601): it is evaluated, and what is left of it in the program is its result. The interpreter gives what the program
/// would, or stops: a value it guessed would be a wrong one that nobody sees. The programs <c>comptime_*</c> run both.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigComptimeRunTests
{
    private const string Lead = """
        const std = @import("std");
        const S = struct { v: u8 = 1, l: [2]u8 = .{ 1, 2 } };
        var g: u8 = 1;
        fn need(ok: bool) !void {
            if (!ok) return error.Needed;
        }

        """;

    /// <summary>The emitted C# with every run of whitespace as one space, and only what the program itself is.</summary>
    private static string EmitZig(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigctr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Lead + source);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    /// <summary>What a function with <paramref name="body"/> gives when <c>comptime</c> calls it.</summary>
    private static string Evaluated(string body)
        => EmitZig($"fn f(k: u8) !u8 {{\n{body}\n}}\nfn all() !u8 {{\n    const r = try comptime f(1);\n    return r;\n}}\npub fn main() u8 {{\n    return all() catch 99;\n}}\n");

    [Theory]
    [InlineData("fn f() void { var n: u8 = 1; n += 1; if (n == 1) unreachable; }", "comptime f();")]
    [InlineData("fn f() !void { try need(1 + 1 == 2); }", "comptime f() catch return 5;")]
    [InlineData("fn f() !void { for (0..3) |i| try need(i < 3); }", "(comptime f()) catch return 5;")]
    public void A_call_that_finds_nothing_wrong_leaves_nothing_behind(string function, string call)
    {
        var main = EmitZig(function + "\npub fn main() u8 {\n    " + call + "\n    return 0;\n}\n");
        main.ShouldNotContain(" f();");
        main.ShouldNotContain("(f()");
    }

    [Fact]
    public void An_error_that_a_call_gives_is_one_of_the_program()
    {
        var cs = EmitZig("""
            fn f(n: u8) !u8 {
                if (n == 1) return error.One;
                return n;
            }
            pub fn main() u8 {
                const a = (comptime f(2)) catch 7;
                const b = (comptime f(1)) catch 7;
                return a + b;
            }
            """);
        cs.ShouldContain("byte a = ErrUnion.Catch<byte>(ErrUnion<byte>.Ok(2), 7);");
        cs.ShouldContain("byte b = ErrUnion.Catch<byte>(ErrUnion<byte>.Err(");
    }

    [Theory]
    [InlineData("return k + 1;", 2)]
    [InlineData("return if (k == 2) error.Two else 5;", 5)]
    // What an optional holds, an optional pointer, and the truth of both.
    [InlineData("var o: ?u8 = 250; o.? +%= 9; return o.?;", 3)]
    [InlineData("var s: ?S = .{}; const c = s.?; s.?.v = 5; s.?.l[k] = 6; return c.v + c.l[1] + s.?.v * 10 + s.?.l[1] * 10;", 113)]
    [InlineData("const p: ?*const S = &.{ .v = 8 }; return if (p) |x| x.v else 60;", 8)]
    [InlineData("const s: S = .{}; const p: ?*const S = &s; return if (p != null) 8 else 60;", 8)]
    [InlineData("var a = [_]u8{ 1, 2, 3 }; const p = &a[k]; const q = &a[0]; p.* = 9; return if (p == q or p != &a[1]) 60 else a[1];", 9)]
    // A NaN is not what it is.
    [InlineData("const z: f64 = 0; const n = z / z; return if (n == n or n < 1 or n >= 1) 60 else 8;", 8)]
    // What runs on the way out.
    [InlineData("var s: S = .{}; { defer s.v = 9; s.v = 3; } return s.v;", 9)]
    [InlineData("var s: S = .{}; defer s.v = 9; return s.v;", 1)]
    [InlineData("var n: u8 = 0; for (0..4) |i| { defer n += 10; if (i == 1) continue; if (i == 3) break; n += 1; } return n;", 42)]
    [InlineData("var n: u8 = 0; const r = blk: { errdefer n += 50; defer n += 1; break :blk n; }; return n + r;", 1)]
    // The payload of an optional and of an error union has its own type.
    [InlineData("const o: ?u8 = @truncate(@as(u16, 300) + k); return o.?;", 45)]
    // dotcc's own assertions, which stand in for those of zig's std.
    [InlineData("var n = k; n += 1; try std.testing.expect(n == 2); try std.testing.expectEqual(@as(u8, 2), n); return n;", 2)]
    [InlineData("var s: S = .{}; s.v += k; try std.testing.expectEqual(S{ .v = 2 }, s); try std.testing.expectEqualSlices(u8, &.{ 1, 2 }, &s.l); return 3;", 3)]
    [InlineData("try std.testing.expectEqualStrings(\"abc\", \"abcd\"[0 .. k + 2]); return 4;", 4)]
    [InlineData("const e: anyerror!u8 = if (k == 1) error.Low else k; try std.testing.expectError(error.Low, e); return 5;", 5)]
    public void A_call_gives_at_compile_time_what_it_gives_when_it_runs(string body, int value)
        => Evaluated(body.Contains('k') ? body : "_ = k; " + body).ShouldContain($"byte r = (byte){value};");

    /// <summary>A failed <c>expect</c> is an error like any other, one of the program's (GH #616). The other assertions would
    /// print, so zig refuses the program.</summary>
    [Fact]
    public void A_failed_expect_is_an_error()
        => EmitZig("fn f() !void { _ = &error.First; try std.testing.expect(false); }\npub fn main() u8 { (comptime f()) catch |e| return @intCast(@errorName(e).len); return 0; }\n")
            .ShouldSatisfyAllConditions(
                cs => cs.ShouldContain("ZigTesting.expect(false, 3)"),
                cs => cs.ShouldContain(".Err(3)"),
                cs => cs.ShouldContain("3 => new ConstSlice<byte>(Libc.L(\"TestUnexpectedResult\"u8), 20)"));

    [Theory]
    [InlineData("expect(k == 1)", "TestUnexpectedResult")]
    [InlineData("expectEqual(k, 1)", "TestExpectedEqual")]
    [InlineData("expectEqualStrings(\"a\", \"b\")", "TestExpectedEqual")]
    [InlineData("expectEqualSlices(u8, \"a\", \"b\")", "TestExpectedEqual")]
    [InlineData("expectError(error.Needed, need(k == 1))", "TestExpectedError", "TestUnexpectedError")]
    public void An_assertion_fails_with_the_error_of_zigs_own(string assertion, params string[] errors)
    {
        var cs = EmitZig($"fn f(k: u8) !void {{ try std.testing.{assertion}; }}\npub fn main() u8 {{ f(1) catch return 5; return 0; }}\n");
        foreach (var error in errors) { cs.ShouldContain($"L(\"{error}\"u8)"); }
    }

    [Theory]
    [InlineData("try std.testing.expectEqual(@as(u8, 2), k);", "expectEqual")]
    [InlineData("try std.testing.expectEqualStrings(\"abc\", \"abd\");", "expectEqualStrings")]
    [InlineData("try std.testing.expectEqualSlices(u8, &.{ 1, 2 }, &.{ 1, k });", "expectEqualSlices")]
    [InlineData("const e: anyerror!u8 = k; try std.testing.expectError(error.Low, e);", "expectError")]
    public void Another_assertion_that_fails_stops_the_compiler(string body, string assertion)
        => Should.Throw<Exception>(() => Evaluated((body.Contains('k') ? "" : "_ = k; ") + body + " return 1;")).Message
            .ShouldContain($"a 'std.testing.{assertion}' that does not hold");

    [Theory]
    // The bytes behind a pointer of another type.
    [InlineData("const w = [_]u32{ 0x01020304, k }; const p: [*]const u8 = @ptrCast(&w); return p[0];")]
    [InlineData("const b = [_]u8{ 1, 2, 3, k }; const p: *align(1) const u32 = @ptrCast(&b); return @truncate(p.*);")]
    [InlineData("var b = [_]u8{ 200, k }; const p: *i8 = @ptrCast(&b[0]); return if (p.* < 0) 1 else 2;")]
    // A null inside an optional that is there.
    [InlineData("const i: anyerror!?*const S = null; const o: ?anyerror!?*const S = i; return if (o == null) k else 2;")]
    // Which number a pointer points at.
    [InlineData("var x: u8 = k; const p = &x; p.* = 5; return x;")]
    // A variable of the running program.
    [InlineData("g = k; return 1;")]
    [InlineData("return g + k;")]
    public void What_the_interpreter_does_not_know_stops_it(string body)
        => Should.Throw<Exception>(() => Evaluated(body)).Message.ShouldContain("did not evaluate to a compile-time constant value");
}
