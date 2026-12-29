#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The two values that <c>std.testing.expectEqual</c> is given meet at a type, as the arms of an <c>if</c> do (GH #562), and the
/// emitted program compares them at it. That the answers are zig's is the job of the programs <c>same_*</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigExpectEqualTests
{
    /// <summary>The emitted C# with every run of whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigsame-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const std = @import("std");
            const E = enum { a, b };
            const F = enum { a, b };
            const S = struct { x: u8, y: ?u16 = null, xs: [2]u8 = .{ 1, 2 } };
            const Raw = extern union { a: u8, b: u8 };
            fn read() anyerror!S { return .{ .x = 1 }; }
            pub fn main() !void {
                var k: u32 = 5;
                var i: i32 = 5;
                var o: ?u8 = 5;
                var e: E = .b;
                var s: S = .{ .x = 1 };
                var t: []const u8 = "ab";
                var r: Raw = .{ .a = 1 };
                _ = .{ &k, &i, &o, &e, &s, &t, &r };
                {{body}}
            }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("5, k", "(uint)(5) == k")]
    [InlineData("true, k == 5", "1 == ((CBool)(k == (uint)(5)))")]
    [InlineData("null, o", "null == o")]
    [InlineData(".b, e", "(byte)E.b == (byte)e")]
    [InlineData("&k, &k", "&k == &k")]
    public void What_is_one_value_is_compared_in_place(string values, string same)
        => EmitZig($"try std.testing.expectEqual({values});").ShouldContain($"ZigTesting.expectEqual(((CBool)({same})), 1)");

    [Fact]
    public void What_has_parts_is_compared_by_one_function_for_its_type()
    {
        var emitted = EmitZig("try std.testing.expectEqual(s, s); try std.testing.expectEqual(S{ .x = 1 }, s); try std.testing.expectEqual(s, read()); try std.testing.expectEqualSlices(u8, t, t);");
        emitted.ShouldContain("CBool __same_S(S a, S b) { return ((CBool)(a.x == b.x && a.y == b.y && Cond.B(__same_each_u8(new ConstSlice<byte>(a.xs, 2UL), new ConstSlice<byte>(b.xs, 2UL))))); }");
        emitted.ShouldContain("CBool __same_err_S(ErrUnion<S> a, ErrUnion<S> b) { return ((CBool)(a.Code == b.Code && (Cond.B(a.IsErr) || Cond.B(__same_S(a.Value, b.Value))))); }");
        Regex.Count(emitted, @"CBool __same_").ShouldBe(3);
    }

    [Theory]
    [InlineData("k, i", "incompatible types: 'u32' and 'i32'")]
    [InlineData("e, F.a", "incompatible types: 'E' and 'F'")]
    [InlineData("s, 5", "incompatible types: 'S' and 'comptime_int'")]
    [InlineData("t, 'a'", "incompatible types: '[]const u8' and 'comptime_int'")]
    [InlineData(".{ 1, 2 }, .{ 1, 2, 3 }", "incompatible types: 'struct { i32, i32 }' and 'struct { i32, i32, i32 }'")]
    [InlineData("1.5, k", "'u32'")]
    [InlineData(".c, e", "'c'")]
    public void Two_that_meet_at_no_type_are_refused(string values, string message)
        => Should.Throw<CompileException>(() => EmitZig($"try std.testing.expectEqual({values});")).Message.ShouldContain(message);

    [Fact]
    public void A_union_without_a_tag_is_refused()
        => Should.Throw<IrUnsupportedException>(() => EmitZig("try std.testing.expectEqual(r, r);")).Message.ShouldContain("two values of type 'Raw' are not compared yet");

    [Fact]
    public void The_elements_of_a_tuple_literal_take_the_types_of_the_others()
    {
        EmitZig("const p: struct { u8, u16 } = .{ 1, 2 }; try std.testing.expectEqual(.{ 1, 2 }, p);").ShouldContain("(new System.ValueTuple<byte, ushort>(1, 2), p)");
        EmitZig("const p: struct { u8, u16 } = .{ 1, 2 }; const q = if (k == 5) .{ 1, 2 } else p; if (@TypeOf(q) != struct { u8, u16 }) @compileError(\"another type\");");
    }
}
