#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pins that a jump after a <c>defer</c> is found (GH #407): the statements after a <c>defer</c> are the body of its guard,
/// and every walk that asks where a loop's <c>break</c> or <c>continue</c> goes has to enter it. End-to-end in the
/// <c>jumps_after_a_defer</c> zig-oracle program.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigDeferJumpTests
{
    private const string Prelude = "var log: u32 = 0;\nfn note() void { log += 1; }\n";

    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigdefer-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Prelude + body + "\npub fn main() u8 { return 0; }\n");
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_break_after_a_defer_skips_the_loops_else()
    {
        // The else is guarded by a flag that only the condition's own exit sets.
        var emitted = EmitZig("""
            export fn f(n: u32) void {
                var i: u32 = 0;
                while (i < 5) : (i += 1) { defer note(); if (i == n) break; } else { log += 1000; }
            }
            """);
        emitted.ShouldContain("if (Cond.B(__natural");
    }

    [Fact]
    public void A_break_after_a_defer_leaves_an_unrolled_loop()
    {
        var emitted = EmitZig("export fn f(n: u32) void { inline for (0..3) |x| { defer note(); if (x == n) break; log += 10; } }");
        emitted.ShouldContain("goto __ifbrk");
    }

    [Fact]
    public void A_runtime_break_after_a_defer_in_an_inline_while_is_refused()
        => Should.Throw<CompileException>(() => EmitZig("""
            export fn f(n: u32) void {
                comptime var i = 0;
                inline while (i < 3) : (i += 1) { defer note(); if (i == n) break; }
            }
            """)).Message.ShouldContain("not comptime control flow");
}
