#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of the order in which things happen (GH #628): operands from left to right, whatever statements a
/// later one takes, the target of an assignment before its value, and what an arm needs in that arm only. Each is evaluated once
/// (<c>once_*</c>, GH #620), and an anonymous literal that is assigned is stored element by element
/// (<c>element_by_element</c>, GH #621). Run by <see cref="ZigOptionalRunTests"/> and compared with zig by the rows of the same
/// names of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are written, and returns 200 when all are
/// right, else the number of the first wrong one.</summary>
public static class ZigOrderPrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("order_operands", ZigPlacePrograms.That + """
            var n: u32 = 0;
            /// The number of the call, so that a result shows the order of the calls it is made of.
            fn next() u32 {
                n += 1;
                return n;
            }
            fn maybe(k: u32) ?u32 {
                n += 1;
                return if (k == 0) null else n;
            }
            fn either(k: u32) error{No}!u32 {
                n += 1;
                return if (k == 0) error.No else n;
            }
            fn three(a: u32, b: u32, c: u32) u32 {
                return a * 100 + b * 10 + c;
            }
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }

            const P = struct {
                a: u32,
                b: u32 = 5,
                fn both(p: P) u32 {
                    return p.a * 10 + p.b;
                }
                fn plus(p: *const P, k: u32) u32 {
                    return p.a * 100 + p.b * 10 + k;
                }
            };
            const U = union(enum) { p: P, n: u32 };
            fn made() P {
                n += 1;
                return .{ .a = n, .b = n };
            }
            fn changed(x: *u32) ?u32 {
                x.* += 1;
                return x.*;
            }
            fn first(l: [3]u32, k: u32) u32 {
                return l[0] * 10 + k;
            }
            fn operators(k: u32) u32 {
                n = 0;
                return next() * 100 + two: {
                    break :two next() * 10;
                } + (maybe(k) orelse return 999);
            }
            fn arguments(k: u32) u32 {
                n = 0;
                return three(next(), maybe(k) orelse return 999, either(k) catch return 998);
            }
            fn receivers(k: u32) u32 {
                n = 0;
                const p = made().plus(maybe(k) orelse return 999);
                return p * 1000 + (P{ .a = next() }).plus(either(k) catch return 998);
            }
            fn literals(k: u32) u32 {
                n = 0;
                const l = [_]u32{ next(), maybe(k) orelse return 999, next() };
                const p = P{ .a = next(), .b = either(k) catch return 998 };
                const t = .{ next(), seven: {
                    break :seven next();
                }, next() };
                return digits(&l) * 100000 + p.both() * 1000 + three(t[0], t[1], t[2]);
            }
            fn choices(k: u32) u32 {
                n = 0;
                return next() * 1000 + @as(u32, if (k == 1) two: {
                    break :two next();
                } else 0) * 100 + @as(u32, switch (k) {
                    1 => two: {
                        break :two next();
                    },
                    else => 0,
                }) * 10 + next();
            }
            fn captures(k: u32) u32 {
                n = 0;
                return next() * 1000 + @as(u32, if (maybe(k)) |v| v else 0) * 100 + @as(u32, if (either(k)) |v| v else |_| 0) * 10 + next();
            }
            fn shortcuts(k: u32) u32 {
                n = 0;
                const a = next() == 1 and (maybe(k) orelse return 999) == 2;
                const b = next() == 1 and (maybe(k) orelse return 999) == 4;
                const c = next() == 4 or (maybe(k) orelse return 999) == 5;
                return n * 1000 + three(@intFromBool(a), @intFromBool(b), @intFromBool(c));
            }
            fn variables(k: u32) u32 {
                var x = k;
                const c = k + 1;
                const p = x * 10 + two: {
                    x = 7;
                    break :two x;
                };
                const q = c * 10 + two: {
                    x = 8;
                    break :two x;
                };
                const r = x * 10 + (changed(&x) orelse return 999);
                const s = three(x, changed(&x) orelse return 999, x);
                return ((p * 100 + q) * 100 + r) * 10000 + s;
            }
            fn places(k: u32) u32 {
                var x = k;
                const p = &x;
                var l = [_]u32{ k, 2 };
                const s: []u32 = &l;
                var q = P{ .a = k };
                var o: ?u32 = k;
                var t: struct { u32, u32 } = .{ k, 2 };
                return (p.* * 10 + v: {
                    x = 2;
                    break :v p.*;
                }) * 100000000 + (l[0] * 10 + v: {
                    s[0] = 3;
                    break :v l[0];
                }) * 1000000 + (q.a * 10 + v: {
                    q.a = 4;
                    break :v q.a;
                }) * 10000 + (o.? * 10 + v: {
                    o = 5;
                    break :v o.?;
                }) * 100 + (t[0] * 10 + v: {
                    t[0] = 6;
                    break :v t[0];
                });
            }
            fn aggregates(k: u32) u32 {
                var l = [_]u32{ k, 2, 3 };
                var q = P{ .a = k };
                var u: U = .{ .p = q };
                const a = first(l, v: {
                    l[0] = 4;
                    break :v l[0];
                });
                const b = P.plus(&q, v: {
                    q.a = 5;
                    break :v 1;
                });
                const c = P.both(q) + v: {
                    q.b = 9;
                    break :v q.b;
                };
                const d = u.p.a * 10 + v: {
                    u = .{ .n = 6 };
                    break :v u.n;
                };
                const e = [_][3]u32{ l, v: {
                    l = .{ 8, 8, 8 };
                    break :v l;
                } };
                return a * 1000000 + b * 1000 + (c + d) * 10 + e[0][0] + e[1][0];
            }
            /// What an index leads into is read behind the index.
            fn bases(k: u32) u32 {
                var l = [_]u32{ k, 2, 3 };
                var m = [_]u32{ 7, 8, 9 };
                var s: []const u32 = &l;
                const a = l[v: {
                    l[1] = 5;
                    break :v 1;
                }];
                const b = s[v: {
                    s = &m;
                    break :v 2;
                }];
                const c = s[v: {
                    s = &l;
                    break :v 1;
                }..][0];
                m[0] = 6;
                return a * 100 + b * 10 + c;
            }
            pub fn main() u8 {
                that(operators(1) == 123);
                that(operators(0) == 999);
                that(arguments(1) == 123);
                that(arguments(0) == 999);
                that(receivers(1) == 112354);
                that(literals(1) == 12345678);
                that(literals(0) == 999);
                that(choices(1) == 1234);
                that(captures(1) == 1234);
                that(captures(0) == 1004);
                that(shortcuts(1) == 4101);
                that(variables(1) == 1728891010);
                that(places(1) == 1213141516);
                that(aggregates(1) == 14551812);
                that(bases(1) == 595);
                return verdict();
            }
            """),
        ("order_targets", ZigPlacePrograms.That + """
            var n: u32 = 0;
            /// The number of the call, so that a result shows the order of the calls it is made of.
            fn next() u32 {
                n += 1;
                return n;
            }
            fn maybe(k: u32) ?u32 {
                n += 1;
                return if (k == 0) null else n;
            }
            fn either(k: u32) error{No}!u32 {
                n += 1;
                return if (k == 0) error.No else n;
            }
            fn three(a: u32, b: u32, c: u32) u32 {
                return a * 100 + b * 10 + c;
            }
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }

            const S = struct { a: u32 = 0, b: u32 = 0, l: [2]u32 = .{ 0, 0 } };
            var kept = [_]u32{ 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
            /// The element of the call's number.
            fn slot() *u32 {
                n += 1;
                return &kept[n];
            }
            fn both() struct { u32, u32 } {
                n += 1;
                return .{ n, n * 10 };
            }
            fn stores(k: u32) u32 {
                n = 0;
                kept = @splat(0);
                kept[next()] = two: {
                    break :two next();
                };
                slot().* = maybe(k) orelse return 999;
                (&kept[next()]).* = either(k) catch return 998;
                return digits(kept[1..6]);
            }
            fn compounds(k: u32) u32 {
                n = 0;
                kept = @splat(1);
                kept[next()] += maybe(k) orelse return 999;
                slot().* *= either(k) catch return 998;
                slot().* +|= seven: {
                    break :seven next();
                };
                slot().* -%= maybe(k) orelse return 997;
                return digits(kept[1..6]) + n * 1000000 + (kept[7] +% 7);
            }
            /// The old value is read before the right side runs.
            fn olds(k: u32) u32 {
                var x = k;
                x += v: {
                    x = 50;
                    break :v 1;
                };
                var y: u8 = 200;
                y +|= v: {
                    y = 0;
                    break :v 100;
                };
                var s: S = .{ .a = k };
                s.a <<= v: {
                    s.a = 9;
                    break :v 3;
                };
                var l = [_]u32{ k, 5 };
                var i: usize = 1;
                l[i] -= v: {
                    l[1] = 40;
                    i = 0;
                    break :v 3;
                };
                return x * 100000 + @as(u32, y) * 100 + s.a * 10 + l[1];
            }
            fn apart(k: u32) u32 {
                n = 0;
                kept = @splat(0);
                kept[next()], slot().*, var x: u32 = .{ next(), maybe(k) orelse return 999, next() };
                x, kept[next()] = both();
                const y, kept[next()] = .{ x, x + 1 };
                return digits(kept[1..3]) * 100000 + kept[6] * 100 + kept[8] + x + y;
            }
            fn swapped(k: u32) u32 {
                var a = k;
                var b = k + 1;
                a, b = .{ b, a };
                var l = [_]u32{ k, 2, 3 };
                l[0], l[1], l[2] = .{ l[1], l[2], l[0] };
                return a * 10000 + b * 1000 + digits(&l);
            }
            fn lanes(k: u32) u32 {
                n = 0;
                var v: @Vector(4, u32) = .{ 0, 1, 2, 3 };
                v[1] = maybe(k) orelse return 999;
                v[3] += w: {
                    v[3] = 50;
                    v[0] = 9;
                    break :w next();
                };
                return v[0] * 1000 + v[1] * 100 + v[2] * 10 + v[3];
            }
            fn into(k: u32) u32 {
                n = 0;
                var s: S = .{};
                const p = &s;
                p.l[next() - 1] = (maybe(k) orelse return 999) + p.l[0];
                p.b = p.l[0] + v: {
                    p.l[0] = 7;
                    break :v p.l[0];
                };
                return p.l[0] * 10 + p.b;
            }
            const In = packed struct { x: u4, y: u10 };
            /// `n` does not begin at a byte, so nothing points into it.
            const Bits = packed struct { a: u6, n: In, b: u8 };
            var bits = [_]Bits{ .{ .a = 1, .n = .{ .x = 2, .y = 3 }, .b = 4 }, .{ .a = 5, .n = .{ .x = 6, .y = 7 }, .b = 8 } };
            fn at(i: u32) *Bits {
                n = n * 10 + 7;
                return &bits[i];
            }
            fn low(comptime T: type) T {
                n = n * 10 + 1;
                return @truncate(n);
            }
            fn inside(k: u32) u32 {
                n = 0;
                at(1).n.y = low(u10);
                at(k).n.x += low(u4) >> 2;
                at(0).n = .{ .x = low(u4), .y = low(u10) };
                at(k).b = @intCast((maybe(k) orelse return 999) % 200);
                var p = bits[1];
                p.n.y = v: {
                    p.n.x = 9;
                    break :v p.n.x;
                };
                p.n = .{ .x = 3, .y = p.n.x };
                return ((bits[0].n.x * @as(u32, 1000) + bits[0].n.y) * 100 + bits[1].n.x) * 1000 + bits[1].b + p.n.y;
            }
            pub fn main() u8 {
                that(stores(1) == 20406);
                that(stores(0) == 999);
                that(compounds(1) == 8031417);
                that(olds(1) == 225582);
                that(apart(1) == 3407022);
                that(swapped(1) == 22232);
                that(lanes(1) == 9125);
                that(into(1) == 79);
                that(inside(1) == 363906121);
                that(inside(0) == 999);
                return verdict();
            }
            """),
        ("order_loops", ZigPlacePrograms.That + """
            var n: u32 = 0;
            /// The number of the call, so that a result shows the order of the calls it is made of.
            fn next() u32 {
                n += 1;
                return n;
            }
            fn maybe(k: u32) ?u32 {
                n += 1;
                return if (k == 0) null else n;
            }
            fn either(k: u32) error{No}!u32 {
                n += 1;
                return if (k == 0) error.No else n;
            }
            fn three(a: u32, b: u32, c: u32) u32 {
                return a * 100 + b * 10 + c;
            }
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }

            const It = struct {
                at: u32 = 0,
                fn next(it: *It) ?u32 {
                    it.at += 1;
                    return if (it.at > 4) null else it.at;
                }
            };
            fn list(k: u32) [3]u32 {
                n += 1;
                return .{ k, k + 1, k + 2 };
            }
            fn conditions(k: u32) u32 {
                n = 0;
                var x: u32 = 0;
                while (x < limit: {
                    n += 1;
                    break :limit k + 2;
                }) : (x += 1) {}
                const turns = n;
                while (next() < (maybe(k) orelse 0)) {
                    if (n > 9) break;
                }
                var y: u32 = 0;
                while (y * 10 + (changed(&y) orelse return 999) < 45) {}
                return turns * 1000 + n * 10 + y;
            }
            fn changed(x: *u32) ?u32 {
                x.* += 1;
                return x.*;
            }
            /// The address that a later turn stores through is taken behind the operand.
            fn later(k: u32) u32 {
                var x: u32 = k;
                var p: ?*u32 = null;
                var r: u32 = 0;
                for (0..3) |_| {
                    r = r * 100 + x * 10 + v: {
                        if (p) |q| q.* += 1;
                        break :v x;
                    };
                    p = &x;
                }
                return r;
            }
            fn walks(k: u32) u32 {
                n = 0;
                var r: u32 = 0;
                for (list(next()), (maybe(k) orelse return 999)..) |v, i| r = r * 100 + v * 10 + @as(u32, @intCast(i));
                var l = [_]u32{ k, 2, 3 };
                for (l, 0..) |v, i| {
                    if (i + 1 < l.len) l[i + 1] = 7;
                    r += v;
                }
                for (&l, 0..) |*v, i| {
                    if (i + 1 < l.len) l[i + 1] += v.*;
                }
                return r * 1000 + l[2];
            }
            fn holds(k: u32) u32 {
                var o: ?u32 = k;
                var r: u32 = 0;
                if (o) |v| {
                    o = 9;
                    r = v * 10 + o.?;
                }
                var it: It = .{};
                while (it.next()) |v| {
                    r = r * 10 + v + next: {
                        it.at += 1;
                        break :next it.at;
                    };
                }
                return r;
            }
            fn values(k: u32) u32 {
                n = 0;
                var x = k;
                const a = x * 100 + (while (x < 5) : (x += 1) {
                    if (x == 3) break x;
                } else 0) * 10 + x;
                const b = next() * 100 + (for ([_]u32{ 7, 8 }) |v| {
                    if (v == 8) break next();
                } else 0) * 10 + next();
                return a * 1000 + b;
            }
            fn leaves(k: u32) u32 {
                n = 0;
                const r = inner(k);
                return n * 1000 + r;
            }
            fn inner(k: u32) u32 {
                defer n *= 10;
                errdefer comptime unreachable;
                return next() * 10 + (maybe(k) orelse return n);
            }
            pub fn main() u8 {
                that(conditions(1) == 4105);
                that(later(1) == 111223);
                that(walks(1) == 132441015);
                that(holds(1) == 1937);
                that(values(1) == 133123);
                that(leaves(1) == 20012);
                that(leaves(0) == 20002);
                return verdict();
            }
            """),
        ("order_arms", ZigPlacePrograms.That + """
            var n: u32 = 0;
            /// The number of the call, so that a result shows which calls were made, and in which order.
            fn next() u32 {
                n += 1;
                return n;
            }
            fn maybe(k: u32) ?u32 {
                n += 1;
                return if (k == 0) null else n;
            }
            fn either(k: u32) error{No}!u32 {
                n += 1;
                return if (k == 0) error.No else n;
            }
            fn pair(k: u32) ?[2]u32 {
                return if (k == 0) null else .{ k, 9 };
            }
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }
            const P = struct { a: u32, l: [2]u32 };
            /// A fallback that is not taken makes no call, whatever it is made of.
            fn spared(k: u32) u64 {
                n = 0;
                const o: ?u32 = if (k == 0) null else k;
                const e: error{No}!u32 = if (k == 0) error.No else k;
                const a = o orelse digits(&[_]u32{ 7, next() });
                const b = e catch digits(&.{ 7, next(), 2 });
                const c = k == 0 and digits(&[_]u32{ next(), 1 }) > 0;
                const d = k == 1 or digits(&[_]u32{ next(), 1 }) > 0;
                const f = switch (k) {
                    0 => 5,
                    else => digits(&.{ next(), k }),
                };
                return ((@as(u64, a) * 1000 + b) * 1000 + f) * 100 + n * 10 + @intFromBool(c) + @as(u32, @intFromBool(d)) * 2;
            }
            /// What traps in an arm does so in that arm only.
            fn guarded(d: u32, p: ?*const u32) u32 {
                const a = if (d != 0) digits(&[_]u32{ 10 / d, 1 }) else 3;
                const b = if (p) |q| digits(&.{ q.*, 2 }) else 4;
                const c = if (p != null) digits(&[_]u32{ p.?.*, 5 }) else 6;
                return (a * 100 + b) * 100 + c;
            }
            /// One arm has statements of its own, the other needs some ahead of itself.
            fn mixed(k: u32) u32 {
                n = 0;
                var x: u32 = 1;
                x += if (k == 1) v: {
                    x = 5;
                    break :v 7;
                } else digits(&[_]u32{ next(), maybe(k) orelse return 999 });
                const y = switch (k) {
                    1 => digits(&.{ next(), either(k) catch return 998 }),
                    2 => v: {
                        x = 6;
                        break :v x;
                    },
                    else => 0,
                };
                return (x * 100 + y) * 10 + n;
            }
            fn given(k: u32) [2]u32 {
                return pair(k) orelse return .{ next(), 1 };
            }
            fn chosen(k: u32) [2]u32 {
                return switch (k) {
                    0 => .{ next(), 4 },
                    1 => return .{ next(), 5 },
                    else => v: {
                        _ = next();
                        break :v .{ k, n };
                    },
                };
            }
            fn built(k: u32) P {
                const l = pair(k) orelse return .{ .a = next(), .l = .{ next(), 3 } };
                return .{ .a = next(), .l = l };
            }
            /// An array that is returned out of an arm outlives the function.
            fn returned(k: u32) u64 {
                n = 0;
                const a = given(k);
                const b = chosen(k);
                const c = built(k);
                return ((@as(u64, digits(&a)) * 100 + digits(&b)) * 10 + c.a) * 100 + digits(&c.l);
            }
            fn told(k: u32) u32 {
                switch ((if (k == next()) @as(u32, 4) else return next() + 100) % 3) {
                    1 => return 8,
                    else => return 9,
                }
            }
            fn asked(k: u32) u32 {
                const l = [_]u32{ 1, 2, 3 };
                if ((if (k == next()) true else return next() + 200) and k > 1) return l[if (k == n) 1 else return 300];
                return 9;
            }
            /// `if (c) 4 else return x` is a 4, but the `return` comes before it.
            fn conditions(k: u32) u32 {
                n = 0;
                const a = told(k);
                const b = asked(k + 1);
                return (a * 1000 + b) * 10 + n;
            }
            fn loops(k: u32) u32 {
                n = 0;
                var x: u32 = 0;
                while (x < 5) x += if (k == 1) v: {
                    break :v next();
                } else digits(&.{ next(), maybe(k) orelse break });
                const y: u32 = for (0..3) |i| {
                    if (i == k) break next() * 10;
                } else digits(&.{ next(), 1 });
                return (x * 100 + y) * 10 + n;
            }
            pub fn main() u8 {
                that(spared(0) == 7172200543);
                that(spared(1) == 100101112);
                that(guarded(0, null) == 30406);
                that(guarded(5, &seven) == 217275);
                that(mixed(0) == 999);
                that(mixed(1) == 8122);
                that(mixed(2) == 6062);
                that(returned(0) == 1124343);
                that(returned(1) == 1915219);
                that(returned(2) == 2921229);
                that(conditions(0) == 1022044);
                that(conditions(1) == 80022);
                that(loops(0) == 303);
                that(loops(1) == 6404);
                that(loops(4) == 12313);
                return verdict();
            }
            const seven: u32 = 7;
            """),
        ("once_array_operands", ZigPlacePrograms.That + """
            var n: u32 = 0;
            /// The number of the call, so that a result shows the order of the calls it is made of.
            fn next() u32 {
                n += 1;
                return n;
            }
            fn maybe(k: u32) ?u32 {
                n += 1;
                return if (k == 0) null else n;
            }
            fn either(k: u32) error{No}!u32 {
                n += 1;
                return if (k == 0) error.No else n;
            }
            fn three(a: u32, b: u32, c: u32) u32 {
                return a * 100 + b * 10 + c;
            }
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }

            const M = struct { a: [2]u32, b: u32 };
            const G = struct { m: [2][2]u32, t: struct { [2]u32, u32 } };
            var kept: M = .{ .a = .{ 0, 0 }, .b = 0 };
            fn made() M {
                n += 1;
                return .{ .a = .{ n, n + 1 }, .b = n };
            }
            fn grid() G {
                n += 1;
                return .{ .m = .{ .{ n, 2 }, .{ 3, 4 } }, .t = .{ .{ n, 5 }, 6 } };
            }
            fn place() *M {
                n += 1;
                kept = .{ .a = .{ n, n + 1 }, .b = n };
                return &kept;
            }
            fn row() [2]u32 {
                n += 1;
                return .{ n, n + 4 };
            }
            fn joined() u32 {
                n = 0;
                const a = row() ++ made().a ++ [_]u32{next()};
                const b = place().a ++ grid().t[0];
                return digits(&a) * 100000 + digits(&b) * 10 + n;
            }
            fn rows() u32 {
                n = 0;
                const a = [2][2]u32{ row(), made().a };
                const b: [2][2]u32 = .{ grid().m[1], row() };
                const c = [_][2]u32{ .{ next(), 0 }, grid().t[0] };
                return digits(&a[0]) * 10000000 + digits(&a[1]) * 100000 + (digits(&b[0]) + digits(&b[1])) * 1000 + digits(&c[1]) * 10 + n;
            }
            fn filled() u32 {
                n = 0;
                const a: [2][2]u32 = @splat(row());
                const b: [2]M = @splat(made());
                const c: @Vector(4, u32) = @splat(next());
                return digits(&a[1]) * 1000 + digits(&b[1].a) * 10 + c[2] * 100000 + n;
            }
            fn lengths() u32 {
                n = 0;
                const a = row().len + made().a.len + grid().m.len;
                return @as(u32, @intCast(a)) * 10 + n;
            }
            fn lane() *@Vector(2, u32) {
                n += 1;
                return &lanes;
            }
            var lanes: @Vector(2, u32) = .{ 1, 2 };
            fn targets() u32 {
                n = 0;
                lane().*[1] = 5;
                lane().*[0] += 6;
                place().a[1] +|= 3;
                place().b <<= 1;
                return lanes[0] * 1000 + lanes[1] * 100 + kept.b * 10 + n;
            }
            pub fn main() u8 {
                that(joined() == 1523345555);
                that(rows() == 152382656);
                that(filled() == 315233);
                that(lengths() == 63);
                that(targets() == 7584);
                return verdict();
            }
            """),
        ("element_by_element", ZigPlacePrograms.That + """
            const S = struct { a: u32 = 6, b: u32 = 5 };
            const D = struct { s: S, l: [2]u32, t: struct { u32, [2]u32 } = .{ 0, .{ 0, 0 } } };
            const U = union(enum) { l: [2]u32, s: S, n: u32 };
            const V = @Vector(4, u32);
            var kept = [_]u32{ 1, 2, 3 };
            fn digits(s: []const u32) u32 {
                var r: u32 = 0;
                for (s) |d| r = r * 10 + d;
                return r;
            }
            fn sum() u32 {
                return kept[0] + kept[1] + kept[2];
            }
            fn arrays() u32 {
                var a = [_]u32{ 1, 2, 3 };
                a = .{ a[2], a[0], a[1] };
                var b = [_]u32{ 1, 2, 3 };
                b = [3]u32{ b[2], b[0], b[1] };
                var c = [_]u32{ 1, 2, 3 };
                c = @as([3]u32, .{ c[2], c[0], c[1] });
                return digits(&a) * 1000000 + digits(&b) * 1000 + digits(&c);
            }
            /// The fields are stored in the order they are written, those left out at last.
            fn structs() u32 {
                var a: S = .{ .a = 1, .b = 2 };
                a = .{ .a = a.b, .b = a.a };
                var b: S = .{ .a = 1, .b = 2 };
                b = .{ .b = b.a, .a = b.b };
                var c: S = .{ .a = 1, .b = 2 };
                c = .{ .a = c.b };
                var d: S = .{ .a = 1, .b = 2 };
                d = S{ .a = d.b, .b = d.a };
                return ((a.a * 10 + a.b) * 100 + b.a * 10 + b.b) * 10000 + (c.a * 10 + c.b) * 100 + d.a * 10 + d.b;
            }
            fn nested() u32 {
                var a: D = .{ .s = .{ .a = 1, .b = 2 }, .l = .{ 3, 4 }, .t = .{ 6, .{ 7, 8 } } };
                a = .{ .s = .{ .a = a.l[0], .b = a.s.a }, .l = .{ a.s.b, a.t[1][0] }, .t = .{ a.l[1], .{ a.t[0], a.t[1][0] } } };
                var m = [2][2]u32{ .{ 1, 2 }, .{ 3, 4 } };
                m = .{ m[1], .{ m[0][1], m[1][0] } };
                return (a.s.a * 10 + a.s.b) * 1000000 + digits(&a.l) * 10000 + a.t[0] * 1000 + digits(&a.t[1]) * 10 + digits(&m[0]) * 100000000 + m[1][0] + m[1][1];
            }
            fn places() u32 {
                var t: struct { u32, u32 } = .{ 1, 2 };
                t = .{ t[1], t[0] };
                var l = [_][2]u32{ .{ 1, 2 }, .{ 3, 4 } };
                const s: [][2]u32 = &l;
                s[1] = .{ s[1][1], s[1][0] };
                const p = &l[0];
                p.* = .{ l[0][1], l[0][0] };
                var v: V = .{ 1, 2, 3, 4 };
                v = .{ v[2], v[0], v[1], v[3] };
                return ((t[0] * 10 + t[1]) * 10000 + digits(&l[0]) * 100 + digits(&l[1])) * 1000 + v[0] * 100 + v[1] * 10 + v[2];
            }
            fn choices(k: u32) u32 {
                var a = [_]u32{ 1, 2 };
                a = if (k == 1) .{ a[1], a[0] } else .{ 9, 9 };
                var b = [_]u32{ 1, 2 };
                b = switch (k) {
                    1 => .{ b[1], b[0] },
                    else => b,
                };
                var c = [_]u32{ 1, 2 };
                c = @as(?[2]u32, if (k == 1) null else a) orelse .{ c[1], c[0] };
                var d = [_]u32{ 1, 2 };
                d = v: {
                    if (k == 0) break :v a;
                    break :v .{ d[1], d[0] };
                };
                var e = [_]u32{ 1, 2 };
                e = failing(k) catch .{ e[1], e[0] };
                return (digits(&a) * 10000 + digits(&b) * 100 + digits(&c)) * 1000 + digits(&d) * 10 + e[0] - e[1];
            }
            fn failing(k: u32) error{No}![2]u32 {
                return if (k == 1) error.No else .{ k, k };
            }
            /// What an optional, an error union or a union holds is a place as well.
            fn payloads() u32 {
                var o: ?[2]u32 = .{ 1, 2 };
                o = .{ o.?[1], o.?[0] };
                var e: error{No}!S = .{ .a = 1, .b = 2 };
                e = .{ .a = (e catch unreachable).b, .b = (e catch unreachable).a };
                var u: U = .{ .l = .{ 1, 2 } };
                u = .{ .l = .{ u.l[1], u.l[0] } };
                const f = e catch return 0;
                return digits(&o.?) * 10000 + (f.a * 10 + f.b) * 100 + digits(&u.l);
            }
            fn tag(u: U) u32 {
                return switch (u) {
                    .l => 1,
                    .s => 2,
                    .n => 3,
                };
            }
            var global: U = .{ .n = 1 };
            /// The tag is set before the payload is evaluated.
            fn tags() u32 {
                var u: U = .{ .n = 1 };
                u = .{ .s = .{ .a = tag(u), .b = 5 } };
                const a = u.s.a;
                u = .{ .n = tag(u) };
                const b = u.n;
                u = U{ .l = .{ tag(u), 0 } };
                const c = u.l[0];
                global = .{ .s = .{ .b = tag(global) } };
                const d = global.s;
                var o: ?U = null;
                o = .{ .n = if (o == null) 4 else tag(o.?) };
                return digits(&.{ a, b, c, d.a, d.b, o.?.n });
            }
            /// A function that is called for an element sees the ones before it.
            fn watched() u32 {
                kept = .{ 1, 2, 3 };
                kept = .{ sum(), sum(), sum() };
                const a = kept;
                kept = .{ 1, 2, 3 };
                kept = [3]u32{ sum(), sum(), sum() };
                return (a[0] * 10000 + a[1] * 100 + a[2]) * 1000 + kept[0] * 100 + kept[1] * 10 + kept[2];
            }
            pub fn main() u8 {
                that(arrays() == 333312312);
                that(structs() == 22112521);
                that(nested() == 3433377778);
                that(places() == 222244333);
                that(choices(1) == 222222220);
                that(payloads() == 222222);
                that(watched() == 61120666);
                that(tags() == 233623);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
