#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// An array lies in its tuple, as zig has it, and is no pointer there (GH #607): a copy of the tuple is one of the array, and a
/// returned tuple takes it along. C# has the value type <c>ZigArr_…</c> for it, and an expression that names it is the pointer
/// to its elements in the tuple. A string is a pointer to its bytes in a tuple too. That each value is the one zig has is the
/// job of the programs <c>tuple_*</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigTupleArrayTests
{
    /// <summary>The emitted C# of a program with <paramref name="body"/> in a function, without the runtime and with every run of
    /// whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigtar-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const T = struct { [2]u8, u8 };
            const N = struct { u8, [2][3]u16, T };
            const W = struct { u8, u8, u8, u8, u8, u8, u8, [2]u8 };
            const U = union(enum) { n: u8, m: [2]u8 };
            var g: T = .{ .{ 1, 2 }, 3 };
            fn make(k: u8) T {
                return .{ .{ k, 2 }, 3 };
            }
            fn sum(s: []const u8) u8 {
                return s[0] + s[1];
            }
            export fn f(k: u8, p: *T) void {
                var t = make(k);
                var a = [_]u8{ k, 2 };
                {{body}}
                see(p, &t, &a);
            }
            fn see(_: *T, _: *T, _: *[2]u8) void {}
            pub fn main() u8 { return 0; }

            """);
        try
        {
            var own = Regex.Matches(Compiler.EmitCSharp(new[] { path }), @"(?ms)^namespace DotCcUser\s*\{(.*?)^\}").Select(part => part.Groups[1].Value);
            return string.Join(' ', string.Concat(own).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_array_is_a_value_type_in_the_tuple()
    {
        var cs = EmitZig("const n: N = .{ k, .{ .{ 1, 2, 3 }, .{ 4, 5, k } }, t }; _ = n;");
        cs.ShouldContain("System.ValueTuple<ZigArr_byte_2, byte> make(byte k)");
        cs.ShouldContain("public static unsafe System.ValueTuple<ZigArr_byte_2, byte> g = ");
        cs.ShouldContain("System.ValueTuple<byte, ZigArr_ushort_6, System.ValueTuple<ZigArr_byte_2, byte>> n = ");
        cs.ShouldNotContain("ValueTuple<nint");
    }

    [Theory]
    [InlineData("t[0][1] = 5;", "((byte*)&t.Item1)[1] = 5;")]
    [InlineData("t.@\"0\"[1] += 5;", "((byte*)&t.Item1)[1] += ")]
    [InlineData("p[0][1] = 5;", "((byte*)&(*p).Item1)[1] = 5;")]
    [InlineData("g[0][1] = 5;", "((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref g.Item1))[1] = 5;")]
    [InlineData("const q = &t[0]; q[1] = 5;", "byte* q = (byte*)&t.Item1;")]
    [InlineData("const q: []u8 = &t[0]; q[1] = 5;", "Slice<byte> q = new Slice<byte>((byte*)&t.Item1, 2UL);")]
    [InlineData("var w: W = .{ 1, 2, 3, 4, 5, 6, 7, a }; w[7][1] = 5;", "((byte*)&w.Rest.Item1)[1] = 5;")]
    [InlineData("var o: ?T = t; o.?[0][1] = 5;", "((byte*)&(*ZigMem.Unwrap(&o)).Item1)[1] = 5;")]
    public void An_element_is_reached_in_the_tuple(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    /// <summary>What a call gives is no place, so its tuple is kept in one for as long as the array is read.</summary>
    [Fact]
    public void An_array_of_a_returned_tuple_is_read_from_an_object()
        => EmitZig("a[0] = make(k)[0][1];").ShouldMatch(@"System\.ValueTuple<ZigArr_byte_2, byte> (\w+) = make\(k\); .*\(\(byte\*\)&\1\.Item1\)\[1\]");

    /// <summary>Reading the array is taking a copy of it, unless nothing stores to it while it is used.</summary>
    [Theory]
    [InlineData("var d = t[0]; d[1] = 5;", "byte* d = stackalloc byte[2]; ZigMem.CopyForwards<byte>(new Slice<byte>(d, 2UL), new ConstSlice<byte>((byte*)&t.Item1, 2UL));")]
    [InlineData("const d: [2]u8 = t[0]; _ = d;", "byte* d = stackalloc byte[2]; ZigMem.CopyForwards<byte>(")]
    [InlineData("a = t[0];", "ZigMem.CopyForwards<byte>(new Slice<byte>(a, 2UL), new ConstSlice<byte>((byte*)&t.Item1, 2UL));")]
    [InlineData("t[0] = a;", "ZigMem.CopyForwards<byte>(new Slice<byte>((byte*)&t.Item1, 2UL), new ConstSlice<byte>(a, 2UL));")]
    [InlineData("a, const n = t; _ = n;", "ZigMem.CopyForwards<byte>(new Slice<byte>(a, 2UL), new ConstSlice<byte>((byte*)&__tup0.Item1, 2UL));")]
    [InlineData("const b, const n = .{ a, k }; a[0] = b[1] + n;", "byte* b = stackalloc byte[2]; ZigMem.CopyForwards<byte>(")]
    [InlineData("for (t[0]) |x| t[0][1] = x;", "byte* __each0 = stackalloc byte[2];")]
    [InlineData("const c = t; t[0][1] = c[0][0];", "System.ValueTuple<ZigArr_byte_2, byte> c = t;")]
    public void What_is_read_is_a_copy(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Theory]
    [InlineData("a[0] = sum(&t[0]);")]
    [InlineData("for (t[0]) |x| a[0] = x;")]
    [InlineData("const c = t; for (c[0]) |x| t[0][1] = x;")]
    public void An_array_that_stays_the_same_is_read_where_it_lies(string body)
        => EmitZig(body).ShouldNotContain("CopyForwards");

    [Theory]
    [InlineData("const c: T = .{ .{ 1, 2 }, 3 }; a[0] = sum(c[0][0..]);", "sum(new ConstSlice<byte>((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref root__anon0.Item1)")]
    [InlineData("const c: T = .{ .{ 1, 2 }, 3 }; const q = &c[0]; a[0] = q[1];", "byte* q = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref root__anon0.Item1);")]
    public void The_address_of_a_constant_one_outlives_the_function(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Theory]
    [InlineData("const s = .{ \"hey\", k }; a[0] = sum(s[0]);", "System.ValueTuple<nint, byte> s = new System.ValueTuple<nint, byte>((nint)(Libc.L(\"hey\\0\"u8)), k);")]
    [InlineData("const s = .{ \"hey\", k }; a[0] = @intCast(s[0].len);", "a[0] = (byte)3UL;")]
    public void A_string_is_a_pointer_to_its_bytes(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    /// <summary>An optional or a union in a tuple is a place like any other, which a <c>|*x|</c> points into.</summary>
    [Theory]
    [InlineData("var o: struct { ?u8, u8 } = .{ k, 1 }; if (o[0]) |*x| x.* = 5;", "byte* x = ZigMem.Unwrap(&o.Item1);")]
    [InlineData("var o: struct { ?[2]u8, u8 } = .{ a, 1 }; if (o[0]) |*x| x[1] = 5;", "byte* x = o.Item1.Value;")]
    [InlineData("var o: struct { U, u8 } = .{ .{ .n = k }, 1 }; switch (o[0]) { .n => |*x| x.* = 5, .m => {} }", "U* __unp = &o.Item1;")]
    public void A_capture_by_reference_points_into_the_tuple(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Fact]
    public void An_array_of_a_constant_tuple_is_not_stored_to()
        => Should.Throw<CompileException>(() => EmitZig("const c: T = .{ .{ 1, 2 }, 3 }; c[0][1] = 5;")).Message.ShouldContain("cannot assign to constant");

    /// <summary>The rows of a two-dimensional array may be arrays in a tuple, also in one that a call returns, which is made
    /// once.</summary>
    [Fact]
    public void An_array_in_a_tuple_is_a_row()
    {
        EmitZig("const m: [2][2]u8 = .{ t[0], .{ 3, 4 } }; a[0] = m[0][1];").ShouldContain("stackalloc byte[]{ ((byte*)&t.Item1)[0], ((byte*)&t.Item1)[1], 3, 4 };");
        EmitZig("const r = .{ a, [2]u8{ 3, 4 } }; const m: [2][2]u8 = r; a[0] = m[0][1];").ShouldContain("stackalloc byte[]{ ((byte*)&r.Item1)[0], ((byte*)&r.Item1)[1], ((byte*)&r.Item2)[0], ((byte*)&r.Item2)[1] };");
        EmitZig("const m: [2][2]u8 = .{ make(k)[0], .{ 3, 4 } }; a[0] = m[0][1];")
            .ShouldMatch(@"System\.ValueTuple<\w+, byte> (\w+) = make\(k\); .*?stackalloc byte\[\]\{ \(\(byte\*\)&\1\.Item1\)\[0\], \(\(byte\*\)&\1\.Item1\)\[1\], 3, 4 \};");
    }
}
