#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of an array in a tuple (GH #607): it lies in the tuple, so a copy of the tuple is one of the array,
/// a returned tuple takes it along, and what is read out of it is a value. It is a place as well, which is stored to, sliced
/// and walked where it lies. A string in a tuple is a pointer to its bytes. Run by <see cref="ZigOptionalRunTests"/> and compared
/// with zig by the <c>tuple_*</c> rows of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are written,
/// and returns 200 when all are right, else the number of the first wrong one.</summary>
public static class ZigTuplePrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("tuple_array_is_a_value", ZigPlacePrograms.That + """
            const T = struct { [2]u8, u8 };
            const S = struct { t: T, n: u8 };
            const U = union(enum) { t: T, n: u8 };
            const Deep = struct { T, [2][2]u8, [2]T };
            const Wide = struct { u8, u8, u8, u8, u8, u8, u8, [2]u8, [2]u16 };
            const K = struct {
                var t: T = .{ .{ 4, 5 }, 6 };
                fn next() T {
                    t[0][0] += 1;
                    return t;
                }
            };
            var g: T = .{ .{ 1, 2 }, 3 };
            threadlocal var own: T = .{ .{ 1, 2 }, 3 };
            fn make(k: u8) T {
                return .{ .{ k, k + 1 }, k + 2 };
            }
            fn maybe(k: u8) ?T {
                return if (k == 0) null else make(k);
            }
            fn either(k: u8) error{Zero}!T {
                if (k == 0) return error.Zero;
                return .{ .{ k, 2 }, 3 };
            }
            fn first(t: T) [2]u8 {
                return t[0];
            }
            fn turned(t: T) T {
                return .{ .{ t[0][1], t[0][0] }, t[1] };
            }
            fn both(a: anytype, b: anytype) struct { @TypeOf(a), @TypeOf(b) } {
                return .{ a, b };
            }
            fn results(k: u8) u32 {
                const a = make(k);
                const b = make(k + 3);
                const c = first(b);
                const d = turned(turned(turned(a)));
                const e = maybe(k + 4) orelse return 0;
                const f = either(k + 5) catch return 0;
                return @as(u32, a[0][0]) + a[0][1] * @as(u32, 10) + b[0][0] * @as(u32, 100) + c[1] * @as(u32, 1000) +
                    d[0][0] * @as(u32, 10000) + e[0][0] * @as(u32, 100000) + f[0][0] * @as(u32, 1000000);
            }
            fn copies(k: u8) u32 {
                var t = make(k);
                const c = t;
                const d = t[0];
                var e: T = undefined;
                e = t;
                const h: S = .{ .t = t, .n = 1 };
                const l = [_]T{ t, make(k + 1), t };
                const o: ?T = t;
                const u: U = .{ .t = t };
                const x, const n = t;
                const p = &t;
                const q = p.*;
                t[0][0] = 9;
                p[0][1] = 8;
                return @as(u32, c[0][0]) + d[0] + e[0][0] + h.t[0][0] + l[2][0][0] + o.?[0][0] + u.t[0][0] + x[0] + n + q[0][0] +
                    c[0][1] + @as(u32, t[0][0]) * 100 + t[0][1];
            }
            fn stores(k: u8) u32 {
                var a = make(k);
                var b = make(k + 2);
                a = b;
                b[0][0] = 40;
                a[0][1] += 1;
                var c = b[0];
                b[0] = .{ 7, 8 };
                c[1] += a[0][0];
                a[0] = c;
                c[0] = 1;
                var x: [2]u8 = .{ 0, 0 };
                x, const n = a;
                a[0][0] = 2;
                return @as(u32, x[0]) * 100 + x[1] + n + b[0][1] + a[0][0] + c[0];
            }
            fn deep(k: u8) u32 {
                var t: Deep = .{ make(k), .{ .{ k, 5 }, .{ 6, k } }, .{ make(k + 1), make(k + 2) } };
                const c = t;
                const row = t[1][0];
                const last = t[2][1];
                t[1][0][0] = 9;
                t[0][0] = t[1][1];
                t[2][1][0][1] = 50;
                t[1][1] = .{ 0, 0 };
                return @as(u32, t[0][0][0]) * 10 + t[0][0][1] + row[0] + c[1][0][0] + c[1][1][0] + c[0][0][1] + last[0][1] + t[1][0][0] * @as(u32, 100);
            }
            fn wide(k: u8) u32 {
                var t: Wide = .{ 1, 2, 3, 4, 5, 6, 7, .{ k, 9 }, .{ 300, k } };
                const c = t;
                t[7][0] = 50;
                t[8][1] = 60;
                _, _, _, _, _, _, const six, const seven, const eight = c;
                return c[7][0] + c[8][0] + six + seven[1] + eight[1] + t[7][0] + t[8][1];
            }
            pub fn main() u8 {
                that(results(1) == 6525421);
                that((comptime results(1)) == 6525421);
                that(copies(1) == 922);
                that((comptime copies(1)) == 922);
                that(stores(1) == 4023);
                that((comptime stores(1)) == 4023);
                that(deep(1) == 975);
                that(wide(8) == 442);
                that((comptime wide(8)) == 442);
                const a = K.next();
                const b = K.next();
                that(a[0][0] == 5 and b[0][0] == 6);
                const c = g;
                g[0][0] = 7;
                own[0][0] = 8;
                const d = own;
                own[0][0] = 9;
                that(c[0][0] == 1 and g[0][0] == 7 and d[0][0] == 8 and own[0][0] == 9);
                const p = both(a[0], make(3));
                that(p[0][0] == 5 and p[1][0][1] == 4);
                that(maybe(0) == null);
                that((either(0) catch make(6))[0][1] == 7);
                return verdict();
            }
            """),
        ("tuple_array_is_a_place", ZigPlacePrograms.That + """
            const T = struct { [3]u8, u8 };
            const N = union(enum) { n: u8, m: [2]u8 };
            const P = struct {
                d: struct { [3]u8, u8 },
                fn set(self: *P, i: usize, v: u8) void {
                    self.d[0][i] = v;
                }
                fn data(self: *const P) []const u8 {
                    return &self.d[0];
                }
            };
            fn sum(s: []const u8) u32 {
                var r: u32 = 0;
                for (s) |x| r = r * 10 + x;
                return r;
            }
            fn put(p: *T) void {
                p[0][1] = 8;
                p.*[0][0] = 6;
            }
            fn point(t: *T) *[3]u8 {
                return &t[0];
            }
            fn stores(k: u8) u32 {
                var t: T = .{ .{ k, 2, 3 }, 4 };
                put(&t);
                const q = &t[0];
                q[0] += 1;
                const s: []u8 = &t[0];
                s[2] += 1;
                for (&t[0]) |*x| x.* -= 1;
                for (t[0][1..]) |*x| x.* -= 1;
                point(&t)[2] += 5;
                const e = &t[0][1];
                e.* += 2;
                return sum(&t[0]) * 1000 + sum(t[0][1..]);
            }
            fn walked(k: u8) u32 {
                var t: T = .{ .{ k, 2, 3 }, 3 };
                var s: u32 = 0;
                for (t[0], 0..) |x, i| {
                    t[0][2 - i] = 7;
                    s = s * 10 + x;
                }
                inline for (t[0]) |x| {
                    t[0][2] = 4;
                    s = s * 10 + x;
                }
                return s * 1000 + sum(&t[0]);
            }
            fn filled(k: u8) u32 {
                var t: T = undefined;
                t[0] = .{ k, 5, 6 };
                t[1] = 2;
                t[0][1] += 1;
                var o: ?T = t;
                o.?[0][1] = 9;
                if (o) |*p| p[0][0] = 5;
                return sum(&t[0]) * 1000 + sum(&o.?[0]);
            }
            fn moved(k: u8) u32 {
                var t: struct { [4]u8, [3:0]u8 } = .{ .{ k, 2, 3, 4 }, .{ 65, 66, 67 } };
                const c = t;
                @memset(&t[0], 9);
                @memcpy(t[0][0..2], c[0][2..4]);
                t[1][1] = 90;
                const z: [:0]const u8 = &t[1];
                return sum(&t[0]) * 1000 + z[1] + z[z.len] + c[1][1];
            }
            fn captured(k: u8) u32 {
                var t: struct { ?u8, N, ?[2]u8 } = .{ k, .{ .m = .{ k, 2 } }, .{ 3, k } };
                if (t[0]) |*x| x.* += 4;
                switch (t[1]) {
                    .n => {},
                    .m => |*m| m[0] = 7,
                }
                if (t[2]) |*x| x[1] = 9;
                const p = &t;
                if (p[0]) |*x| x.* += 1;
                return sum(&.{ t[0].?, t[1].m[0], t[1].m[1], t[2].?[0], t[2].?[1] });
            }
            fn method(k: u8) u32 {
                var p: P = .{ .d = .{ .{ k, k, k }, k } };
                const c = p.d;
                p.set(1, 9);
                return sum(p.data()) * 1000 + sum(&c[0]);
            }
            pub fn main() u8 {
                that(stores(1) == 687087);
                that(walked(1) == 123777774);
                that((comptime walked(1)) == 123777774);
                that(filled(4) == 466596);
                that((comptime filled(4)) == 466596);
                that(moved(1) == 3499156);
                that(captured(1) == 67239);
                that(method(2) == 292222);
                return verdict();
            }
            """),
        ("tuple_array_of_a_constant", ZigPlacePrograms.That + """
            const T = struct { [3]u8, u8 };
            const top: T = .{ .{ 5, 6, 7 }, 2 };
            const part = top[0];
            const inner: struct { T, u8 } = .{ top, 9 };
            const cut = inner[0][0][1..];
            const C = struct {
                const t: T = .{ .{ 5, 6, 7 }, 2 };
                const table = [_]T{ .{ .{ 1, 2, 3 }, 1 }, .{ .{ 4, 5, 6 }, 2 } };
            };
            const made = blk: {
                var t: struct { [3]u8, u8 } = .{ .{ 0, 0, 0 }, 9 };
                for (&t[0], 0..) |*x, i| x.* = @intCast(i * 2);
                break :blk t;
            };
            fn slice() []const u8 {
                const t: T = .{ .{ 1, 2, 3 }, 4 };
                return t[0][1..];
            }
            fn array() *const [3]u8 {
                const t: T = .{ .{ 5, 6, 7 }, 4 };
                return &t[0];
            }
            fn whole() *const T {
                const t: T = .{ .{ 8, 9, 10 }, 4 };
                return &t;
            }
            fn element(k: usize) *const u8 {
                return &C.t[0][k];
            }
            fn row() []const u8 {
                return C.table[1][0][1..];
            }
            // Writes over the stack that the functions above had.
            fn others() u32 {
                var a: [64]u8 = @splat(5);
                _ = &a;
                var s: u32 = 0;
                for (a) |x| s += x;
                return s;
            }
            fn find(n: u8) ?T {
                for (C.table) |t| {
                    if (t[1] == n) return t;
                }
                return null;
            }
            pub fn main() u8 {
                const a = slice();
                const b = array();
                const c = whole();
                const d = element(2);
                const e = row();
                that(others() == 320);
                that(a.len == 2 and a[0] == 2 and a[1] == 3);
                that(b[0] == 5 and b[2] == 7);
                that(c[0][1] == 9 and c[1] == 4);
                that(d.* == 7);
                that(e[0] == 5 and e[1] == 6);
                that(slice().ptr == a.ptr and array() == b and element(2) == d);
                var k: usize = 1;
                _ = &k;
                that(C.t[0][k] == 6 and C.table[k][0][k] == 5);
                that(part[2] == 7 and cut[1] == 7);
                that(made[0][2] == 4 and made[1] == 9);
                that(find(2).?[0][1] == 5 and find(3) == null);
                return verdict();
            }
            """),
        ("tuple_array_of_anything", ZigPlacePrograms.That + """
            const F = *const fn (u8) u8;
            const E = enum(u8) { a, b, c };
            const V = union(enum) { n: u8, s: [2]u8 };
            const R = struct { a: u8, b: u16 };
            const seven: u8 = 7;
            fn inc(x: u8) u8 {
                return x + 1;
            }
            fn dbl(x: u8) u8 {
                return x * 2;
            }
            fn functions() struct { [2]F, u8 } {
                return .{ .{ &inc, &dbl }, 3 };
            }
            fn pointers(p: *const u8) struct { [2]?*const u8, [2][]const u8 } {
                return .{ .{ null, p }, .{ "ab", "cde" } };
            }
            fn numbers(k: f32) struct { [2]f32, [2]f64, [1]i128, [2]bool } {
                return .{ .{ k, 1.5 }, .{ 2.5, k }, .{-5}, .{ true, false } };
            }
            fn named(e: E, k: u8) struct { [2]E, [2]V, [2]R } {
                return .{ .{ e, .a }, .{ .{ .n = 5 }, .{ .s = .{ 6, k } } }, .{ .{ .a = k, .b = 300 }, .{ .a = 3, .b = k } } };
            }
            fn optional(k: u8) struct { ?[2]u8, error{Low}![2]u8, [2]?u8 } {
                return .{ if (k == 0) null else .{ k, 2 }, if (k < 2) error.Low else .{ k, 3 }, .{ null, k } };
            }
            fn vectors(k: u32) struct { @Vector(4, u32), [2]@Vector(4, u32) } {
                return .{ .{ k, 1, 2, 3 }, .{ .{ k, k, k, k }, .{ 1, 2, 3, 4 } } };
            }
            fn empty(k: u8) struct { [0]u8, u8, [0]u32 } {
                return .{ .{}, k, .{} };
            }
            fn gen(comptime N: usize, v: [N]u8) struct { [N]u8, usize } {
                return .{ v, N };
            }
            pub fn main() u8 {
                var f = functions();
                const f0 = f[0][0];
                f[0][0] = &dbl;
                const f1 = f[0][0];
                that(f0(10) == 11 and f1(10) == 20 and functions()[1] == 3);
                var p = pointers(&seven);
                const q = p;
                p[0][0] = p[0][1];
                p[1][0] = p[1][1];
                that(p[0][0].?.* == 7 and q[0][0] == null and p[1][0].len == 3 and q[1][0][1] == 'b');
                var n = numbers(4);
                const m = n;
                n[0][0] += 1;
                n[1][1] *= 2;
                n[2][0] = 9;
                n[3][1] = true;
                that(n[0][0] == 5 and m[0][0] == 4 and n[1][1] == 8 and m[1][1] == 4 and m[2][0] == -5 and n[3][1] and !m[3][1]);
                var e = named(.b, 7);
                const d = e;
                e[0][1] = .c;
                e[1][1].s[0] = 60;
                e[1][0] = .{ .s = .{ 1, 2 } };
                e[2][1].b = 900;
                that(d[0][1] == .a and e[0][1] == .c and d[1][1].s[0] == 6 and e[1][1].s[1] == 7 and e[1][0].s[1] == 2);
                that(d[1][0].n == 5 and d[2][1].b == 7 and e[2][0].b == 300 and e[2][1].b == 900);
                var o = optional(5);
                const c = o;
                o[0].?[0] = 9;
                if (o[0]) |*x| x[1] = 8;
                o[2][0] = 1;
                that(o[0].?[0] == 9 and o[0].?[1] == 8 and c[0].?[0] == 5 and c[2][0] == null and (c[1] catch unreachable)[0] == 5);
                that(optional(0)[0] == null and (optional(1)[1] catch [2]u8{ 6, 7 })[1] == 7);
                var v = vectors(1);
                const w = v[0] + vectors(2)[1][0];
                v[1][1] = w;
                that(w[0] == 3 and v[1][1][3] == 5 and vectors(6)[1][1][2] == 3);
                var z = empty(5);
                const y = z;
                z[1] = 9;
                that(y[1] == 5 and z[1] == 9 and z[0].len == 0 and y[2].len == 0);
                const g3 = gen(3, .{ 1, 2, 3 });
                const g2 = gen(2, .{ 8, 9 });
                that(g3[0][2] == 3 and g3[1] == 3 and g2[0][1] == 9 and g2[1] == 2);
                return verdict();
            }
            """),
        ("tuple_without_a_type", ZigPlacePrograms.That + """
            fn text() []const u8 {
                const t = .{ "hey", @as(u8, 5) };
                return t[0];
            }
            fn others() u32 {
                var a: [64]u8 = @splat(5);
                _ = &a;
                var s: u32 = 0;
                for (a) |x| s += x;
                return s;
            }
            fn held(k: u8) u32 {
                var a = [_]u8{ k, 2, 3 };
                const t = .{ a, k, &a };
                a[0] = 9;
                return @as(u32, t[0][0]) * 100 + t[2][0] * @as(u32, 10) + t[1];
            }
            fn size(t: anytype) usize {
                return t[0].len * 10 + t.len;
            }
            fn rows(k: u8) u32 {
                var a = [_]u8{ k, 2 };
                const t = .{ a, [2]u8{ 3, 4 } };
                a[0] = 9;
                const m: [2][2]u8 = t;
                const n = [_][2]u8{ t[1], t[0], a };
                return @as(u32, m[0][0]) * 1000 + m[1][1] * @as(u32, 100) + n[1][0] * @as(u32, 10) + n[2][0];
            }
            fn picked(k: u8) usize {
                const t = if (k == 1) .{ "abc", @as(u8, 1) } else .{ "abc", @as(u8, 2) };
                return t[0].len * 10 + t[1];
            }
            pub fn main() u8 {
                const s = text();
                that(others() == 320);
                that(s.len == 3 and s[0] == 'h' and s[2] == 'y');
                that(held(1) == 191);
                that((comptime held(1)) == 191);
                that(size(.{ "abcde", @as(u8, 1), [2]u8{ 1, 2 } }) == 53);
                that(rows(1) == 1419);
                that(picked(1) == 31 and picked(2) == 32);
                const a = [_]u8{ 7, 8 };
                const t = .{ a, "xy", @as(u16, 3), &a };
                that(@TypeOf(t[0]) == [2]u8 and @TypeOf(t[2]) == u16 and @TypeOf(t[3]) == *const [2]u8);
                that(@TypeOf(t[1]) == *const [2:0]u8 and t[1].len == 2 and t[1][1] == 'y' and t[1][2] == 0);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
