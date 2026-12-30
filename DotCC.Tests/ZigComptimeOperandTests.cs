#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// zig's <c>comptime (E)</c> for an <c>E</c> that an operator makes (GH #164): all of <c>E</c> is computed at compile time, a
/// side that zig never analyses is never lowered (it is a <c>@compileError</c> here), no call and no temporary of <c>E</c> is
/// left in the program, and every function that <c>E</c> calls is told it runs at compile time. The functions give another
/// value when they run, so a value that was not folded shows. The program <c>comptime_whole_operands</c> compares with zig.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigComptimeOperandTests
{
    private const string Before = """
        const Order = enum { lt, eq, gt };
        fn t() bool { return @inComptime(); }
        fn no() bool { return !@inComptime(); }
        fn w() u8 { return if (@inComptime()) 1 else 2; }
        fn cmp() Order { return if (@inComptime()) .gt else .lt; }
        const St = struct {
            n: u8,
            fn take(self: St, x: ?u8) ?u8 {
                if (x) |v| return v;
                return if (self.n == 0) null else self.n + w();
            }
        };
        const full = St{ .n = 4 };
        const empty = St{ .n = 0 };
        fn ok() error{Bad}!u8 { return w() + 6; }
        fn bad() error{Bad}!u8 { return if (@inComptime()) error.Bad else 3; }
        fn g(e: anyerror) u8 { return if (e == error.Bad) w() + 20 else 0; }
        fn id(x: u8) u8 { return x; }
        fn idb(x: bool) bool { return x; }
        const Name = struct {
            b: [2]u8 = .{ 'a', 'b' },
            fn slice(self: *const Name) []const u8 { return &self.b; }
        };
        const s: Name = .{};
        fn ok2() error{Bad}!void { if (!@inComptime()) return error.Bad; }
        fn bad2() error{Bad}!void { if (@inComptime()) return error.Bad; }

        """;

    /// <summary>The emitted C# with every run of whitespace as one space.</summary>
    private static string Emit(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigco-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, Before + source);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    /// <summary>What is between the braces of the function <paramref name="name"/>.</summary>
    private static string Body(string cs, string name)
    {
        var head = cs.IndexOf($" {name}() {{", StringComparison.Ordinal);
        head.ShouldBeGreaterThan(0, cs);
        var open = cs.IndexOf('{', head);
        var depth = 0;
        for (var i = open; i < cs.Length; i++)
        {
            if (cs[i] == '{') { depth++; }
            else if (cs[i] == '}' && --depth == 0) { return cs.Substring(open + 1, i - open - 1).Trim(); }
        }
        throw new InvalidOperationException("no end of " + name);
    }

    /// <summary>The body of <c>run</c> when it is <paramref name="body"/>.</summary>
    private static string Run(string body, string before = "")
        => Body(Emit($"{before}\nfn run() u8 {{ {body} }}\npub fn main() u8 {{ return run(); }}\n"), "run");

    private static readonly (string Operand, int Value)[] Numbers =
    [
        ("w() + w() * 3", 4),
        ("full.take(null) orelse 9", 5),
        ("empty.take(null) orelse w() + 8", 9),
        ("full.take(null) orelse @compileError(\"few\")", 5),
        ("ok() catch unreachable", 7),
        ("bad() catch |e| g(e)", 21),
        ("bad() catch w() + 30", 31),
        ("ok() catch @compileError(\"untaken\")", 7),
    ];

    /// <summary>A place for a number, as zig and as the C# it becomes; <c>$</c> is the operand and then its value.</summary>
    private static readonly (string Zig, string CSharp)[] NumberPlaces =
    [
        ("const a = $; return a;", "byte a = (byte)$; return a;"),
        ("const a: u8 = $; return a;", "byte a = (byte)$; return a;"),
        ("return $;", "return (byte)$;"),
        ("if (($) > 3) return 1; return 0;", "if ($ > 3) return 1; return 0;"),
        ("var n: u8 = 0; while (n < $) n += 1; return n;", "byte n = 0; while (n < $) n += (byte)(1); return n;"),
        ("return switch ($) { 4 => 1, 5 => 2, else => 3 };", "return (((byte)$) switch { 4 => 1, 5 => 2, _ => 3 });"),
        ("return id($);", "return id((byte)$);"),
        ("const a = [_]u8{ $, w() }; return a[0] + a[1];",
            "byte* __cl0 = stackalloc byte[]{ (byte)$, w() }; byte* a = __cl0; return (byte)(a[0] + a[1]);"),
        ("var a: [$]u8 = undefined; a[0] = 1; return @intCast(a.len + a[0]);",
            "byte* a = stackalloc byte[$]; a[0] = 1; return (byte)($UL + a[0]);"),
        ("var n: u8 = 0; for (0..$) |_| n += 1; return n;",
            "byte n = 0; for (ulong __i = 0; __i < (ulong)(byte)$; __i++) { n += (byte)(1); } return n;"),
    ];

    private static readonly (string Operand, bool Value)[] Bools =
    [
        ("t() or @compileError(\"untaken\")", true),
        ("no() or t()", true),
        ("no() and @compileError(\"untaken\")", false),
        ("t() and t()", true),
        ("cmp() == .gt", true),
    ];

    /// <summary>A place for a <c>bool</c>: in zig, and as the C# it becomes for yes and for no.</summary>
    private static readonly (string Zig, string Yes, string No)[] BoolPlaces =
    [
        ("const a = $; return if (a) 1 else 0;", "return 1;", "return 0;"),
        ("const a: bool = $; return @intFromBool(a);", "CBool a = true; return 1;", "CBool a = false; return 0;"),
        ("if ($) return 1; return 0;", "return 1;", "return 0;"),
        ("var n: u8 = 0; while (($) and n < 3) n += 1; return n;",
            "byte n = 0; while (Cond.B(true) && n < 3) n += (byte)(1); return n;",
            "byte n = 0; while (false) n += (byte)(1); return n;"),
        ("return switch ($) { true => 1, false => 2 };", "return 1;", "return 2;"),
        ("return @intFromBool(idb($));", "return (byte)(int)idb(true);", "return (byte)(int)idb(false);"),
        ("const a = [_]bool{ $, t() }; return @intFromBool(a[0]);",
            "CBool* __cl0 = stackalloc CBool[]{ true, t() }; CBool* a = __cl0; return (byte)(int)a[0];",
            "CBool* __cl0 = stackalloc CBool[]{ false, t() }; CBool* a = __cl0; return (byte)(int)a[0];"),
        ("var a: [if ($) 2 else 3]u8 = undefined; a[0] = 1; return @intCast(a.len + a[0]);",
            "byte* a = stackalloc byte[2]; a[0] = 1; return (byte)(2UL + a[0]);",
            "byte* a = stackalloc byte[3]; a[0] = 1; return (byte)(3UL + a[0]);"),
    ];

    public static IEnumerable<object[]> NumberRows()
    {
        foreach (var (operand, value) in Numbers)
        {
            foreach (var (zig, csharp) in NumberPlaces)
            {
                yield return [zig.Replace("$", $"comptime ({operand})"), csharp.Replace("$", value.ToString())];
            }
        }
    }

    public static IEnumerable<object[]> BoolRows()
    {
        foreach (var (operand, value) in Bools)
        {
            foreach (var (zig, yes, no) in BoolPlaces)
            {
                yield return [zig.Replace("$", $"comptime ({operand})"), value ? yes : no];
            }
        }
    }

    [Theory]
    [MemberData(nameof(NumberRows))]
    public void A_number_is_folded_at_every_place(string body, string expected)
        => Run(body).ShouldBe(expected);

    [Theory]
    [MemberData(nameof(BoolRows))]
    public void A_bool_is_folded_at_every_place(string body, string expected)
        => Run(body).ShouldBe(expected);

    [Theory]
    [InlineData("t() or @compileError(\"untaken\")", "true")]
    [InlineData("no() and @compileError(\"untaken\")", "false")]
    [InlineData("no() or t()", "true")]
    public void A_returned_bool_is_folded(string operand, string value)
    {
        var cs = Emit($"fn r() bool {{ return comptime ({operand}); }}\npub fn main() u8 {{ return @intFromBool(r()); }}\n");
        Body(cs, "r").ShouldBe($"return {value};");
    }

    [Theory]
    [InlineData("const x: i32 = -4; const y: i32 = 3; const z: i32 = 5; const a = comptime (x + y * z); return @intCast(a);",
        "int x = -4; int y = 3; int z = 5; int a = 11; return (byte)a;")]
    [InlineData("const a = comptime (2 * 100); const b: u16 = a * 10; return @intCast(b / 100);",
        "int a = 200; ushort b = (ushort)(a * 10); return (byte)(b / 100);")]
    [InlineData("const a = comptime (!t()); return @intFromBool(a);", "return 0;")]
    [InlineData("_ = comptime (w() + 1); return 1;", "_ = (byte)2; return 1;")]
    public void The_result_keeps_its_type(string body, string expected)
        => Run(body).ShouldBe(expected);

    [Theory]
    [InlineData("const a = comptime (full.take(null) orelse empty.take(null) orelse @compileError(\"x\")); return a;", "byte a = (byte)5; return a;")]
    [InlineData("const a = comptime (empty.take(null) orelse full.take(null) orelse @compileError(\"x\")); return a;", "byte a = (byte)5; return a;")]
    [InlineData("const a = comptime (ok() catch ok() catch @compileError(\"x\")); return a;", "byte a = (byte)7; return a;")]
    [InlineData("const a = comptime (bad() catch ok() catch @compileError(\"x\")); return a;", "byte a = (byte)7; return a;")]
    [InlineData("const a = comptime (empty.take(null) orelse 3); return a;", "byte a = (byte)3; return a;")]
    public void A_chain_of_fallbacks_is_folded(string body, string expected)
        => Run(body).ShouldBe(expected);

    [Theory]
    [InlineData("const o: ?u8 = comptime (full.take(null) orelse null); return o orelse 9;", "byte? o = (byte)5; return (o ?? 9);")]
    [InlineData("if (comptime (empty.take(null) orelse full.take(null))) |x| return x; return 0;", "return 5;")]
    public void An_optional_that_a_fallback_gives_is_folded(string body, string expected)
        => Run(body).ShouldBe(expected);

    /// <summary>zig does not analyse the <c>null</c>, so it is no part of the type: the value is the payload.</summary>
    [Fact]
    public void A_payload_beside_an_untaken_null_is_no_optional()
        => Should.Throw<CompileException>(() => Run("if (comptime (full.take(null) orelse null)) |x| return x; return 0;"));

    [Fact]
    public void A_fallback_that_returns_is_not_in_the_program_when_it_is_not_taken()
        => Run("comptime (ok2() catch return 5); return 1;").ShouldBe("; return 1;");

    [Fact]
    public void A_fallback_that_returns_and_is_taken_is_refused()
        => Should.Throw<CompileException>(() => Run("comptime (bad2() catch return 5); return 1;"))
            .Message.ShouldContain("function called at runtime cannot return value at comptime");

    [Theory]
    [InlineData("const a = comptime (s.slice() ++ \"cd\"); return a.len + a[2];",
        "byte* a = Libc.L(\"abcd\\0\"u8); return (byte)(4UL + a[2]);")]
    [InlineData("const a: *const [4]u8 = comptime (s.slice() ++ \"cd\"); return @intCast(a.len + a[0]);",
        "byte* a = Libc.L(\"abcd\\0\"u8); return (byte)(4UL + a[0]);")]
    [InlineData("if ((comptime (s.slice() ++ \"cd\").len) == 4) return 1; return 0;", "if (4UL == (ulong)(4)) return 1; return 0;")]
    public void A_concatenation_reads_a_call(string body, string expected)
        => Run(body).ShouldBe(expected);
}
