#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Optionals as slice elements (<c>[]const ?u8</c>, GH #130) and the runtime helpers that infer a slice's element type.
/// The runtime side is in <see cref="SliceRuntimeTests"/>, the end-to-end one in the <c>optional_slice_elements</c>
/// zig-oracle program.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigOptionalElementTests
{
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigoe-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void An_optional_of_an_optional_is_a_loud_cut()
        // GH #130: C# has no `T??`, and collapsing it to `T?` would lose a present null.
        => Should.Throw<IrUnsupportedException>(() => EmitZig("""
            fn pick(xs: []const ?u8) ??u8 { return if (xs.len == 0) null else xs[0]; }
            pub fn main() u8 { return if (pick(&.{ 1, null })) |x| x.? else 0; }
            """)).Message.ShouldContain("optional of an optional");

    [Fact]
    public void A_mutable_slice_is_converted_before_a_helper_infers_its_element_type()
    {
        // The runtime's `Dupe<T>` and `expectEqualSlices<T>` take a ConstSlice<T>; C# infers no T through the implicit
        // conversion (CS0411).
        var cs = EmitZig("""
            const std = @import("std");
            fn copy(a: std.mem.Allocator, xs: []u8) ![]u8 { return a.dupe(u8, xs); }
            fn check(xs: []u8) !void { try std.testing.expectEqualSlices(u8, "ab", xs); }
            pub fn main() u8 { return 0; }
            """);
        cs.ShouldContain("ZigAlloc.Dupe<byte>(a, (ConstSlice<byte>)xs, 1)");
        cs.ShouldContain(", (ConstSlice<byte>)xs)");
    }
}
