#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins where a loop's <c>else</c> stands: after the loop, not in it, so a <c>break</c> or <c>continue</c> in it is the
/// enclosing loop's (GH #436), and a labeled loop with one keeps its <c>continue :label</c> (GH #437). End-to-end in the
/// <c>loop_else_jumps</c> and <c>labeled_loop_else</c> zig-oracle programs. And that a loop that yields a value is an operand
/// like any other, without parentheses (GH #537).
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigLoopElseTests
{
    private const string Prelude = "extern fn next() ?u32;\nextern fn step() anyerror!u32;\nextern fn note(v: u32) void;\n";

    /// <summary>The emitted C# with every run of whitespace as one space, so that a pin can show the shape of a statement.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigelse-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Prelude + body + "\npub fn main() u8 { return 0; }\n");
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_else_of_a_capturing_while_follows_the_loop()
    {
        var emitted = EmitZig("export fn f() void { while (true) { while (next()) |v| { if (v == 9) break; note(v); } else { continue; } } }");
        emitted.ShouldMatch(@"else \{ (__natural\d+) = true; break; \} \} if \(Cond\.B\(\1\)\) \{ continue; \}");
    }

    [Fact]
    public void The_else_of_an_error_capture_reads_the_error_after_the_loop()
    {
        var emitted = EmitZig("export fn f() void { while (true) { while (step()) |v| { note(v); } else |e| { note(if (e == error.Stop) 1 else 2); break; } } }");
        emitted.ShouldMatch(@"if \(Cond\.B\(__cap\.IsErr\)\) \{ (__err\d+) = __cap\.Code; __natural\d+ = true; break; \}");
        // No `break` leaves the loop otherwise, so nothing guards the else.
        emitted.ShouldMatch(@"\} \} \{ ushort e = __err\d+; \{ note\(");
    }

    [Fact]
    public void A_break_under_a_switch_in_the_else_leaves_the_outer_loop()
    {
        var emitted = EmitZig("""
            export fn f(n: u32) void {
                while (true) {
                    var i: u32 = 0;
                    while (i < 3) : (i += 1) { note(i); } else { switch (n) { 1 => break, else => {} } }
                    note(100);
                }
            }
            """);
        // The label of the jump stands after the last statement of the outer loop's body.
        emitted.ShouldMatch(@"goto (__loop\d+_swbrk);.*note\(100[^)]*\); \} \1:");
    }

    [Theory]
    [InlineData("while (i < 4) : (i += 1) { while (true) { if (i == 2) continue :outer; } } else { note(1); }")]
    [InlineData("while (next()) |v| { while (true) { if (v == 2) continue :outer; } } else { note(1); }")]
    [InlineData("for (0..4) |v| { while (true) { if (v == 2) continue :outer; } } else { note(1); }")]
    // A `for` over what its body can change reads it first, so it is no bare loop either.
    [InlineData("for (s) |v| { s = s[1..]; while (true) { if (v == 2) continue :outer; } }")]
    public void A_labeled_loop_with_an_else_keeps_its_continue_label(string loop)
    {
        var emitted = EmitZig("export fn f(p: [*]const u8) void { var i: u32 = 0; _ = &i; var s: []const u8 = p[0..4]; _ = &s; outer: " + loop + " }");
        emitted.ShouldMatch(@"goto (__loop\d+_cont);.*\} \1: \{ \} \}");
    }

    [Fact]
    public void An_else_that_returns_ends_the_function_when_only_a_value_block_breaks()
    {
        // The value block's `break :blk` is a goto inside the body: it does not leave the loop, so the else is unguarded.
        EmitZig("export fn f() u32 { while (next()) |v| { const y = blk: { if (v == 3) break :blk v + 1; break :blk v; }; if (y == 4) return 40; } else return 7; }")
            .ShouldNotContain("if (Cond.B(__natural");
    }

    [Theory]
    [InlineData("note(for ([_]u32{ 4, 1 }) |x| { if (x == n) break x; } else 9);", "note(__lv0);")]
    [InlineData("note(while (k < 5) : (k += 1) { if (k == 3) break k; } else 9);", "note(__lv0);")]
    [InlineData("note(1 + for ([_]u32{ 4, 1 }) |x| { if (x == n) break x; } else 9);", "note((uint)(1) + __lv0);")]
    [InlineData("const S = struct { v: u32 }; const s = S{ .v = while (k < 5) : (k += 1) { if (k == 3) break k; } else 9 }; note(s.v);", "s = new f__S { v = __lv0 };")]
    public void A_loop_as_an_operand_runs_ahead_of_its_statement(string statement, string use)
    {
        var emitted = EmitZig("export fn f(n: u32) void { var k: u32 = n; _ = &k; " + statement + " }");
        emitted.ShouldContain("__lv0 = 9;");
        emitted.ShouldContain(use);
    }
}
