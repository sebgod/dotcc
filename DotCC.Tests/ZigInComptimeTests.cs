#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// zig's <c>@inComptime()</c> (GH #611): no in the program and yes in a function that <c>comptime</c> calls, as a condition and
/// as a value. A function that asks has a body for either, in which the answer settles what it settles in zig: an arm, a
/// constant, the size of an array. The program <c>comptime_asked</c> compares both bodies with zig.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigInComptimeTests
{
    /// <summary>The emitted C# with every run of whitespace as one space.</summary>
    private static string EmitZig(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigict-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    /// <summary>A program that calls the function <c>f</c>, with <paramref name="body"/>, when it runs and at compile time.</summary>
    private static string Both(string body, string before = "")
        => EmitZig($"{before}\nfn f() usize {{\n{body}\n}}\npub fn main() u8 {{\n    const run = f();\n    const at = comptime f();\n    return @intCast(run * 10 + at);\n}}\n");

    [Theory]
    [InlineData("const x = @inComptime(); return if (x) 11 else 12;", 11)]
    [InlineData("const x: bool = @inComptime(); return if (x) 11 else 12;", 11)]
    [InlineData("return @intFromBool(@inComptime());", 1)]
    [InlineData("return if (@inComptime()) 11 else 12;", 11)]
    [InlineData("return switch (@inComptime()) { true => 11, false => 12 };", 11)]
    [InlineData("const n = if (@inComptime()) 4 else 5; var a: [n]u8 = undefined; a[0] = 1; return a.len;", 4)]
    [InlineData("var n: usize = 0; while (n < 3 and !@inComptime()) n += 1; return n;", 0)]
    public void The_value_is_that_of_the_call(string body, int at)
        => Both(body).ShouldContain($"at = {at}UL;");

    /// <summary><c>comptime</c> takes everything to its right (GH #164), so each call there is told yes, and the calls
    /// before it are told no.</summary>
    [Theory]
    [InlineData("return comptime w() + w() * 10;", "return (byte)11;")]
    [InlineData("return w() + comptime w() + w();", "w() + 2")]
    [InlineData("return f(comptime w() + 0, w()) + f(0, comptime w() * w());", "f((byte)1, w()) + f(0, (byte)1)")]
    public void Comptime_takes_the_rest_of_the_expression(string body, string emitted)
        => EmitZig("fn w() u8 { return if (@inComptime()) 1 else 2; }\nfn f(a: u8, b: u8) u8 { return a * 10 + b; }\n"
                + $"pub fn main() u8 {{ {body} }}\n")
            .ShouldContain(emitted);

    [Fact]
    public void The_arm_for_the_other_answer_is_not_in_the_program()
    {
        var cs = Both("if (@inComptime()) return 111; return 222;");
        cs.ShouldContain("f() { return 222; }");
        cs.ShouldContain("at = 111UL;");
    }

    /// <summary>What <c>f</c> gives when it runs is settled while it is lowered by what another function gives, so it is another
    /// at compile time.</summary>
    [Fact]
    public void A_function_that_another_ones_answer_settles_has_two_bodies()
        => EmitZig("""
            fn asks() bool { return @inComptime(); }
            fn f(comptime T: type, k: T) T {
                if (asks() and k > 0) return 11;
                return 12;
            }
            pub fn main() u8 {
                const run = f(u8, 1);
                const at = comptime f(u8, 1);
                return run * 10 + at;
            }
            """).ShouldContain("at = (byte)11;");

    [Fact]
    public void Both_bodies_have_the_types_that_they_declare()
        => Both("const P = struct { x: usize, fn twice(p: @This()) usize { return if (@inComptime()) p.x * 2 else p.x * 3; } }; "
                + "const n = if (@inComptime()) 1 else 2; const p: P = .{ .x = n + 1 }; return p.twice();").ShouldContain("at = 4UL;");

    [Fact]
    public void The_argument_of_a_comptime_parameter_is_evaluated()
        => Both("return told(@inComptime());", "fn told(comptime b: bool) usize { return if (b) 111 else 222; }").ShouldContain("f() { return told__1(); }");

    [Theory]
    [InlineData("bool", "@inComptime()")]
    [InlineData("u8", "one()")]
    public void The_item_of_a_prong_is_evaluated(string type, string item)
        => EmitZig($"fn one() u8 {{ return if (@inComptime()) 1 else 2; }}\npub fn main() u8 {{ var x: {type} = undefined; _ = &x; return switch (x) {{ {item} => 7, else => one() }}; }}\n")
            .ShouldContain("1 => 7, _ => one() }");

    [Theory]
    [InlineData("const x = @inComptime();\npub fn main() void { _ = x; }")]
    [InlineData("const S = struct { b: bool = @inComptime() };\npub fn main() void { const s: S = .{}; _ = s; }")]
    [InlineData("pub fn main() void { comptime { if (@inComptime()) {} } }")]
    [InlineData("pub fn main() void { comptime var x = @inComptime(); x = false; }")]
    [InlineData("pub fn main() void { const x = comptime @inComptime(); _ = x; }")]
    [InlineData("pub fn main() void { const a: [if (@inComptime()) 2 else 3]u8 = undefined; _ = a; }")]
    public void Where_only_yes_is_the_answer_the_question_is_refused(string source)
        => Should.Throw<CompileException>(() => EmitZig(source)).Message.ShouldContain("redundant '@inComptime' in comptime scope");
}
