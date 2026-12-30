#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The order of evaluation in zig: every operand is read at its turn, from left to right, and evaluated once (GH #628, #620).
/// C# does the same, except that what takes statements runs ahead of the whole statement, so an operand that they could change,
/// or that does something itself, is held in a temp ahead of them. An anonymous literal that is assigned is stored element by
/// element (GH #621). That each value is the one zig has is the job of the programs <c>order_*</c>, <c>once_*</c> and
/// <c>element_by_element</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigOrderTests
{
    /// <summary>The emitted body of a function <c>f(k: u32) u32</c> with <paramref name="body"/> in it, with every run of whitespace
    /// as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigorder-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const std = @import("std");
            var g: u32 = 1;
            var l = [_]u32{ 1, 2, 3 };
            const S = struct { a: u32 = 0, b: u32 = 0, m: [2]u32 = .{ 3, 4 } };
            var s: S = .{};
            const U = union(enum) { n: u32, s: S };
            var u: U = .{ .n = 1 };
            fn next() u32 {
                g += 1;
                return g;
            }
            fn maybe(k: u32) ?u32 {
                return if (k == 0) null else next();
            }
            fn slot() *u32 {
                return &l[next() % 3];
            }
            fn made() S {
                return .{ .a = next() };
            }
            fn sum(a: []const u32) u32 {
                return a[0] + a[1];
            }
            fn f(k: u32) u32 {
                {{body}}
            }
            pub fn main() void {
                std.debug.print("{d}\n", .{f(1)});
            }

            """);
        try
        {
            var own = Regex.Matches(Compiler.EmitCSharp(new[] { path }), @"(?ms)^namespace DotCcUser\s*\{(.*?)^\}").Select(part => part.Groups[1].Value);
            var text = string.Join(' ', string.Concat(own).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return Regex.Match(text, @"uint f\(uint k\) (\{.*?\}) internal static").Groups[1].Value;
        }
        finally { File.Delete(path); }
    }

    /// <summary>What the statements of a later operand could change, or what does something itself, is held ahead of them.</summary>
    [Theory]
    [InlineData("return next() + (maybe(k) orelse return 0);", @"uint (\w+) = next\(\); uint\? (\w+) = maybe\(k\); .* return \1 \+ \w+; \}")]
    [InlineData("return g * 10 + (maybe(k) orelse return 0);", @"uint (\w+) = g \* \(uint\)\(10\); uint\? \w+ = maybe\(k\); .* return \1 \+ \w+; \}")]
    [InlineData("var x = k; const p = &x; return p.* * 10 + v: { x = 7; break :v x; };", @"uint (\w+) = \*p \* \(uint\)\(10\); .* x = 7; .* return \1 \+ \w+; \}")]
    [InlineData("return next() + made().m[1];", @"uint (\w+) = next\(\); S (\w+) = made\(\); return \1 \+ \2\.m\[1\]; \}")]
    [InlineData("return next() * 10 + sum(&.{ next(), k });", @"uint (\w+) = next\(\) \* \(uint\)\(10\); uint\* \w+ = stackalloc uint\[\]\{ next\(\), k \}; .* return \1 \+ sum\(")]
    public void An_operand_is_held_ahead_of_later_statements(string body, string expected) => EmitZig(body).ShouldMatch(expected);

    /// <summary>What they cannot change is read where it stands: a constant, a parameter, and a number whose address nothing has
    /// taken.</summary>
    [Theory]
    [InlineData("const c = k + 1; return c * 10 + v: { g = 7; break :v g; };", @"return c \* \(uint\)\(10\) \+ \w+; \}")]
    [InlineData("return k * 10 + (maybe(k) orelse return 0);", @"return k \* \(uint\)\(10\) \+ \w+; \}")]
    [InlineData("var x = k; x += 1; return x * 10 + (maybe(k) orelse return 0);", @"return x \* \(uint\)\(10\) \+ \w+; \}")]
    [InlineData("return k * 10 + sum(&.{ next(), k });", @"\{ uint\* (\w+) = stackalloc uint\[\]\{ next\(\), k \}; return k \* \(uint\)\(10\) \+ sum\(new ConstSlice<uint>\(\1, 2UL\)\); \}")]
    public void What_later_statements_leave_alone_is_read_in_place(string body, string expected) => EmitZig(body).ShouldMatch(expected);

    /// <summary>The target of an assignment comes before its value: what leads there, and for <c>op=</c> the old value. A destructuring
    /// takes every place first.</summary>
    [Theory]
    [InlineData("g += maybe(k) orelse return 0; return g;", @"uint (\w+) = g; uint\? \w+ = maybe\(k\); .* g = \1 \+ \w+;")]
    [InlineData("slot().* = maybe(k) orelse return 0; return 0;", @"uint\* (\w+) = slot\(\); uint\? \w+ = maybe\(k\); .* \*\1 = \w+;")]
    [InlineData("slot().* +|= 1; return 0;", @"uint\* (\w+) = slot\(\); \*\1 = ZigMath\.SatAdd\(\*\1, \(uint\)1\);")]
    [InlineData("slot().*, l[next()] = .{ next(), 5 }; return 0;", @"uint\* (\w+) = slot\(\); (?:uint (\w+) = next\(\); )?\*\1 = next\(\); l\[(?:\2|next\(\))\] = 5;")]
    [InlineData("l[g], slot().* = .{ 1, 2 }; return 0;", @"uint (\w+) = g; uint\* (\w+) = slot\(\); l\[\1\] = 1; \*\2 = 2;")]
    public void A_target_is_reached_before_the_value(string body, string expected) => EmitZig(body).ShouldMatch(expected);

    /// <summary>What an arm needs ahead of itself runs in that arm, and a fallback that is not taken does nothing.</summary>
    [Theory]
    [InlineData("return if (k == 1) v: { g = 5; break :v g; } else sum(&.{ next(), maybe(k) orelse return 0 });", @"else \{ uint (\w+) = next\(\); uint\? \w+ = maybe\(k\); .* stackalloc uint\[\]\{ \1, \w+ \};")]
    [InlineData("return maybe(k) orelse sum(&.{ next(), k });", @"\{ uint\* (\w+) = stackalloc uint\[2\]; return \(maybe\(k\) \?\? sum\(new ConstSlice<uint>\(Libc\.FillArray<uint>\(\1, 2, \[next\(\), k\]\), 2UL\)\)\); \}")]
    [InlineData("return if (k != 0) sum(&.{ 10 / k, k }) else 0;", @"\{ uint\* (\w+) = stackalloc uint\[2\]; return \(k != \(uint\)\(0\) \? sum\(new ConstSlice<uint>\(Libc\.FillArray<uint>\(\1, 2, \[")]
    public void What_an_arm_needs_stays_in_the_arm(string body, string expected) => EmitZig(body).ShouldMatch(expected);

    /// <summary><c>if (c) 4 else return 9</c> is a 4 to the compiler, but the <c>return</c> is still to come.</summary>
    [Fact]
    public void A_value_that_needs_statements_does_not_settle_a_switch()
        => EmitZig("switch ((if (k == next()) @as(u32, 4) else return 9) % 3) { 1 => return 8, else => return 7 }")
            .ShouldMatch(@"\{ if \(k != next\(\)\) return 9; switch \(\(uint\)4 % \(uint\)\(3\)\) \{ case 1: return 8; default: return 7; \}");

    /// <summary>An array that a call returns is made by one call, whatever is read out of it.</summary>
    [Theory]
    [InlineData("const j = made().m ++ [_]u32{next()}; return j[0];", @"S (\w+) = made\(\); uint\* \w+ = stackalloc uint\[\]\{ \1\.m\[0\], \1\.m\[1\], next\(\) \};")]
    [InlineData("const r = [_][2]u32{ .{ next(), 1 }, .{ next(), k } }; return r[1][0];", @"\{ uint\* \w+ = stackalloc uint\[\]\{ next\(\), 1, next\(\), k \};")]
    [InlineData("const r = [2][2]u32{ made().m, .{ 1, k } }; return r[1][1];", @"S (\w+) = made\(\); uint\* \w+ = stackalloc uint\[\]\{ \1\.m\[0\], \1\.m\[1\], 1, k \};")]
    [InlineData("return @intCast(made().m.len);", @"\{ S \w+ = made\(\); return \(uint\)2UL; \}")]
    public void A_returned_array_is_made_once(string body, string expected) => EmitZig(body).ShouldMatch(expected);

    /// <summary>An assigned literal without a type is stored element by element, in the order it is written, when that can be
    /// told from storing the whole: an element reads what an earlier one has stored.</summary>
    [Theory]
    [InlineData("l = .{ l[2], l[0], l[1] }; return 0;", "{ l[0] = l[2]; l[1] = l[0]; l[2] = l[1]; return 0; }")]
    [InlineData("s = .{ .b = s.a, .a = s.b }; return 0;", "{ s.b = s.a; s.a = s.b; ")]
    [InlineData("u = .{ .n = switch (u) { .n => 1, .s => 2 } }; return 0;", "{ u.__tag = U_Tag.n; u.__payload.n = ")]
    [InlineData("var o: ?S = null; o = .{ .a = if (o == null) 1 else 2 }; return o.?.a;", "if (!Cond.B(o.HasValue)) o = default(S); (*ZigMem.Unwrap(&o)).a = (o == null ? ")]
    public void An_assigned_literal_is_stored_element_by_element(string body, string expected) => EmitZig(body).ShouldContain(expected);

    /// <summary>One with a type is a value first, and one whose elements cannot tell is stored as a whole.</summary>
    [Theory]
    [InlineData("l = [3]u32{ l[2], l[0], l[1] }; return 0;", "stackalloc uint[]{ l[2], l[0], l[1] }; ZigMem.CopyForwards<uint>(new Slice<uint>(l, 3UL), ")]
    [InlineData("l = .{ 1, 2, k }; return 0;", "stackalloc uint[]{ 1, 2, k }; ZigMem.CopyForwards<uint>(new Slice<uint>(l, 3UL), ")]
    [InlineData("s = .{ .a = k, .b = k + 1 }; return 0;", "{ s = S.__dotcc_init(new S { a = k, b = k + (uint)(1) }, m: [3, 4]); return 0; }")]
    [InlineData("u = .{ .n = k }; return 0;", "{ u = new U { __tag = U_Tag.n, __payload = new U_Payload { n = k } }; return 0; }")]
    public void A_literal_that_makes_a_value_first_is_stored_as_a_whole(string body, string expected) => EmitZig(body).ShouldContain(expected);
}
