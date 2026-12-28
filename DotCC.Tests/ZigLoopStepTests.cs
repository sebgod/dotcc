#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The continue expression of a <c>while</c> is a statement like any other: it stores to nothing that is constant (GH #414), and
/// may take statements of its own, as the condition may. That each runs once a turn, where a <c>continue</c> leads to, is the
/// job of the programs <c>loop_*</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigLoopStepTests
{
    /// <summary>The emitted C# of a function's body with every run of whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigstep-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const E = enum { a, b };
            const S = struct { e: E = .a, n: u8 = 0 };
            const Limits = struct { const top: u8 = 9; };
            const table = [_]u8{ 1, 2, 3 };
            extern fn next() ?u8;
            extern fn note(v: u8) void;
            export fn f(p: u8, to: *const S, at: *S) void {
                var n: u8 = 0;
                const x: E = .a;
                const s: S = .{};
                var v: S = .{};
                _ = .{ p, to, at, x, s, &v, Limits.top, &table };
                {{body}}
            }
            pub fn main() u8 { return 0; }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("x = .b", "'x'")]
    [InlineData("s.e = .b", "")]
    [InlineData("s.n += 1", "")]
    [InlineData("s.n +|= 1", "")]
    [InlineData("p += 1", "'p'")]
    [InlineData("to.n = 1", "")]
    [InlineData("to.*.n -%= 1", "")]
    [InlineData("Limits.top = 1", "")]
    [InlineData("table[n] = 1", "")]
    [InlineData("{ n += 1; s.e = .b; }", "")]
    public void A_constant_is_not_stored_to(string step, string name)
    {
        var clause = $"({step})";
        foreach (var loop in new[]
        {
            $"while (n < 9) : {clause} n += 1;",
            $"while (n < 9) : {clause} {{ n += 1; }} else n = 0;",
            $"while (next()) |w| : {clause} n = w;",
            $"const r: u8 = while (n < 9) : {clause} {{ n += 1; }} else 0; _ = r;",
        })
        {
            Should.Throw<CompileException>(() => EmitZig(loop), loop).Message.ShouldContain("cannot assign to constant" + (name == "" ? "" : " " + name));
        }
    }

    [Theory]
    [InlineData("while (n < 9) : (n += 1) note(n);", "for (; n < 9; n += (byte)(1)) note(n);")]
    [InlineData("while (n < 9) : ({ n += 1; at.n = n; }) note(n);", "for (; n < 9; n += (byte)(1), at->n = n) note(n);")]
    [InlineData("while (n < 9) : (note(n)) n += 1;", "for (; n < 9; note(n)) n += (byte)(1);")]
    [InlineData("while (n < 9) : ({}) n += 1;", "for (; n < 9; ) n += (byte)(1);")]
    public void Stores_and_calls_are_the_update_clause_of_the_loop(string loop, string emitted) => EmitZig(loop).ShouldContain(emitted);

    [Fact]
    public void Any_other_step_stands_ahead_of_every_turn_but_the_first()
        => EmitZig("while (n < 9) : (if (n == p) break) { n += 1; if (n == 3) continue; note(n); }")
            .ShouldMatch(@"for \(CBool (__next\d+) = false; ; \1 = true\) \{ if \(Cond\.B\(\1\)\) \{ if \(n == p\) break; \} if \(!\(n < 9\)\) break; \{ n \+= ");

    [Fact]
    public void What_a_condition_needs_is_evaluated_every_turn()
        => EmitZig("while ((next() orelse return) < 9) n += 1;")
            .ShouldMatch(@"while \(true\) \{ byte\? (__\w+) = next\(\); if \(!Cond\.B\(\1\.HasValue\)\) \{ return; \} byte (__\w+) = \1\.Value; if \(!\(\2 < 9\)\) break; n \+= ");

    [Fact]
    public void A_break_in_the_step_skips_the_else()
        => EmitZig("while (n < 9) : (if (n == p) break) { n += 1; } else note(1);").ShouldMatch(@"if \(Cond\.B\(__natural\d+\)\) note\(1\);");

    [Fact]
    public void A_step_that_would_lead_to_itself_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig("while (n < 9) : ({ switch (n) { 3 => continue, else => {} } }) n += 1;"))
            .Message.ShouldContain("a `continue` in the continue expression of its own loop");

    [Fact]
    public void A_comptime_variable_does_not_step_a_loop_of_the_running_program()
        => Should.Throw<CompileException>(() => EmitZig("comptime var i: u8 = 0; while (n < 9) : (i += 1) n += 1;"))
            .Message.ShouldContain("store to comptime variable depends on runtime condition");
}
