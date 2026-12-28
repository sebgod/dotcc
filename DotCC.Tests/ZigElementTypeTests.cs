#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Pointers, function pointers and arrays as the element type of the allocator calls and of <c>std.ArrayList</c>
/// (GH #481): no C# type argument is a pointer (CS0306), an array element is a generated value type, and the result is
/// viewed at the type the lowering gives it. The end-to-end side is <c>ZigElementTypeRunTests</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigElementTypeTests
{
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigelem-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The program's own part of an emit: everything but the spliced runtime, without comments and without
    /// function-pointer types, whose parameters may be pointers.</summary>
    private static string OwnCode(string cs)
    {
        var start = cs.IndexOf("static class DotCcProgram", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var runtime = cs.IndexOf("// ---- Embedded DotCC.Libc runtime", StringComparison.Ordinal);
        var own = runtime > start ? cs[start..runtime] : cs[start..];
        // The generated value types come after the runtime banner or before it; take them wherever they are.
        foreach (Match type in Regex.Matches(cs, @"^struct ZigArr_\w+ : IZigArrayValue\r?\n\{.*?^\}", RegexOptions.Multiline | RegexOptions.Singleline))
        {
            own += "\n" + type.Value;
        }
        own = Regex.Replace(own, "//[^\n]*", "");
        return Regex.Replace(own, @"delegate\*(\s*unmanaged\[\w+\])?<[^<>]*>", "FnPtr");
    }

    private const string Elements = """
        const std = @import("std");
        const N = struct { v: u8 };
        const F = *const fn () u8;
        fn three() u8 { return 3; }
        fn run(a: std.mem.Allocator) !u8 {
            var x: u8 = 3;
            var ps = try a.alloc(*N, 2);
            ps = try a.realloc(ps, 3);
            _ = a.resize(ps, 4);
            _ = a.remap(ps, 4);
            a.free(ps);
            const rows = try a.alloc([4]u8, 3);
            @memset(rows, .{ 1, 2, 3, 4 });
            const copy = try a.dupe([4]u8, rows);
            const one = try a.create(*u8);
            one.* = &x;
            a.destroy(one);
            const words = try a.dupe(F, &.{&three});
            @memset(words, &three);
            var l: std.ArrayList(*N) = .empty;
            var n = N{ .v = 1 };
            try l.append(a, &n);
            try l.appendSlice(a, l.items);
            const last = l.pop() orelse return 1;
            var fs: std.ArrayList(F) = .empty;
            try fs.append(a, &three);
            var rs: std.ArrayList([4]u8) = .empty;
            try rs.appendSlice(a, rows);
            const got = rs.pop() orelse return 2;
            const moved = rs.orderedRemove(0);
            const w = words[0];
            const g = fs.items[0];
            return last.v + one.*.* + copy[0][0] + got[0] + moved[0] + w() + g();
        }
        pub fn main() !u8 { return run(std.heap.page_allocator); }
        """;

    [Fact]
    public void No_type_argument_in_the_programs_own_code_is_a_pointer()
    {
        var own = OwnCode(EmitZig(Elements));
        Regex.Matches(own, @"<[\w\s,.?<>]*?\w\*+\s*[,>]").ShouldBeEmpty();
    }

    [Fact]
    public void A_pointer_element_is_nint_and_an_array_element_a_generated_value_type()
    {
        var cs = EmitZig(Elements);
        cs.ShouldContain(".Alloc<nint>(");
        cs.ShouldContain(".Realloc<nint>(");
        cs.ShouldContain(".Resize<nint>(");
        cs.ShouldContain(".Remap<nint>(");
        cs.ShouldContain(".Free<nint>(");
        cs.ShouldContain(".Create<nint>(");
        cs.ShouldContain(".Destroy<nint>(");
        cs.ShouldContain(".Alloc<ZigArr_byte_4>(");
        cs.ShouldContain("ZigAlloc.Dupe<ZigArr_byte_4>(");
        cs.ShouldContain("ZigAlloc.Dupe<nint>(");
        cs.ShouldContain("ZigMem.Set<ZigArr_byte_4>(");
        cs.ShouldContain("ZigMem.Set<nint>(");
        cs.ShouldContain("ZigList<nint>");
        cs.ShouldContain("ZigList<ZigArr_byte_4>");
        cs.ShouldContain(".PopPointer()");
        cs.ShouldContain("ZigArr_byte_4.Optional(");
        cs.ShouldContain("ZigArr_byte_4.Own(");
        cs.ShouldContain("struct ZigArr_byte_4 : IZigArrayValue");
    }

    [Fact]
    public void Freeing_a_sentinel_slice_of_pointers_gives_back_the_sentinels_slot_and_eql_compares_words()
    {
        var own = OwnCode(EmitZig("""
            const std = @import("std");
            var end: u8 = 0;
            fn run(a: std.mem.Allocator, x: *u8) !bool {
                const s = try a.allocSentinel(?*u8, 2, null);
                defer a.free(s);
                const d = try a.dupeSentinel(*u8, &.{x}, &end);
                defer a.free(d);
                return std.mem.eql(*u8, d, &.{x});
            }
            pub fn main() !u8 { var x: u8 = 1; return @intFromBool(try run(std.heap.page_allocator, &x)); }
            """));
        own.ShouldContain("Unsafe.BitCast<PtrSlice<byte>, Slice<nint>>(ZigAlloc.AbsorbSentinel(s))");
        own.ShouldContain("Unsafe.BitCast<PtrSlice<byte>, Slice<nint>>(ZigAlloc.AbsorbSentinel(d))");
        own.ShouldContain("ZigMem.Eql<nint>(");
    }

    [Fact]
    public void The_array_value_type_holds_every_flat_element_and_a_sentinels_slot()
    {
        var cs = EmitZig("""
            const std = @import("std");
            const P = struct { v: u8 };
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                _ = try a.create([2][3]u8);
                _ = try a.create([2:0]u8);
                _ = try a.create([2]P);
                _ = try a.create([2]*u8);
                _ = try a.create([0]u8);
                return 0;
            }
            """);
        cs.ShouldContain("public unsafe fixed byte Buf[6];");
        cs.ShouldContain("public unsafe fixed byte Buf[3];");
        cs.ShouldContain("[System.Runtime.CompilerServices.InlineArray(2)]\nstruct ZigArr_P_2");
        cs.ShouldContain("private nint _element0;");
        cs.ShouldContain("struct ZigArr_byte_0 : IZigArrayValue, IZigZeroSize\n{\n    public readonly ulong ZigAlignment");
    }

    [Fact]
    public void A_slice_of_function_pointers_is_a_slice_of_words_cast_on_the_way_out()
    {
        var cs = EmitZig("""
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn first(s: []const F) u8 { const f = s[0]; return f(); }
            pub fn main() u8 { var fs = [_]F{&three}; return first(&fs); }
            """);
        cs.ShouldContain("ConstSlice<nint>");
        cs.ShouldContain("((delegate*<byte>*)s.Ptr)");
    }

    private const string ErrorUnionArrays = """
        fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
        fn f(o: ?[2]u8) error{E}![2]u8 { return o orelse error.E; }
        pub fn main() !u8 {
            const a = try e(1);
            const b = e(2) catch .{ 3, 4 };
            const c = try f(null);
            return a[0] + b[0] + c[0];
        }
        """;

    [Fact]
    public void An_error_union_over_an_array_holds_the_generated_value_type()
    {
        var cs = EmitZig(ErrorUnionArrays);
        cs.ShouldContain("ErrUnion<ZigArr_byte_2> e(byte k)");
        cs.ShouldContain("ErrUnion<ZigArr_byte_2>.Ok((ZigArr_byte_2)(");
        cs.ShouldContain("ErrUnion<ZigArr_byte_2>.Err(");
        cs.ShouldContain("public static unsafe byte* CopyTo(ZigArr_byte_2 v, byte* into)");
    }

    [Fact]
    public void Each_read_of_an_array_payload_copies_into_storage_of_its_own_taken_once_per_call()
    {
        var cs = OwnCode(EmitZig(ErrorUnionArrays));
        cs.ShouldContain("ZigArr_byte_2.CopyTo(ErrUnion.Try(e(1)), __arr");
        var sites = Regex.Matches(cs, @"ZigArr_byte_2\.CopyTo\([^;]*?, (__arr\d+)\)");
        sites.Count.ShouldBeGreaterThan(2);
        foreach (Match site in sites)
        {
            cs.ShouldContain($"byte* {site.Groups[1].Value} = stackalloc byte[2];");
        }
    }

    [Fact]
    public void A_pointer_payload_is_nint_and_is_cast_back_wherever_it_is_read()
    {
        var cs = EmitZig("""
            var g: u8 = 6;
            fn e() !*u8 { return &g; }
            pub fn main() !u8 {
                const p = try e();
                const f: *u8 = &g;
                const q = e() catch f;
                if (e()) |r| { r.* += 1; } else |_| {}
                return p.* + q.*;
            }
            """);
        cs.ShouldContain("ErrUnion<nint> e()");
        cs.ShouldContain("ErrUnion<nint>.Ok((nint)(byte*)(");
        cs.ShouldContain("(byte*)ErrUnion.Try(e())");
        cs.ShouldContain("(byte*)ErrUnion.Catch<nint>(e(), (nint)(byte*)(");
        cs.ShouldContain(".Value;");
        cs.ShouldContain("= (byte*)");
    }
}
