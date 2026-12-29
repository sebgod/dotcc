#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of which type a value has, and as what a place takes one of another type: a number beside an
/// <c>f32</c>, which is an <c>f32</c>; what an operator makes of bools, which is a <c>bool</c>; a number in a branch, which
/// has the place's type whatever its own is; a slice as a pointer to many or to an array (GH #553); constant data, which only
/// a place that does not write takes (GH #541); a tag as its union (GH #508); a tuple as an array (GH #542); a string,
/// which is a pointer to its bytes for whom it is handed on to as well (GH #597). Run by <see cref="ZigOptionalRunTests"/> and
/// compared with zig by the <c>place_*</c> rows of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are
/// written, and returns 200 when all are right, else the number of the first wrong one. What a place does not take is refused,
/// which <c>ZigCoercionTests</c> checks.</summary>
public static class ZigPlacePrograms
{
    /// <summary>What every program checks a value with.</summary>
    internal const string That = """
        var seen: u8 = 0;
        var wrong: u8 = 0;
        fn that(ok: bool) void {
            seen += 1;
            if (!ok and wrong == 0) wrong = seen;
        }
        fn verdict() u8 {
            return if (wrong == 0) 200 else wrong;
        }

        """;

    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("place_float_beside_a_number", That + """
            const gain = 0.7;
            const tau = 2.0 * 3.14159265358979323846;
            const wide: f64 = 0.7;
            const Limit = struct {
                const wide: f64 = 0.7;
                const plain = 0.7;
                const narrow: f32 = 0.7;
            };
            const V = struct {
                x: f32,
                o: ?f32 = null,
                fn scaled(v: V, by: f32) V {
                    return .{ .x = v.x * by * 0.1, .o = v.x / 0.3 };
                }
            };
            fn bits(x: f32) u32 {
                return @bitCast(x);
            }
            fn third(x: f32) f32 {
                return x * 0.1 + x / 0.3;
            }
            fn pick(x: f32) f32 {
                return if (x < 0.1) 0.1 else x * 0.9;
            }
            fn mix(comptime T: type, a: T, b: T) T {
                return a + (b - a) * 0.1 + 0.3;
            }
            fn times(x: f32, by: anytype) f32 {
                return x * by;
            }
            fn wide_times(x: f32, by: anytype) f64 {
                return x * by;
            }
            fn holds(x: f32) bool {
                return x == 0.1 and x * 3.3 - 0.7 == x * @as(f32, 3.3) - @as(f32, 0.7);
            }
            fn steps(n: u8) f32 {
                var s: f32 = 0;
                var i: u8 = 0;
                while (i < n) : (i += 1) s += 0.1;
                return s;
            }
            const Mode = enum { slow, fast };
            const mode: Mode = .fast;
            const config = .{ .scale = 0.7, .steps = 3 };
            pub fn main() u8 {
                var k: u8 = 1;
                var x: f32 = 3.3;
                var d: f64 = 9007199254740992;
                var q: f128 = 0.1;
                _ = .{ &k, &x, &d, &q };
                const tenth: f32 = 0.1;
                // The constant is the `f32` nearest to it, and so is the product.
                const a: f32 = x * 0.1;
                that(bits(a) == 1051260355 and a == x * tenth and @TypeOf(x * 0.1) == f32);
                that(bits(x * -0.1) == 3198744003);
                that(bits(third(x)) == 1094010797);
                that(pick(x) == x * @as(f32, 0.9) and pick(0.05) == tenth);
                that(mix(f32, 1.1, 2.2) == @as(f32, 1.1) + (@as(f32, 2.2) - @as(f32, 1.1)) * tenth + @as(f32, 0.3));
                that(mix(f64, 1.1, 2.2) == @as(f64, 1.1) + (@as(f64, 2.2) - @as(f64, 1.1)) * @as(f64, 0.1) + @as(f64, 0.3));
                const v = (V{ .x = x }).scaled(1.1);
                that(v.x == x * @as(f32, 1.1) * tenth and v.o.? == x / @as(f32, 0.3));
                const e = [2]f32{ x * 0.1, 0.1 * x };
                that(e[0] == a and e[1] == a);
                var s: f32 = 0;
                for (e) |n| s += n * 0.7;
                that(s == a * @as(f32, 0.7) + a * @as(f32, 0.7));
                s = if (k == 1) x * 0.1 else 0.7;
                that(s == a);
                s = switch (k) {
                    2 => x,
                    else => x * tau,
                };
                that(s == x * @as(f32, tau));
                const o: ?f32 = if (k == 2) x else null;
                that((o orelse x * 0.1) == a);
                const n = if (k == 2) x else -0.7;
                that(@TypeOf(n) == f32 and n == @as(f32, -0.7));
                // So is one that is compared, by itself or under its name.
                x = 12.34;
                that(x == 12.34 and 12.34 == x and !(x != 12.34) and !(x < 12.34) and x <= 12.34);
                x = 0.7;
                that(x == gain and x == Limit.plain and x == Limit.narrow and x >= 0.7 and !(x > 0.7));
                // Or one that hides in a part of a constant, was settled by the compiler, or is given to an `anytype`.
                const local = .{ 0.7, 3 };
                const computed = comptime 0.1 * 7.0;
                const settled = switch (mode) {
                    .slow => 0.1,
                    .fast => 0.7,
                };
                x = 3.3;
                const want = x * @as(f32, 0.7);
                that(x * config.scale == want and x * local[0] == want and x * computed == want and x * settled == want);
                that(times(x, 0.7) == want and times(x, gain) == want and times(x, -0.1) == x * -tenth and wide_times(x, 0.7) == want);
                that(wide_times(x, wide) == @as(f64, x) * 0.7);
                x = 0.7;
                // The compiler computes the same.
                that(holds(tenth) and comptime holds(0.1));
                const known = comptime steps(10);
                that(known == steps(k * 10) and bits(known) == 1065353217);
                // What has a type of its own keeps it.
                that(x != wide and x != Limit.wide and x != @as(f64, 0.7) and @TypeOf(x * wide) == f64);
                that(x * Limit.wide == @as(f64, x) * 0.7);
                that(@min(x, 0.9) == x and @max(x, gain) == x and @max(-0.1, x * 0.1) == x * tenth);
                that(@min(d, 0.5) == 0.5 and @max(d, 1) == d);
                that(@divTrunc(x, 0.2) == 3 and @divFloor(-x, 0.2) == -4 and @divTrunc(-d, 2) == -4503599627370496);
                // An integer beside a float is one too, however large.
                that(d == 1 << 53 and d + 1 == 1 << 53 and x < 1 << 40 and d < 1 << 60);
                that(q == 0.1 and q != @as(f64, 0.1) and q * 3 > (0.1 + 0.1));
                return verdict();
            }
            """),
        ("place_bool_of_an_operator", That + """
            fn is(x: anytype) bool {
                return @TypeOf(x) == bool and x;
            }
            fn same(x: anytype) @TypeOf(x) {
                return x;
            }
            fn all(k: u8) bool {
                return (k == 1) & (k < 3) | (k == 5);
            }
            fn first(t: anytype) u8 {
                return if (@TypeOf(t[0]) == bool and t[0]) t[1] else 0;
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const a = k == 1;
                that(is(a) and is(k == 1) and is(!(k == 2)) and is(k == 1 and k < 3) and is((k < 5)) and same(k == 1));
                that(is(a & (k < 3)) and is(a | (k == 9)) and is(a ^ (k == 2)) and is(~(k == 2)));
                const b: bool = a & (k < 3);
                const c: bool = a ^ (k == 1);
                const d: ?bool = a | c;
                that(b and !c and d.? and all(k) and !all(4));
                var e = k == 1;
                e &= k < 3;
                e ^= k == 9;
                e |= k == 7;
                that(e and @TypeOf(e) == bool and @TypeOf(!e) == bool and @TypeOf(~e) == bool);
                const t = .{ k == 1, k + 4 };
                that(@TypeOf(t[0]) == bool and t[0] and first(t) == 5 and first(.{ k < 3, k }) == 1);
                that(is(if (k == 1) k == 1 else k == 2) and is(switch (k) {
                    1 => k < 3,
                    else => false,
                }));
                that(@intFromBool((k == 1) & (k < 3)) == 1 and @intFromBool(a) + @as(u8, @intFromBool(k == 2)) == 1);
                if ((k == 1) & (k < 3)) that(true) else that(false);
                return verdict();
            }
            """),
        ("place_number_in_a_branch", That + """
            fn small(k: u8) u8 {
                return k + 10;
            }
            fn large(k: u8) u32 {
                return @as(u32, k) * 70000;
            }
            fn below(k: u8) i8 {
                return @as(i8, @intCast(k)) - 9;
            }
            fn half(k: u8) f32 {
                return @as(f32, @floatFromInt(k)) / 2;
            }
            fn first(k: u8) u32 {
                return if (k == 1) small(k) else 70000;
            }
            fn second(k: u8) u32 {
                return if (k == 1) 70000 else small(k);
            }
            fn both(k: u8) u32 {
                return if (k == 1) small(k) else large(k);
            }
            fn union_(k: u8) anyerror!u32 {
                return if (k == 1) small(k) else large(k);
            }
            fn take(n: u32) u32 {
                return n;
            }
            const S = struct { n: u32, o: ?u32 = null, i: i16 = 0 };
            fn check(k: u8) void {
                const one = k == 1;
                that(first(k) == if (one) @as(u32, 11) else 70000);
                that(second(k) == if (one) @as(u32, 70000) else 12);
                const want: u32 = if (one) 11 else 140000;
                that(both(k) == want);
                that((union_(k) catch 0) == want);
                const a: u32 = if (one) small(k) else large(k);
                that(a == want);
                const b: ?u32 = if (one) small(k) else large(k);
                that(b.? == want);
                const c: u32 = switch (k) {
                    1 => small(k),
                    else => large(k),
                };
                that(c == want);
                const d: u32 = blk: {
                    if (one) break :blk small(k);
                    break :blk large(k);
                };
                that(d == want);
                that(take(if (one) small(k) else large(k)) == want);
                const s = S{ .n = if (one) small(k) else large(k), .o = if (one) small(k) else large(k), .i = if (one) below(k) else small(k) };
                that(s.n == want and s.o.? == want and s.i == if (one) @as(i16, -8) else 12);
                var v: u32 = 0;
                v = if (one) small(k) else large(k);
                that(v == want);
                v += if (one) small(k) else large(k);
                that(v == want * 2);
                const e: i32 = if (one) below(k) else small(k);
                that(e == if (one) @as(i32, -8) else 12);
                const f: f64 = if (one) half(k) else small(k);
                that(f == if (one) @as(f64, 0.5) else 12);
                const g: f64 = if (one) 0.1 else half(k);
                that(g == if (one) @as(f64, 0.1) else 1);
                const list = [_]u32{ if (one) small(k) else large(k), 5 };
                that(list[0] == want and list[1] == 5);
                const h = if (one) small(k) else large(k);
                that(@TypeOf(h) == u32 and h == want);
                const i = if (one) below(k) else @as(i16, 300);
                that(@TypeOf(i) == i16 and i == if (one) @as(i16, -8) else 300);
                const j = if (one) @as(i8, 7) else @as(u16, k) + 500;
                that(@TypeOf(j) == u16 and j == if (one) @as(u16, 7) else 502);
            }
            pub fn main() u8 {
                check(1);
                check(2);
                return verdict();
            }
            """),
        ("place_slice_as_a_pointer", That + """
            fn second(p: [*:0]const u8) u8 {
                return p[1];
            }
            fn many(p: [*]const u8, n: usize) u8 {
                return p[n];
            }
            fn three(p: *const [3]u8) u8 {
                return p[0] + p[2];
            }
            fn text(k: u8) [:0]const u8 {
                return if (k == 1) "abc" else "vwxyz";
            }
            fn maybe(k: u8) ?[:0]const u8 {
                return if (k == 1) "abc" else null;
            }
            fn result(k: u8) anyerror![:0]const u8 {
                return if (k == 1) "abc" else error.Bad;
            }
            fn returned(k: u8) [*:0]const u8 {
                return text(k);
            }
            fn united(k: u8) anyerror![*:0]const u8 {
                return text(k);
            }
            const S = struct { p: [*:0]const u8, o: ?[*:0]const u8 = null };
            var store = [_]u8{ 1, 2, 3, 4, 5, 6, 7, 8 };
            fn check(k: u8) void {
                const one = k == 1;
                const p: [*:0]const u8 = text(k);
                that(p[1] == if (one) @as(u8, 'b') else 'w');
                that(second(text(k)) == p[1] and returned(k)[1] == p[1]);
                const u = united(k) catch return that(false);
                that(u[1] == p[1]);
                const a: [*:0]const u8 = maybe(k) orelse "de";
                that(a[1] == if (one) @as(u8, 'b') else 'e');
                const b: [*:0]const u8 = result(k) catch "fgh";
                that(b[1] == if (one) @as(u8, 'b') else 'g');
                const c: ?[*:0]const u8 = if (one) text(k) else null;
                that(if (c) |x| x[1] == 'b' else !one);
                const d: [*:0]const u8 = if (one) text(k) else "jkl";
                that(d[1] == if (one) @as(u8, 'b') else 'k');
                const s = S{ .p = text(k), .o = text(k) };
                that(s.p[1] == p[1] and s.o.?[1] == p[1]);
                // a slice whose bounds are known is a pointer to an array
                const cut = store[1..4];
                that(three(store[1..4]) == 6 and three(cut) == 6);
                that(many(store[2..5], 1) == 4 and many(cut, 2) == 4);
                const e: [*]u8 = store[0..2];
                e[1] = k + 10;
                that(store[1] == k + 10);
                store[1] = 2;
                const f: [3]u8 = store[3..6].*;
                that(f[0] == 4 and f[2] == 6);
                const g: @Vector(8, u8) = store[0..8].*;
                that(@reduce(.Add, g) == 36);
            }
            pub fn main() u8 {
                check(1);
                check(2);
                return verdict();
            }
            """),
        ("place_constant_data", That + """
            const S = struct {
                v: u8,
                arr: [3]u8 = .{ 1, 2, 3 },
                items: []u8 = &.{},
                fn data(self: *const S) []const u8 {
                    return &self.arr;
                }
                fn all(self: *S) []u8 {
                    return &self.arr;
                }
                fn there(self: ?S) u8 {
                    return if (self) |s| s.v else 0;
                }
                fn good(self: anyerror!S) u8 {
                    return (self catch return 0).v;
                }
            };
            const Made = union(enum) { s: S, n: u8 };
            const table = [_]u8{ 4, 5, 6, 7 };
            var store = [_]u8{ 7, 8, 9 };
            fn put(s: []u8, n: u8) u8 {
                s[0] = n;
                return s[0];
            }
            fn set(s: *S, n: u8) void {
                s.v = n;
            }
            fn sum(s: []const u8) u8 {
                var n: u8 = 0;
                for (s) |e| n += e;
                return n;
            }
            fn read(s: *const S) u8 {
                return s.v;
            }
            fn some(k: u8) anyerror![]u8 {
                return if (k == 9) error.Bad else store[0..k];
            }
            fn seen_as_const(k: u8) anyerror![]const u8 {
                return some(k);
            }
            fn chosen(k: u8) anyerror![]const u8 {
                return if (k == 1) some(k) else "abcd";
            }
            pub fn main() u8 {
                var a = [_]u8{ 1, 2, 3 };
                that(put(&a, 5) == 5 and a[0] == 5);
                that(put(a[1..], 6) == 6 and a[1] == 6);
                const p = &a;
                that(put(p, 7) == 7 and p[0] == 7);
                const q: []u8 = &a;
                that(put(q[2..], 8) == 8 and a[2] == 8);
                that(put(&store, 1) == 1 and put(store[1..], 2) == 2);
                var s = S{ .v = 1, .items = store[0..] };
                const r: *const S = &s;
                that(put(r.items, 3) == 3 and store[0] == 3);
                that(put(s.all(), 9) == 9 and sum(s.data()) == 14);
                set(&s, 4);
                that(read(&s) == 4 and read(&S{ .v = 6 }) == 6 and read(&.{ .v = 7 }) == 7);
                var list = [_]S{ .{ .v = 1 }, .{ .v = 2 } };
                for (&list) |*e| set(e, e.v + 10);
                that(list[0].v == 11 and list[1].v == 12);
                const fixed = [_]S{ .{ .v = 3 }, .{ .v = 4 } };
                var total: u8 = 0;
                for (&fixed) |*e| total += read(e);
                that(total == 7);
                var o: ?S = S{ .v = 3 };
                if (o) |*e| set(e, 8);
                that(o.?.v == 8);
                // what has no elements may be written to
                const none: []u8 = &.{};
                const empty: []u8 = "";
                that(none.len == 0 and empty.len == 0);
                // what is read may be constant
                that(sum(&table) == 22 and sum(table[1..3]) == 11 and sum(&a) == 21 and sum(&.{ 1, 2, 3 }) == 6);
                const m: [*]const u8 = &table;
                const w: [*]u8 = &a;
                const n: [*]const u8 = w;
                that(m[3] == 7 and n[1] == 6);
                const g = seen_as_const(2) catch &table;
                const h = seen_as_const(9) catch &table;
                that(@TypeOf(g) == []const u8 and sum(g) == 5 and h.len == 4);
                const i = chosen(1) catch &table;
                const j = chosen(2) catch &table;
                that(i[0] == 3 and i.len == 1 and j[1] == 'b' and j.len == 4);
                const t = if (a[0] == 7) @as([]u8, &a) else @as([]const u8, &table);
                that(@TypeOf(t) == []const u8 and t.len == 3);
                const c: []u8 = @constCast(sums());
                that(c.len == 4);
                // what a literal, a call or an operator makes where it stands is constant, and can be read
                var k: u8 = 1;
                _ = &k;
                const lit = &S{ .v = k + 4 };
                that(lit.v == 5 and read(lit) == 5 and read(&made(k)) == 1 and made(k).data()[2] == 3 and (S{ .v = k }).data()[1] == 2);
                that(sum(&[_]u8{ k, 2 }) == 3 and plus(&(k + 1)) == 3 and plus(&k) == 2);
                var bytes: u8 = 0;
                for ("ab") |*e| bytes += e.*;
                for ("ab", 0..) |*e, at| bytes +%= e.* + @as(u8, @intCast(at));
                that(bytes == 135);
                if (maybe(k)) |*e| that(read(e) == 1) else that(false);
                // a union that is no constant is written to through its capture
                var u: Made = if (k == 1) .{ .s = made(k) } else .{ .n = 1 };
                switch (u) {
                    .s => |*e| set(e, 6),
                    .n => |*e| e.* = 6,
                }
                that(u.s.v == 6);
                // a receiver goes where another argument does
                that(s.there() == 4 and s.good() == 4 and made(k).good() == 1 and r.there() == 4);
                return verdict();
            }
            fn sums() []const u8 {
                return &table;
            }
            fn made(k: u8) S {
                return .{ .v = k };
            }
            fn maybe(k: u8) ?S {
                return if (k == 1) made(k) else null;
            }
            fn plus(n: *const u8) u8 {
                return n.* + 1;
            }
            """),
        ("place_union_of_a_tag", That + """
            const Tag = enum { a, b, c };
            const U = union(Tag) { a: u32, b, c: void };
            const top = Tag.c;
            const Switch = enum { on, off };
            const V = union(Switch) { on, off };
            fn name(u: U) u8 {
                return switch (u) {
                    .a => |n| @intCast(n),
                    .b => 20,
                    .c => 30,
                };
            }
            fn made() U {
                return Tag.c;
            }
            fn maybe(k: u8) ?U {
                return if (k == 1) Tag.b else null;
            }
            fn result(k: u8) anyerror!U {
                if (k == 1) return Tag.b;
                return error.Bad;
            }
            fn on(v: V) bool {
                return switch (v) {
                    .on => true,
                    .off => false,
                };
            }
            pub fn main() u8 {
                const x: U = Tag.b;
                that(name(x) == 20);
                that(name(Tag.c) == 30 and name(made()) == 30);
                that(name(maybe(1).?) == 20 and maybe(2) == null);
                that(name(result(1) catch .{ .a = 1 }) == 20 and name(result(2) catch .{ .a = 1 }) == 1);
                const y: U = U.b;
                that(name(y) == 20 and y == U.b and x == Tag.b and y != Tag.c);
                var z: U = .{ .a = 7 };
                that(name(z) == 7 and z == U.a);
                z = Tag.c;
                that(name(z) == 30);
                var n: u8 = 2;
                _ = &n;
                const s = struct { u: U, n: u8 }{ .u = Tag.b, .n = 1 };
                that(name(s.u) == 20);
                // a tag that only the running program knows, where no variant carries anything
                var t: Switch = .off;
                _ = &t;
                const v: V = t;
                that(!on(v));
                t = .on;
                that(on(t));
                const g: Tag = z;
                that(g == .c and @intFromEnum(z) == 2);
                // a constant that names a tag is known
                const local = Tag.b;
                const h: U = local;
                const i: U = top;
                const j: U = if (n > 1) Tag.b else Tag.c;
                that(name(h) == 20 and name(i) == 30 and name(j) == 20);
                const o: ?Tag = z;
                that(o.? == .c);
                return verdict();
            }
            """),
        ("place_array_of_a_tuple_or_a_slice", That + """
            const Pair = struct { u8, u8 };
            fn total(a: [2]u16) u16 {
                return a[0] + a[1];
            }
            fn made(p: Pair) [2]u8 {
                return p;
            }
            fn meet(k: u8, p: Pair) u8 {
                const x = if (k == 1) [2]u8{ 5, 6 } else p;
                return x[0] * 10 + x[1];
            }
            fn lanes(v: @Vector(8, u16)) u16 {
                return @reduce(.Add, v);
            }
            const Held = struct { a: [2]u8, n: u8 };
            fn head(s: []const u8) error{Short}![2]u8 {
                if (s.len < 2) return error.Short;
                return s[0..2].*;
            }
            fn maybe(s: []const u8) ?[2]u8 {
                return if (s.len < 2) null else s[0..2].*;
            }
            fn tail(s: []const u8) [2]u8 {
                return s[1..3].*;
            }
            fn number(a: [2]u8) u8 {
                return a[0] * 10 + a[1];
            }
            pub fn main() u8 {
                var n: u8 = 3;
                _ = &n;
                const p: Pair = .{ n, 4 };
                const a: [2]u8 = p;
                that(a.len == 2 and a[0] == 3 and a[1] == 4);
                that(total(p) == 7);
                that(made(p)[1] == 4);
                var b: [2]u8 = undefined;
                b = p;
                that(b[0] == 3 and b[1] == 4);
                const o: ?[2]u8 = p;
                that(o.?[1] == 4);
                that(meet(1, p) == 56 and meet(2, p) == 34);
                const t: [2:0]u8 = p;
                that(t[1] == 4 and t[2] == 0);
                const c: [2]u8 = [2:7]u8{ n, 9 };
                that(c[0] == 3 and c[1] == 9);
                const small: @Vector(8, u8) = .{ 200, 200, 3, n, 5, 6, 7, 8 };
                that(lanes(small) == 432);
                // `buf[1..3].*` is an array
                var buf = [_]u8{ 1, 2, 3, 4 };
                that(number(head(&buf) catch return 99) == 12 and number(maybe(&buf).?) == 12 and maybe(buf[0..1]) == null);
                that(number(tail(&buf)) == 23 and number(buf[2..4].*) == 34);
                const f: [2]u8 = buf[1..3].*;
                const g = Held{ .a = buf[2..4].*, .n = 1 };
                const h: anyerror![2]u8 = buf[0..2].*;
                b = buf[1..3].*;
                const rows = [2][2]u8{ buf[0..2].*, buf[2..4].* };
                buf[2] = 9;
                that(number(f) == 23 and number(g.a) == 34 and number(b) == 23);
                that(number(h catch return 99) == 12 and rows[1][0] == 3);
                return verdict();
            }
            """),
        ("place_literal", That + """
            const Loc = struct { start: i32 = -1, n: u8 = 2 };
            const Holder = struct { a: ?Loc = null, b: ?Loc = .{} };
            const off = false;
            const on = !off;
            const more = 3 > 2;
            const T = enum { one, two };
            fn holder(a: Loc) Holder {
                return .{ .a = a };
            }
            fn start(a: ?Loc) i32 {
                return if (a) |l| l.start else 0;
            }
            fn flag(b: bool) u8 {
                return if (b) 1 else 0;
            }
            fn choice(b: bool) u8 {
                return switch (b) {
                    true => 5,
                    false => 6,
                };
            }
            fn count(k: u8) u8 {
                var n: u8 = 0;
                switch (k > 2) {
                    true => n += 1,
                    false => n += 2,
                }
                return n;
            }
            fn name(e: anyerror) [:0]const u8 {
                return @errorName(e);
            }
            fn text(e: anyerror) [*:0]const u8 {
                return @errorName(e);
            }
            pub fn main() u8 {
                var o: ?Loc = .{};
                _ = &o;
                const h = holder(o orelse .{});
                that(h.a.?.start == -1 and h.b.?.n == 2);
                that(start(.{}) == -1 and start(.{ .start = 5 }) == 5 and start(null) == 0);
                const z: [*:0]const u8 = &.{};
                that(z[0] == 0);
                const x: i32 = null orelse 1;
                const y: ?i32 = null orelse 2;
                that(x == 1 and y.? == 2);
                const a: bool = on;
                that(a and flag(on) == 1 and flag(!on) == 0 and flag(more) == 1);
                that(@TypeOf(on) == bool and @TypeOf(more) == bool);
                const n = name(error.FooBar);
                that(n.len == 6 and n[n.len] == 0 and text(error.Zed)[2] == 'd');
                var k: u8 = 3;
                _ = &k;
                const c = switch (k > 2) {
                    true => k,
                    false => 0,
                };
                that(c == 3 and choice(true) == 5 and choice(k == 4) == 6 and count(k) == 1 and count(1) == 2);
                const f: f32 = if (k > 2) 0.1 else 0.2;
                const g: u8 = 2.0;
                that(f == @as(f32, 0.1) and g == 2);
                return verdict();
            }
            """),
        // `&.{}` has the type of the place: an empty slice, an array of no elements, or a value whose fields have their
        // defaults (GH #583). Beside a slice, or an array behind a pointer, it is an empty slice. Where no type is wanted it is a
        // pointer to a tuple, as `&.{ 1, 2 }` is, which is read through.
        ("place_empty_literal", That + """
            const Options = struct {
                depth: u8 = 3,
                name: []const u8 = "none",
                tags: []const []const u8 = &.{},
                next: ?*const Options = null,
            };
            const Holder = struct {
                options: *const Options = &.{},
                text: [:0]const u8 = &.{},
                parts: *const [0]u8 = &.{},
                empty: *const [0:0]u8 = &.{},
            };
            const defaults: *const Options = &.{};
            const nothing: *const [0]u8 = &.{};
            var words: [2][]const u8 = .{ &.{}, "two" };
            fn depth(options: *const Options) u8 {
                return options.depth + @as(u8, @intCast(options.name.len));
            }
            fn count(items: []const []const u8) usize {
                return items.len;
            }
            fn made() *const Options {
                return &.{};
            }
            fn some(k: u8) []const u8 {
                return if (k == 1) &.{} else "abc";
            }
            fn text(k: u8, s: [:0]const u8) usize {
                const t = if (k == 1) &.{} else s;
                if (@TypeOf(t) != []const u8) return 99;
                return t.len;
            }
            fn numbers(k: u8, s: []u16) usize {
                const t = switch (k) {
                    1 => &.{},
                    else => s,
                };
                if (@TypeOf(t) != []const u16) return 99;
                return t.len;
            }
            fn maybe(k: u8, s: ?[]const u8) ?usize {
                const t = if (k == 1) &.{} else s;
                return if (t) |x| x.len else null;
            }
            fn length(of: anytype) usize {
                const s: []const u8 = of;
                return s.len;
            }
            fn elements(of: anytype) usize {
                return of.len;
            }
            fn sum(of: anytype) u8 {
                return of[0] + of.@"1";
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const h: Holder = .{};
                that(h.options.depth == 3 and h.options.name.len == 4 and h.options.next == null);
                that(h.text.len == 0 and h.text[h.text.len] == 0);
                that(h.parts.len == 0 and h.empty.len == 0 and h.empty[0] == 0);
                that(depth(&.{}) == 7 and depth(&.{ .depth = 1 }) == 5 and depth((&.{})) == 7);
                that(defaults.depth == 3 and nothing.len == 0 and made().tags.len == 0);
                that(count(&.{}) == 0 and count(&.{ "a", "b" }) == 2 and words[0].len == 0);
                const z: [:0]const u8 = &.{};
                const p: [*:0]const u8 = z.ptr;
                that(z.len == 0 and p[0] == 0);
                var o: ?*const Options = null;
                o = &.{};
                that(o.?.depth == 3);
                that(some(k).len == 0 and some(2).len == 3);
                that(text(k, "abcd") == 0 and text(2, "abcd") == 4);
                var pair = [_]u16{ 1, 2 };
                that(numbers(k, &pair) == 0 and numbers(3, &pair) == 2);
                that(maybe(k, "x").? == 0 and maybe(2, "xy").? == 2 and maybe(2, null) == null);
                that(length(&.{}) == 0 and length("abc") == 3);
                that(elements(&.{}) == 0 and elements(&.{ 1, true, "x" }) == 3 and sum(&.{ k, 2 }) == 3);
                return verdict();
            }
            """),
        // C# has a `bool` of its own, which is no number, and what the runtime answers is one (GH #535).
        ("place_bool_beside_a_bool", "const std = @import(\"std\");\n" + That + """
            const on = true;
            fn odd(n: u8) bool {
                return n % 2 == 1;
            }
            fn maybe(n: u8) ?bool {
                return if (n > 5) null else n > 2;
            }
            pub fn main() u8 {
                var k: u8 = 3;
                _ = &k;
                var a = k == 3;
                const n: ?u8 = if (k == 3) null else k;
                that(a == true and a != false and true == a and (a == on));
                that(@intFromBool(true) == 1 and @intFromBool(false) == 0 and @intFromBool(on) == 1);
                that(@as(u8, @intFromBool(k == 3)) + 1 == 2 and @intFromBool(n == null) == 1);
                that((k == 3) == (k > 2) and (k == 3) != (k > 3) and (k == 4) == false);
                that(std.mem.eql(u8, "ab", "ab") == true and std.mem.eql(u8, "ab", "ac") == false);
                that(std.mem.eql(u8, "ab", "ab") == odd(k) and odd(k) != std.mem.eql(u8, "a", "b"));
                that(@intFromBool(std.mem.eql(u8, "ab", "ab")) == 1);
                that((n == null) == true and (n != null) == false and (n == null) == a);
                that(maybe(3) == true and maybe(1) == false and maybe(9) != true and (maybe(9) == null) == true);
                a ^= true;
                that(!a);
                a = a != true;
                that(a);
                a &= false;
                that(a == false);
                a |= std.mem.eql(u8, "x", "x");
                that(a);
                a ^= n == null;
                that(!a and a == !true);
                return verdict();
            }
            """),
        ("place_string_handed_on", That + """
            var result: []const u8 = "wrong";
            var zed: [:0]const u8 = "";
            var many: [*:0]const u8 = "";
            const S = struct { s: []const u8, n: usize };
            const top = "file";
            const C = struct {
                const s = "cont";
            };
            fn stored(x: anytype) void {
                result = x;
                zed = x;
                many = x;
            }
            fn storedBy(x: anytype) void {
                stored(x);
            }
            fn field(x: anytype) S {
                return .{ .s = x, .n = x.len };
            }
            fn fieldOf(x: anytype) S {
                return field(x);
            }
            fn same(x: anytype) @TypeOf(x) {
                return x;
            }
            fn copied(x: anytype) []const u8 {
                const y = x;
                return same(y);
            }
            fn maybe(x: anytype) ?[]const u8 {
                return x;
            }
            fn element(x: anytype) []const u8 {
                return x[0];
            }
            fn inTuple(x: anytype) []const u8 {
                return element(.{ x, 1 });
            }
            fn last(x: anytype) u8 {
                return x[x.len - 1] + x[x.len];
            }
            fn len(comptime T: type) usize {
                return @typeInfo(@typeInfo(T).pointer.child).array.len;
            }
            fn Pair(comptime T: type) type {
                return struct { a: T, b: T };
            }
            fn is(comptime T: type, x: anytype) bool {
                return @TypeOf(x) == T;
            }
            // Writes over the stack that the functions above had.
            fn others() u32 {
                var a: [64]u8 = @splat(5);
                _ = &a;
                var s: u32 = 0;
                for (a) |x| s += x;
                return s;
            }
            fn text(s: []const u8, want: []const u8) bool {
                if (s.len != want.len) return false;
                for (s, want) |a, b| {
                    if (a != b) return false;
                }
                return true;
            }
            pub fn main() u8 {
                storedBy("string");
                const a = copied("hello");
                const b = fieldOf("abc");
                const c = inTuple("tuple");
                that(others() == 320);
                that(text(result, "string") and zed.len == 6 and zed[6] == 0 and many[2] == 'r');
                that(text(a, "hello") and text(b.s, "abc") and b.n == 3 and text(c, "tuple"));
                that(text(maybe(same("xyz")).?, "xyz") and last(same("q")) == 'q');
                const s = "ab";
                const l = [_]u8{ 1, 2 };
                that(@TypeOf(s) == *const [2:0]u8 and @TypeOf("ab") == @TypeOf(s) and @TypeOf(s.*) == [2:0]u8);
                that(is(*const [2:0]u8, s) and is(*const [2]u8, &l) and is([]const u8, @as([]const u8, "x")) and !is([]const u8, s));
                that(len(@TypeOf(top)) == 4 and len(@TypeOf(C.s)) == 4 and len(@TypeOf("")) == 0 and same("hello").len == 5);
                var v: @TypeOf(s) = "cd";
                _ = &v;
                const p: Pair(@TypeOf("xyz")) = .{ .a = "uvw", .b = "rst" };
                const m = [_]@TypeOf(s){ "gh", "ij" };
                that(v[1] == 'd' and text(p.a, "uvw") and p.b[3] == 0 and text(m[1], "ij"));
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
