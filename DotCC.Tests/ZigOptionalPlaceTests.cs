#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What an optional holds is a place in zig: it is stored to, and has an address (<c>o.? = 5</c>, <c>&amp;o.?</c>, GH #560), and
/// so has every part of it. In C# <c>Nullable.Value</c> only gives a copy, so a place goes through a pointer into the
/// optional, while a read stays as it was. A part of a value that is no place (what a call gives) is a constant. That the
/// stores land where zig puts them is the job of the programs <c>payload_*</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigOptionalPlaceTests
{
    /// <summary>The emitted C# of a function with <paramref name="body"/>, with every run of whitespace as one space.</summary>
    private static string EmitZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigpay-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, $$"""
            const S = struct {
                a: u8 = 1,
                l: [3]u8 = .{ 1, 2, 3 },
                o: ?u8 = 4,
                k: ?[3]u8 = .{ 5, 6, 7 },
                fn bump(self: *S) void {
                    self.a += 1;
                }
            };
            const V = @Vector(4, u32);
            const T = struct { u8, u16, *u8 };
            var go: ?u8 = 3;
            var gs: S = .{};
            var gt: T = .{ 1, 2, &gs.a };
            fn make() S {
                return .{};
            }
            fn maybe() ?S {
                return .{};
            }
            fn list() [3]u8 {
                return .{ 1, 2, 3 };
            }
            fn pair() T {
                return .{ 1, 2, &gs.a };
            }
            fn at() *S {
                return &gs;
            }
            fn same(p: *[3]u8) *[3]u8 {
                return p;
            }
            fn see(p: *const [3]u8) *const [3]u8 {
                return p;
            }
            fn inc(p: *u8) void {
                p.* += 1;
            }
            export fn f(n: u8, p: *?u8) void {
                var o: ?u8 = 3;
                var s: ?S = .{};
                var t: T = .{ 1, 2, &gs.a };
                {{body}}
                _ = .{ n, p, &o, &s, &t };
            }
            pub fn main() u8 { return 0; }

            """);
        try { return string.Join(' ', Compiler.EmitCSharp(new[] { path }).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("o.? = 5;", "*ZigMem.Unwrap(&o) = 5;")]
    [InlineData("o.? += n;", "*ZigMem.Unwrap(&o) += n;")]
    [InlineData("o.? +|= n;", "*ZigMem.Unwrap(&o) = ZigMath.SatAdd(o.Value, n);")]
    [InlineData("o.?, const x = .{ 5, n }; _ = x;", "*ZigMem.Unwrap(&o) = 5;")]
    [InlineData("const q = &o.?; q.* = 5;", "byte* q = ZigMem.Unwrap(&o);")]
    [InlineData("if (o) |*q| q.* = 5;", "byte* q = ZigMem.Unwrap(&o);")]
    [InlineData("p.*.? = 5;", "*ZigMem.Unwrap(&*p) = 5;")]
    [InlineData("go.? = 5;", "*ZigMem.Unwrap((byte?*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref go)) = 5;")]
    [InlineData("s.?.a = 5;", "(*ZigMem.Unwrap(&s)).a = 5;")]
    [InlineData("s.?.o.? = 5;", "*ZigMem.Unwrap((byte?*)((byte*)ZigMem.Unwrap(&s) + 4)) = 5;")]
    [InlineData("s.?.l[n] = 5;", "(*ZigMem.Unwrap(&s)).l[n] = 5;")]
    [InlineData("s.?.k.?[n] = 5;", "(*ZigMem.Unwrap(&s)).k.Value[n] = 5;")]
    [InlineData("inc(&s.?.a);", "inc((byte*)ZigMem.Unwrap(&s));")]
    [InlineData("s.?.bump();", "S_bump(ZigMem.Unwrap(&s));")]
    [InlineData("while (o.? < 9) : (o.? += 1) {}", "*ZigMem.Unwrap(&o) += (byte)(1)")]
    // An array is the pointer to its elements, so reading one is naming its place.
    [InlineData("for (s.?.l[1..]) |*x| x.* = 5;", "(byte*)ZigMem.Unwrap(&s) + 1 + 1")]
    public void What_an_optional_holds_is_reached_through_a_pointer_into_it(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    /// <summary>The optional that a <c>|*x|</c> points into is evaluated once, and is no copy.</summary>
    [Theory]
    [InlineData("var a = [_]S{ .{}, .{} }; if (a[n].o) |*x| x.* = 5;", "byte* x = ZigMem.Unwrap((byte?*)((byte*)&a[n] + 4));")]
    [InlineData("var a = [_]S{ .{}, .{} }; if (a[n - 1].o) |*x| x.* = 5;", " + 4); if (Cond.B((*__cap).HasValue)) { byte* x = ZigMem.Unwrap(&*__cap); *x = 5; }")]
    [InlineData("if (at().o) |*x| x.* = 5;", "byte?* __cap = (byte?*)((byte*)at() + 4);")]
    [InlineData("if (gs.o) |*x| x.* = 5;", "byte* x = ZigMem.Unwrap(")]
    public void A_capture_by_reference_points_into_the_optional(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Theory]
    [InlineData("var x = o.?; x += n;", "byte x = o.Value;")]
    [InlineData("var x = s.?.a; x += n;", "byte x = s.Value.a;")]
    [InlineData("var x = s.?.o orelse n; x += n;", "s.Value.o")]
    public void A_read_makes_no_pointer(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Theory]
    [InlineData("const c: ?u8 = 3; c.? = 5;")]
    [InlineData("const c: ?u8 = 3; c.? +|= 5;")]
    [InlineData("const c: ?u8 = 3; c.?, const x = .{ 5, n }; _ = x;")]
    [InlineData("const c: ?S = .{}; c.?.a = 5;")]
    [InlineData("const c: ?S = .{}; c.?.l[n] = 5;")]
    [InlineData("const c: ?S = .{}; if (c.?.o) |*q| q.* = 5;")]
    [InlineData("const c: V = .{ 1, 2, 3, 4 }; c[1] = 5;")]
    [InlineData("const c: ?V = .{ 1, 2, 3, 4 }; c.?[1] = 5;")]
    [InlineData("const c: u8 = 3; c, const x = .{ 5, n }; _ = x;")]
    // A part of a value that is no place.
    [InlineData("maybe().?.a = 5;")]
    [InlineData("maybe().?.o.? = 5;")]
    [InlineData("make().a = 5;")]
    [InlineData("make().a += 5;")]
    [InlineData("make().l[1] = 5;")]
    [InlineData("list()[1] = 5;")]
    [InlineData("see(&gs.l)[1] = 5;")]
    [InlineData("pair()[1] = 5;")]
    [InlineData("(S{}).a = 5;")]
    [InlineData("(if (n == 1) make() else gs).a = 5;")]
    [InlineData("(s orelse make()).a = 5;")]
    public void A_constant_or_a_value_is_not_stored_to(string body)
        => Should.Throw<CompileException>(() => EmitZig(body)).Message.ShouldContain("cannot assign to constant");

    /// <summary>What a capture binds is a constant, the payload as well as the pointer to it.</summary>
    [Theory]
    [InlineData("if (o) |x| x = 5;")]
    [InlineData("if (s) |x| x.a = 5;")]
    [InlineData("if (s) |x| { x.l[1] = 5; }")]
    [InlineData("while (maybe()) |x| x.a = 5;")]
    [InlineData("while (maybe()) |x| : (x.a = 5) {}")]
    [InlineData("if (o) |*x| x = p;")]
    [InlineData("const U = union(enum) { s: S, n: u8 }; var u: U = .{ .n = 1 }; _ = &u; switch (u) { .s => |x| x.a = 5, else => {} }")]
    [InlineData("const e: anyerror!u8 = n; if (e) |x| { x = 5; } else |_| {}")]
    [InlineData("const e: anyerror!u8 = n; if (e) |_| {} else |x| { x = error.A; }")]
    public void What_a_capture_binds_is_not_stored_to(string body)
        => Should.Throw<CompileException>(() => EmitZig(body)).Message.ShouldContain("cannot assign to constant");

    /// <summary>zig has a place in what an operator picks when every side is one. dotcc has a copy, and says so.</summary>
    [Theory]
    [InlineData("(if (n == 1) s.? else gs).a = 5;")]
    [InlineData("(switch (n) { 1 => s.?, else => gs }).a = 5;")]
    [InlineData("(s orelse gs).a = 5;")]
    [InlineData("(blk: { break :blk gs; }).a = 5;")]
    [InlineData("(if (n == 1) s.? else gs).l[1] = 5;")]
    public void A_store_to_a_picked_place_is_a_loud_cut(string body)
        => Should.Throw<IrUnsupportedException>(() => EmitZig(body)).Message.ShouldContain("pick the pointer instead");

    [Theory]
    [InlineData("const c: ?u8 = 3; inc(&c.?);")]
    [InlineData("const c: ?S = .{}; inc(&c.?.a);")]
    [InlineData("const c: ?S = .{}; c.?.bump();")]
    [InlineData("inc(&make().a);")]
    [InlineData("inc(&maybe().?.a);")]
    public void The_address_of_one_is_that_of_a_constant(string body)
        => Should.Throw<CompileException>(() => EmitZig(body)).Message.ShouldContain("expected type '*");

    [Theory]
    [InlineData("at().a = 5;", "at()->a = 5;")]
    [InlineData("at().l[1] = 5;", "at()->l[1] = 5;")]
    [InlineData("const c: *const u8 = &make().a; _ = c;", " = make().a; byte* c = &__cl")]
    [InlineData("same(&gs.l)[1] = 5;", "[1] = 5;")]
    // An array is the pointer to its elements, so one that an operator picks is no copy.
    [InlineData("(if (n == 1) gs.l else at().l)[1] = 5;", "[1] = 5;")]
    public void A_pointer_that_a_call_gives_leads_to_a_place(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Theory]
    [InlineData("inc(&t[0]);", "inc(&t.Item1);")]
    [InlineData("inc(&t.@\"0\");", "inc(&t.Item1);")]
    [InlineData("inc(&gt[0]);", "inc((byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref gt.Item1));")]
    [InlineData("t[2] = &gs.a;", "t.Item3 = (nint)(")]
    [InlineData("const q = &t[2]; q.*.* = 5;", "byte** q = (byte**)&t.Item3;")]
    public void A_part_of_a_tuple_is_a_place(string body, string expected)
        => EmitZig(body).ShouldContain(expected);

    [Fact]
    public void A_global_optional_struct_is_filled_as_a_value()
    {
        // Its storage is that of a `Nullable`, which has none of the fields that the struct's own storage is filled by.
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigpay-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, """
            const P = struct { x: u8, y: u16 = 2 };
            var g: ?P = .{ .x = 1 };
            pub fn main() u8 {
                g.?.x = 5;
                return g.?.x;
            }
            """);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path });
            cs.ShouldContain("public static P? g = new P { x = 1, y = 2 };");
            cs.ShouldNotContain("g__init");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public unsafe void Unwrap_points_into_the_optional_and_panics_on_a_null_one()
    {
        int? some = 5;
        *ZigMem.Unwrap(&some) += 3;
        some.ShouldBe(8);

        int? none = null;
        var missing = &none;
        Should.Throw<InvalidOperationException>(() => { ZigMem.Unwrap(missing); });
    }

    [Fact]
    public unsafe void Unwrap_of_a_payload_without_size_tests_the_flag()
    {
        var some = ZeroOptional<Unit>.Some;
        (ZigMem.Unwrap(&some) != null).ShouldBeTrue();
        some.HasValue.ShouldBeTrue();

        ZeroOptional<Unit> none = default;
        var missing = &none;
        Should.Throw<InvalidOperationException>(() => { ZigMem.Unwrap(missing); });
    }
}
