#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// <c>&amp;.{}</c> has the type of the place where it stands, as <c>&amp;.{ … }</c> has (GH #583), and is the address of a
/// constant. That it has the right value is the job of the program <c>place_empty_literal</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigEmptyLiteralTests
{
    private static string EmitZig(string main)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigempty-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const S = struct { a: u8 = 3, b: []const u8 = "x" };
            const E = enum { a };
            fn is(comptime T: type, x: anytype) void {
                if (@TypeOf(x) != T) @compileError("another type");
            }
            fn takes(s: []const u8) usize { return s.len; }
            fn pass(x: anytype) usize { return takes(x); }
            pub fn main() void {
                var k: u8 = 1;
                _ = &k;
                var bytes = [_]u8{ 1, 2 };
                const s: []u8 = &bytes;
                const z: [:0]const u8 = "ab";
                var maybe: ?[]const u8 = "ab";
                _ = .{ &s, &z, &maybe };
                {{main}}
            }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("is([]const u8, if (k == 1) &.{} else s);")]
    [InlineData("is([]const u8, if (k == 1) z else &.{});")]
    [InlineData("is([]const u8, if (k == 1) &.{} else &bytes);")]
    [InlineData("is(?[]const u8, if (k == 1) &.{} else maybe);")]
    [InlineData("is([]const u8, switch (k) { 1 => &.{}, 2 => \"abc\", else => s });")]
    [InlineData("const p = if (k == 1) &.{} else z; is([]const u8, p);")]
    [InlineData("_ = pass(&.{}); _ = pass((&.{}));")]
    [InlineData("const p: *anyopaque = &.{}; const q: ?*anyopaque = &.{}; const r: *anyopaque = &[0]u8{}; const t: *anyopaque = \"\"; _ = .{ p, q, r, t };")]
    [InlineData("const p: *const S = &.{}; const q: ?*const S = &.{}; const r: *const [0]u8 = &.{}; const t: *const [0:0]u8 = &.{}; _ = .{ p, q, r, t };")]
    public void It_meets_other_slices_and_takes_the_type_of_a_place(string main) => Should.NotThrow(() => EmitZig(main));

    [Theory]
    [InlineData("const p: *S = &.{}; _ = p;", "expected type '*S', found '*const S'")]
    [InlineData("const p: *[0]u8 = &.{}; _ = p;", "expected type '*[0]u8', found '*const [0]u8'")]
    [InlineData("const p: *anyopaque = &.{ 1, 2 }; _ = p;", "expected type '*anyopaque', found '*const struct { i32, i32 }'")]
    [InlineData("const p: [:0]u8 = &.{}; _ = p;", "expected type '[:0]u8', found '*const [0:0]u8'")]
    [InlineData("const p: *const [2]u8 = &.{}; _ = p;", "expected 2 array elements; found 0")]
    [InlineData("const p = if (k == 1) &.{} else k; _ = p;", "incompatible types: '*const struct {  }' and 'u8'")]
    [InlineData("const p = if (k == 1) &.{} else E.a; _ = p;", "incompatible types: '*const struct {  }' and 'E'")]
    public void Where_zig_does_not_take_it_neither_does_dotcc(string main, string message)
        => Should.Throw<CompileException>(() => EmitZig(main)).Message.ShouldContain(message);

    [Fact]
    public void An_empty_slice_with_a_sentinel_leads_to_the_sentinel()
        => EmitZig("const p: [:0]const u8 = &.{}; _ = p;")
            .ShouldMatch(@"ConstSlice<byte> p = new ConstSlice<byte>\((\w+), 0UL\);.*byte\* \1 = Libc\.GlobalArrayFrom<byte>\(new byte\[\]\{ 0 \}\);");
}
