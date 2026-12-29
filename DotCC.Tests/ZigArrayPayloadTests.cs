#nullable enable

using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The array inside an optional or a tagged union, read by value (<c>if (o) |a|</c>, <c>.l =&gt; |a|</c>, <c>o orelse return</c>).
/// dotcc's array is the pointer to its elements, which are those in the optional or the union, so the name stands for a copy as
/// soon as something may store there. That the values are zig's is the job of the program <c>payload_array_is_a_value</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigArrayPayloadTests
{
    /// <summary>The emitted C# of a function with <paramref name="body"/>, with every run of whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigarr-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const U = union(enum) { l: [3]u8, n: u8 };
            var g: u8 = 0;
            var gk: ?[3]u8 = .{ 1, 2, 3 };
            fn inc(p: *u8) void {
                p.* += 1;
            }
            export fn f(n: u8) void {
                {{body}}
                _ = n;
            }
            pub fn main() u8 { return 0; }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    /// <summary>An array payload is a value like any other, so what a capture by value or an <c>orelse</c> with a jump names is
    /// a copy, unless the statements that read it leave the optional or the union alone.</summary>
    [Theory]
    [InlineData("if (k) |a| g = a[1];", "byte* a = k.Value;")]
    [InlineData("if (k) |a| { k.?[1] = n; g = a[1]; }", "byte* a = __each")]
    [InlineData("if (k) |a| { inc(&g); g = a[1]; }", "byte* a = __each")]
    [InlineData("g = if (k) |a| a[1] else 0;", "byte* a = k.Value;")]
    [InlineData("const a = k orelse return; k.?[1] = n; g = a[1];", "ZigOptArray_byte_3 __cf = k;")]
    [InlineData("switch (u) { .l => |a| g = a[1], .n => {} }", "byte* a = u.__payload.l;")]
    [InlineData("switch (u) { .l => |a| { u.l[1] = n; g = a[1]; }, .n => {} }", "byte* a = __each")]
    public void An_array_payload_is_bound_as_a_copy_where_its_place_may_change(string body, string expected)
        => EmitZig("var k: ?[3]u8 = .{ 1, 2, 3 }; var u: U = .{ .l = .{ 1, 2, 3 } }; _ = .{ &k, &u }; " + body).ShouldContain(expected);

    /// <summary>A global optional array is an optional: it had taken the type of its initializer.</summary>
    [Fact]
    public void A_global_optional_array_keeps_its_type()
    {
        var text = EmitZig("gk = null; if (gk == null) g = 5;");
        text.ShouldContain("static unsafe ZigOptArray_byte_3 gk = Libc.GlobalArrayFrom<byte>(new byte[]{ 1, 2, 3 });");
        text.ShouldContain("gk = null;");
    }
}
