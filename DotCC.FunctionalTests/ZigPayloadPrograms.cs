#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of what an optional holds as a place (GH #560): <c>o.?</c> is stored to, has an address and a
/// <c>|*x|</c> capture, and so has every part of it, wherever the optional is. And of the parts of a tuple. What is read out of
/// an optional or a union is a value, an array too. Run by <see cref="ZigOptionalRunTests"/> and compared with zig by the
/// <c>payload_*</c> rows of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are written, and returns
/// 200 when all are right, else the number of the first wrong one.</summary>
public static class ZigPayloadPrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("payload_of_numbers", ZigPlacePrograms.That + """
            const H = struct { o: ?u8 = 3, n: u8 = 9 };
            var g: ?u8 = 3;
            var calls: u8 = 0;
            fn at(p: *H) *H {
                calls += 1;
                return p;
            }
            fn inc(p: *u8) void {
                p.* += 1;
            }
            fn get(p: *const u8) u8 {
                return p.*;
            }
            fn param(p: *?u8, k: u8) void {
                p.*.? += k;
            }
            fn operators(k: u8) void {
                var o: ?u8 = 3;
                o.? = 5;
                that(o.? == 5);
                o.? += k;
                that(o.? == 7);
                o.? -= 1;
                o.? *= 40;
                that(o.? == 240);
                o.? +%= 20;
                that(o.? == 4);
                o.? -|= 9;
                that(o.? == 0);
                o.? +|= 250;
                o.? +|= 250;
                that(o.? == 255);
                o.? &= 0x3c;
                o.? |= 1;
                o.? ^= 0xf0;
                that(o.? == 0xcd);
                o.? >>= 2;
                o.? <<= 1;
                that(o.? == 0x66);
                o.? = if (k == 2) 11 else 12;
                that(o.? == 11);
                o.? = switch (k) {
                    2 => 21,
                    else => 22,
                };
                that(o.? == 21);
                o.? = blk: {
                    o.? += 1;
                    break :blk o.? + 1;
                };
                that(o.? == 23);
                o.?, const w = .{ 31, k };
                that(o.? == 31 and w == 2);
            }
            fn holders(k: u8) void {
                var h: H = .{};
                h.o.? += k;
                that(h.o.? == 5 and h.n == 9);
                const p = &h;
                p.o.? = 6;
                that(h.o.? == 6);
                at(p).o.? += 1;
                that(h.o.? == 7 and calls == 1);
                param(&h.o, 3);
                that(h.o.? == 10);
                var a = [_]?u8{ 1, null, 3 };
                a[k].? = 8;
                a[0].? += 1;
                that(a[k].? == 8 and a[0].? == 2 and a[1] == null);
                const s: []?u8 = &a;
                s[k].? += 1;
                that(a[2].? == 9);
                g.? += k;
                that(g.? == 5);
                var n: ?H = .{};
                n.?.o.? = 40;
                n.?.n += 1;
                that(n.?.o.? == 40 and n.?.n == 10);
            }
            fn pointers(k: u8) void {
                var o: ?u8 = 3;
                const p = &o.?;
                p.* = 9;
                that(o.? == 9);
                o.? = 8;
                that(p.* == 8);
                inc(&o.?);
                that(o.? == 9 and get(&o.?) == 9);
                if (o) |*x| x.* += k;
                that(o.? == 11);
                inc(&g.?);
                that(g.? == 6);
                const c: ?u8 = k;
                that(get(&c.?) == 2);
            }
            fn loops() void {
                var o: ?u8 = 0;
                while (o.? < 5) : (o.? += 1) {}
                that(o.? == 5);
                while (o.? > 1) o.? -= 1;
                that(o.? == 1);
                {
                    defer o.? = 50;
                    that(o.? == 1);
                }
                that(o.? == 50);
            }
            fn others(k: u8) void {
                var i: ?i32 = -7;
                i.? *= -3;
                that(i.? == 21);
                var u: ?u64 = 1 << 40;
                u.? += k;
                that(u.? == (1 << 40) + 2);
                var f: ?f32 = 1.5;
                f.? *= 2;
                that(f.? == 3);
                var b: ?bool = false;
                b.? = !b.?;
                that(b.?);
                var five: ?u5 = 30;
                five.? +%= 5;
                that(five.? == 3);
                const E = enum { a, b };
                var e: ?E = .a;
                e.? = .b;
                that(e.? == .b);
                var x: u8 = 1;
                var ptr: ?*u8 = &x;
                ptr.?.* += 4;
                that(x == 5);
                var y: u8 = 7;
                ptr.? = &y;
                ptr.?.* += 1;
                that(y == 8 and x == 5);
            }
            pub fn main() u8 {
                operators(2);
                holders(2);
                pointers(2);
                loops();
                others(2);
                return verdict();
            }
            """),
        ("payload_of_structs", ZigPlacePrograms.That + """
            const I = struct { v: u8 = 1, w: u16 = 2 };
            const S = struct {
                v: u8 = 1,
                i: I = .{},
                l: [3]u8 = .{ 1, 2, 3 },
                o: ?u8 = 4,
                q: ?[3]u8 = .{ 5, 6, 7 },
                fn bump(self: *S) void {
                    self.v += 3;
                }
                fn get(self: *const S) u8 {
                    return self.v;
                }
                fn copy(self: S) u8 {
                    return self.v + self.l[0];
                }
            };
            fn inc(p: *u8) void {
                p.* += 7;
            }
            fn fields(k: u8) void {
                var s: ?S = .{};
                s.?.v = 5;
                s.?.v += k;
                s.?.v +|= 250;
                that(s.?.v == 255);
                s.?.i.w = 300;
                s.?.i.w += k;
                that(s.?.i.w == 302 and s.?.i.v == 1);
                s.?.i = .{ .v = 6 };
                that(s.?.i.w == 2 and s.?.i.v == 6);
                s.?.l[1] = 9;
                s.?.l[k] += 5;
                that(s.?.l[0] == 1 and s.?.l[1] == 9 and s.?.l[2] == 8);
                s.?.l = .{ 7, 8, 9 };
                that(s.?.l[2] == 9);
                s.?.o.? += k;
                that(s.?.o.? == 6);
                s.?.o = null;
                that(s.?.o == null);
                s.?.q.?[1] = 66;
                that(s.?.q.?[1] == 66 and s.?.q.?[0] == 5);
                s.?.q = null;
                that(s.?.q == null);
                @field(s.?, "v") = 12;
                that(s.?.v == 12);
                s.? = .{ .v = 40 };
                that(s.?.v == 40 and s.?.l[2] == 3);
            }
            fn calls() void {
                var s: ?S = .{};
                s.?.bump();
                s.?.bump();
                that(s.?.v == 7 and s.?.get() == 7 and s.?.copy() == 8);
                inc(&s.?.v);
                inc(&s.?.i.v);
                inc(&s.?.l[2]);
                inc(&s.?.o.?);
                that(s.?.v == 14 and s.?.i.v == 8 and s.?.l[2] == 10 and s.?.o.? == 11);
                const p = &s.?;
                p.v = 9;
                p.i.w += 1;
                p.bump();
                that(s.?.v == 12 and s.?.i.w == 3);
            }
            fn elements() void {
                var s: ?S = .{};
                for (&s.?.l) |*x| x.* += 1;
                that(s.?.l[0] == 2 and s.?.l[2] == 4);
                for (s.?.l[1..]) |*x| x.* += 1;
                that(s.?.l[0] == 2 and s.?.l[2] == 5);
                const l: []u8 = &s.?.l;
                l[0] = 33;
                that(s.?.l[0] == 33);
                for (&s.?.q.?) |*x| x.* += 1;
                that(s.?.q.?[0] == 6 and s.?.q.?[2] == 8);
                if (s.?.o) |*x| x.* += 1;
                if (s.?.q) |*x| x[1] += 1;
                that(s.?.o.? == 5 and s.?.q.?[1] == 8);
            }
            fn copies() void {
                var s: ?S = .{};
                var c = s.?;
                c.v = 88;
                c.l[0] = 77;
                that(s.?.v == 1 and s.?.l[0] == 1 and c.l[0] == 77);
                var l = s.?.l;
                l[0] = 66;
                that(s.?.l[0] == 1);
                const before = s;
                s.?.v = 5;
                s.?.l[1] = 50;
                that(before.?.v == 1 and before.?.l[1] == 2);
                s.? = c;
                c.v = 1;
                that(s.?.v == 88);
            }
            pub fn main() u8 {
                fields(2);
                calls();
                elements();
                copies();
                return verdict();
            }
            """),
        ("payload_of_other_aggregates", ZigPlacePrograms.That + """
            const I = struct { v: u8 = 1, w: u16 = 2 };
            const U = union(enum) { a: u8, b: I, c };
            const P = packed struct { x: u3 = 1, y: bool = false, z: u4 = 2 };
            const T = struct { u8, u16 };
            fn inc(p: *u8) void {
                p.* += 7;
            }
            fn arrays(k: u8) void {
                var a: ?[3]u8 = .{ 1, 2, 3 };
                a.?[1] = 9;
                a.?[k] += 5;
                that(a.?[1] == 9 and a.?[2] == 8);
                for (&a.?) |*x| x.* += 1;
                that(a.?[0] == 2 and a.?[2] == 9);
                const s = a.?[1..];
                s[0] = 7;
                a.?[2] = 8;
                that(a.?[1] == 7 and s[1] == 8);
                const p = &a.?;
                p[0] = 44;
                p.*[1] = 45;
                that(a.?[0] == 44 and a.?[1] == 45);
                inc(&a.?[k]);
                that(a.?[2] == 15);
                if (a) |*x| {
                    x[0] = 3;
                    for (x) |*y| y.* +%= 1;
                }
                that(a.?[0] == 4 and a.?[2] == 16);
                a.? = .{ k, 5, 6 };
                that(a.?[0] == 2 and a.?[2] == 6);
                var m: ?[2][2]u8 = .{ .{ 1, 2 }, .{ 3, 4 } };
                _ = &m;
                that(m.?[1][0] == 3);
            }
            fn unions(k: u8) void {
                var u: ?U = .{ .a = 3 };
                switch (u.?) {
                    .a => |*x| x.* += 4,
                    else => {},
                }
                that(u.?.a == 7);
                u.?.a += k;
                that(u.?.a == 9);
                u.? = .{ .b = .{} };
                u.?.b.w = 400;
                switch (u.?) {
                    .b => |*x| x.w += k,
                    else => {},
                }
                that(u.?.b.w == 402 and u.?.b.v == 1);
                u.? = .c;
                that(u.? == .c);
            }
            fn packs() void {
                var p: ?P = .{};
                p.?.x = 5;
                p.?.y = true;
                p.?.z += 1;
                that(p.?.x == 5 and p.?.y and p.?.z == 3);
                that(@as(u8, @bitCast(p.?)) == 5 + 8 + 48);
            }
            fn tuples(k: u8) void {
                var t: ?T = .{ 1, 2 };
                t.?[1] = 500;
                t.?[0] += k;
                t.?.@"1" += 1;
                inc(&t.?[0]);
                that(t.?[0] == 10 and t.?[1] == 501);
            }
            fn slices(k: u8) void {
                var bytes = [_]u8{ 7, 8, 9, 10 };
                var s: ?[]u8 = bytes[0..3];
                s.?[1] = 1;
                s.?.len = 2;
                that(s.?.len == 2 and bytes[1] == 1);
                s.? = s.?[1..];
                that(s.?.len == 1 and s.?[0] == 1);
                s.? = &bytes;
                for (s.?) |*x| x.* += 1;
                that(bytes[3] == 11);
                const p = &s.?;
                p.len -= 1;
                p.*[0] = 5;
                that(s.?.len == 3 and bytes[0] == 5);
                s.?.ptr += k;
                s.?.len -= k;
                that(s.?[0] == 10);
                var v: ?@Vector(4, u32) = .{ 1, 2, 3, 4 };
                v.?[1] = 9;
                v.? += @splat(1);
                that(v.?[1] == 10 and v.?[3] == 5);
            }
            pub fn main() u8 {
                arrays(2);
                unions(2);
                packs();
                tuples(2);
                slices(2);
                return verdict();
            }
            """),
        ("payload_of_globals", ZigPlacePrograms.That + """
            const I = struct { v: u8 = 1, w: u16 = 2 };
            const S = struct { a: u8 = 1, l: [3]u8 = .{ 1, 2, 3 }, i: I = .{}, o: ?I = .{ .v = 7 } };
            var g: ?S = .{ .a = 4 };
            const c: ?S = .{ .a = 5, .o = null };
            var n: ?S = null;
            var h: struct { s: ?S, k: u8 } = .{ .s = .{ .a = 6 }, .k = 2 };
            var l = [_]?I{ .{ .v = 3 }, null };
            const D = struct {
                var o: ?I = .{ .w = 40 };
            };
            pub fn main() u8 {
                that(g.?.a == 4 and g.?.l[1] == 2 and g.?.i.w == 2 and g.?.o.?.v == 7);
                that(c.?.a == 5 and c.?.l[2] == 3 and c.?.o == null);
                that(n == null);
                n = .{ .a = 7 };
                that(n.?.a == 7 and n.?.o.?.v == 7);
                that(h.s.?.a == 6 and h.s.?.i.v == 1 and h.k == 2);
                that(l[0].?.v == 3 and l[0].?.w == 2 and l[1] == null);
                g.?.o.?.v += 1;
                g.?.l[1] = 50;
                g.?.i = .{ .v = 9 };
                that(g.?.o.?.v == 8 and g.?.l[1] == 50 and g.?.i.v == 9 and g.?.i.w == 2);
                h.s.?.l[0] += 5;
                that(h.s.?.l[0] == 6);
                l[0].?.w = 300;
                that(l[0].?.w == 300);
                D.o.?.w += 1;
                D.o.?.v = 5;
                that(D.o.?.w == 41 and D.o.?.v == 5);
                if (g) |*s| s.a = 60;
                that(g.?.a == 60);
                g = null;
                that(g == null);
                return verdict();
            }
            """),
        ("payload_array_is_a_value", ZigPlacePrograms.That + """
            const U = union(enum) { l: [3]u8, n: u8 };
            const S = struct { o: ?[3]u8 = .{ 1, 2, 3 }, n: u8 = 4 };
            var held: ?[3]u8 = .{ 1, 2, 3 };
            var short: ?[2:0]u8 = [2:0]u8{ 5, 6 };
            const fixed: ?[2][2]u8 = .{ .{ 1, 2 }, .{ 3, 4 } };
            const D = struct {
                var o: ?[2]u16 = .{ 300, 2 };
            };
            fn change(o: *?[3]u8) void {
                o.* = .{ 40, 41, 42 };
            }
            fn captured() void {
                var o: ?[3]u8 = .{ 1, 2, 3 };
                if (o) |a| {
                    o.?[2] = 90;
                    that(a[2] == 3 and o.?[2] == 90);
                    var sum: u8 = 0;
                    for (a) |x| {
                        change(&o);
                        sum += x;
                    }
                    that(sum == 6 and o.?[0] == 40);
                    const s: []const u8 = &a;
                    o = null;
                    that(s[1] == 2 and a[1] == 2);
                } else that(false);
                o = .{ 1, 2, 3 };
                const first: u8 = if (o) |a| blk: {
                    o.?[0] = 50;
                    break :blk a[0];
                } else 0;
                that(first == 1 and o.?[0] == 50);
                while (o) |a| : (o = null) {
                    o.?[1] = 51;
                    that(a[0] == 50 and a[1] == 2);
                }
                var h: S = .{};
                if (h.o) |a| {
                    h.o = .{ 7, 8, 9 };
                    that(a[0] == 1 and h.o.?[0] == 7);
                }
            }
            fn unwrapped() void {
                var o: ?[3]u8 = .{ 1, 2, 3 };
                const a = o orelse return;
                o.?[0] = 60;
                that(a[0] == 1);
                const b = o.?;
                const c = o orelse [3]u8{ 7, 8, 9 };
                change(&o);
                that(b[0] == 60 and b[1] == 2 and c[0] == 60 and c[2] == 3);
                that(o.?[0] == 40);
            }
            fn unions() void {
                var u: U = .{ .l = .{ 1, 2, 3 } };
                switch (u) {
                    .l => |a| {
                        u.l[0] = 80;
                        that(a[0] == 1 and u.l[0] == 80);
                        u = .{ .n = 5 };
                        that(a[2] == 3 and u.n == 5);
                    },
                    .n => that(false),
                }
                u = .{ .l = .{ 4, 5, 6 } };
                const p = &u;
                const v: u8 = switch (p.*) {
                    .l => |a| blk: {
                        p.l[1] = 81;
                        break :blk a[1];
                    },
                    .n => 0,
                };
                that(v == 5 and u.l[1] == 81);
            }
            fn globals() void {
                if (held) |a| {
                    held = null;
                    that(a[2] == 3);
                } else that(false);
                that(held == null and @sizeOf(@TypeOf(held)) == 4);
                change(&held);
                const k = held;
                held.?[1] = 9;
                that(k.?[1] == 41 and held.?[1] == 9 and held.?[2] == 42);
                D.o.?[1] += 1;
                that(D.o.?[0] == 300 and D.o.?[1] == 3);
                that(short.?[1] == 6 and short.?.len == 2);
                if (fixed) |r| that(r[1][1] == 4 and r[0][0] == 1) else that(false);
                held = null;
                const a = held orelse [_]u8{ 1, 2, 3 };
                that(a[1] == 2);
            }
            pub fn main() u8 {
                captured();
                unwrapped();
                unions();
                globals();
                return verdict();
            }
            """),
        ("payload_wherever_it_is", ZigPlacePrograms.That + """
            const I = struct { v: u8 = 1, w: u16 = 2 };
            const S = struct { a: u8 = 1, o: ?u8 = 4, i: ?I = .{ .v = 5 }, l: [3]u8 = .{ 1, 2, 3 } };
            const U = union(enum) { s: S, n: u8 };
            var list = [_]S{ .{}, .{ .a = 2 }, .{ .a = 3 } };
            var calls: u8 = 0;
            fn next() usize {
                calls += 1;
                return calls;
            }
            fn at(k: usize) *S {
                calls += 1;
                return &list[k];
            }
            fn all() []S {
                return &list;
            }
            fn maybe(k: usize) ?*S {
                return if (k < 3) &list[k] else null;
            }
            fn tried(k: usize) !*S {
                return if (k < 3) &list[k] else error.TooBig;
            }
            fn same(p: *[3]u8) *[3]u8 {
                return p;
            }
            fn elements() void {
                if (list[next()].o) |*x| x.* = 9;
                that(calls == 1 and list[1].o.? == 9 and list[2].o.? == 4);
                if (list[next()].i) |*x| {
                    x.v = 8;
                    x.w += 1;
                }
                that(calls == 2 and list[2].i.?.v == 8 and list[2].i.?.w == 3);
                list[2].i = null;
                if (list[2].i) |*x| x.v = 1 else list[2].a = 40;
                that(list[2].a == 40 and list[2].i == null);
                const s: []S = list[1..];
                if (s[0].o) |*x| x.* += 1;
                that(list[1].o.? == 10);
            }
            fn returned() void {
                calls = 0;
                if (at(0).o) |*x| x.* += 3;
                that(calls == 1 and list[0].o.? == 7);
                at(0).o.? += 1;
                that(calls == 2 and list[0].o.? == 8);
                if (all()[0].i) |*x| x.w = 300;
                all()[0].i.?.v = 6;
                that(list[0].i.?.w == 300 and list[0].i.?.v == 6);
                if (maybe(0).?.o) |*x| x.* = 1;
                maybe(0).?.l[1] = 50;
                that(list[0].o.? == 1 and list[0].l[1] == 50);
            }
            fn picked(k: usize) void {
                var spare: S = .{};
                if ((if (k == 1) &spare else &list[0]).o) |*x| x.* = 70;
                that(spare.o.? == 70 and list[0].o.? == 1);
                (maybe(9) orelse &spare).i.?.v = 71;
                (tried(9) catch &spare).l[0] = 72;
                (maybe(k) orelse &spare).l[0] = 73;
                that(spare.i.?.v == 71 and spare.l[0] == 72 and list[1].l[0] == 73);
                (if (k == 1) spare.l else list[0].l)[2] = 74;
                same(&spare.l)[1] = 75;
                same(&list[0].l)[k] += 1;
                that(spare.l[2] == 74 and spare.l[1] == 75 and list[0].l[1] == 51);
            }
            fn held() void {
                var u: U = .{ .s = .{} };
                if (u.s.o) |*x| x.* = 20;
                switch (u) {
                    .s => |*s| {
                        s.o.? += 1;
                        if (s.i) |*x| x.v = 22;
                    },
                    .n => {},
                }
                that(u.s.o.? == 21 and u.s.i.?.v == 22);
                for (&list) |*s| s.o.? = s.a;
                that(list[2].o.? == 40);
                for (&list) |*s| {
                    if (s.o) |*x| x.* +|= 250;
                }
                that(list[0].o.? == 251 and list[2].o.? == 255);
            }
            pub fn main() u8 {
                elements();
                returned();
                picked(1);
                held();
                return verdict();
            }
            """),
        ("payload_beside_a_tuple", ZigPlacePrograms.That + """
            const T = struct { u8, u16, *u8 };
            const H = struct { t: T, n: u8 };
            var x: u8 = 1;
            var y: u8 = 2;
            var g: T = .{ 1, 2, &x };
            fn inc(p: *u8) void {
                p.* += 7;
            }
            fn both(p: *T) void {
                p[0] += 1;
                inc(&p[0]);
                inc(&p.@"0");
            }
            fn turn(p: **u8) void {
                p.* = &y;
            }
            pub fn main() u8 {
                var t: T = .{ 1, 2, &x };
                inc(&t[0]);
                that(t[0] == 8);
                const p = &t[1];
                p.* = 500;
                t[1] += 1;
                that(t[1] == 501 and p.* == 501);
                inc(&g[0]);
                that(g[0] == 8);
                var h: H = .{ .t = t, .n = 1 };
                inc(&h.t[0]);
                both(&h.t);
                that(h.t[0] == 30 and t[0] == 8);
                t[2].* = 5;
                that(x == 5);
                t[2] = &y;
                t[2].* += 5;
                that(y == 7 and x == 5);
                const q = &t[2];
                q.*.* += 1;
                q.* = &x;
                t[2].* += 1;
                that(y == 8 and x == 6);
                turn(&g[2]);
                g[2].* = 9;
                that(y == 9 and x == 6);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
