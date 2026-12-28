#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of what a value is that one of several places supplies when one of them is <c>null</c> or an
/// optional (GH #534), also behind <c>orelse</c> (GH #516) and <c>catch</c> (GH #515), or an error. And of the type that the
/// fallback of those two has: the one of its place, not the payload's. Run by <see cref="ZigOptionalRunTests"/> and compared
/// with zig by the <c>peer_*</c> rows of <see cref="ZigOracleTests"/>. Each checks many values, in the order they are
/// written, and returns 200 when all are right, else the number of the first wrong one.</summary>
public static class ZigPeerOptionalPrograms
{
    /// <summary>What every program checks a value with.</summary>
    private const string That = """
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
        ("peer_null_beside_a_value", That + """
            fn opt(k: u8) ?u8 {
                return if (k == 2) null else k;
            }
            fn check(k: u8) void {
                const a = if (k == 1) k else null;
                that(@TypeOf(a) == ?u8 and (a orelse 9) == ([_]u8{ 1, 9, 9 })[k - 1]);
                const b = if (k == 1) null else k;
                that(@TypeOf(b) == ?u8 and (b orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const c = if (k == 1) k else opt(k);
                that(@TypeOf(c) == ?u8 and (c orelse 9) == ([_]u8{ 1, 9, 3 })[k - 1]);
                const d = if (k == 1) opt(k) else k;
                that((d orelse 9) == k);
                const e = switch (k) {
                    1 => null,
                    2 => k,
                    else => opt(k),
                };
                that((e orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const f = blk: {
                    if (k == 1) break :blk opt(k);
                    if (k == 2) break :blk null;
                    break :blk k;
                };
                that((f orelse 9) == ([_]u8{ 1, 9, 3 })[k - 1]);
                const g = blk: {
                    if (k == 1) break :blk null;
                    break :blk k;
                };
                that((g orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const h = for ([_]u8{ 1, 3 }) |x| {
                    if (x == k) break x;
                } else null;
                that((h orelse 9) == ([_]u8{ 1, 9, 3 })[k - 1]);
                const i = while (k == 1) {
                    break null;
                } else k;
                that((i orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const j = if (opt(k)) |x| x + 1 else null;
                that((j orelse 9) == ([_]u8{ 2, 9, 4 })[k - 1]);
                const l = sw: switch (k) {
                    1 => break :sw null,
                    2 => continue :sw 7,
                    7 => break :sw @as(u8, 70),
                    else => break :sw k,
                };
                that((l orelse 9) == ([_]u8{ 9, 70, 3 })[k - 1]);
                const m = if (k == 1) k else if (k == 2) null else @as(u16, 1000);
                that(@TypeOf(m) == ?u16 and (m orelse 9) == ([_]u16{ 1, 9, 1000 })[k - 1]);
                const n = if (k == 1) k else if (k == 9) unreachable else null;
                that((n orelse 9) == ([_]u8{ 1, 9, 9 })[k - 1]);
                const o = switch (k) {
                    1 => if (opt(k)) |x| x else null,
                    2 => blk: {
                        if (k == 3) break :blk null;
                        break :blk k;
                    },
                    else => null,
                };
                that((o orelse 9) == ([_]u8{ 1, 2, 9 })[k - 1]);
                var v = if (k == 1) k else null;
                that((v orelse 9) == ([_]u8{ 1, 9, 9 })[k - 1]);
                v = if (k == 2) k else null;
                that((v orelse 9) == ([_]u8{ 9, 2, 9 })[k - 1]);
                v = null;
                that(v == null and (if (k == 1) k else null) != @as(?u8, 9));
                that(((if (k == 1) k else null) orelse 9) == ([_]u8{ 1, 9, 9 })[k - 1]);
                if (if (k == 1) k else null) |x| that(x == 1) else that(k != 1);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_null_beside_other_types", That + """
            const S = struct { v: u8, w: u8 = 5 };
            const U = union(enum) { a: u8, b };
            const E = enum { a, b, c };
            const P = struct { u8, bool };
            const nums = [_]u8{ 5, 6, 7, 8 };
            fn twice(n: u8) u8 {
                return n * 2;
            }
            fn eql(a: []const u8, b: []const u8) bool {
                if (a.len != b.len) return false;
                for (a, b) |x, y| if (x != y) return false;
                return true;
            }
            fn check(k: u8) void {
                const one = k == 1;
                const a = if (one) S{ .v = k } else null;
                that(@TypeOf(a) == ?S and if (a) |x| x.v == 1 and x.w == 5 else !one);
                const b = if (one) null else U{ .a = k };
                that(@TypeOf(b) == ?U and if (b) |x| x.a == k else one);
                const c = if (one) E.b else null;
                that(@TypeOf(c) == ?E and (c == .b) == one and (c != .a) and (.b == c) == one);
                const d = if (one) k > 0 else null;
                that(@TypeOf(d) == ?bool and (d orelse !one) != (d orelse false) or one);
                const e = if (one) @as(f64, 1.5) else null;
                that(@TypeOf(e) == ?f64 and (e orelse 2.5) == @as(f64, if (one) 1.5 else 2.5));
                const f = if (one) &nums[k] else null;
                that(@TypeOf(f) == ?*const u8 and if (f) |p| p.* == 6 else !one);
                const g = if (one) &twice else null;
                that(if (g) |p| p(k) == 2 else !one);
                const h = if (one) @as(P, .{ k, true }) else null;
                that(if (h) |t| t[0] == 1 and t[1] else !one);
                const i = if (one) [3]u8{ k, 2, 3 } else null;
                that(@TypeOf(i) == ?[3]u8 and if (i) |r| r[0] + r[2] == 4 else !one);
                const text: []const u8 = "abc";
                const l = if (one) text else null;
                that(@TypeOf(l) == ?[]const u8 and if (l) |s| eql(s, "abc") else !one);
                const m = switch (k) {
                    1 => null,
                    2 => nums[1..k],
                    else => nums[k..],
                };
                that(if (m) |s| s.len == 1 and s[0] == ([_]u8{ 0, 6, 8 })[k - 1] else one);
                const n = blk: {
                    if (one) break :blk "abc";
                    if (k == 2) break :blk "vwxyz";
                    break :blk null;
                };
                that(@TypeOf(n) == ?[:0]const u8 and if (n) |s| eql(s, if (one) "abc" else "vwxyz") else k == 3);
                const o = if (one) "abc" else null;
                that(@TypeOf(o) == ?*const [3:0]u8 and if (o) |s| eql(s, "abc") else !one);
                const q = .{ if (one) k else null, k };
                that((q[0] orelse 9) == @as(u8, if (one) 1 else 9) and q[1] == k);
                const list = [_]?S{ if (one) S{ .v = 7 } else null, null };
                that(if (list[0]) |x| x.v == 7 else !one);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_null_behind_orelse", That + """
            const S = struct { v: u8 };
            const E = enum { a, b, c };
            var calls: u8 = 0;
            fn x(n: u8) ?u8 {
                calls += 1;
                return if (n == 0) null else n + 1;
            }
            fn s(n: u8) ?[]const u8 {
                return if (n == 0) null else "abc";
            }
            fn m(b: []u8, n: u8) ?[]u8 {
                return if (n == 0) null else b;
            }
            fn st(n: u8) ?S {
                return if (n == 0) null else .{ .v = n };
            }
            fn returned(k: u8) ?u8 {
                return x(0) orelse switch (k) {
                    1 => null,
                    2 => x(k),
                    else => k,
                };
            }
            fn textOf(k: u8) ?[]const u8 {
                return s(0) orelse if (k == 1) null else "de";
            }
            fn len(t: ?[]const u8) usize {
                return if (t) |v| v.len else 9;
            }
            fn check(k: u8) void {
                const a = x(0) orelse null;
                that(@TypeOf(a) == ?u8 and a == null);
                const b = x(k - 1) orelse x(0);
                that((b orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const c = x(0) orelse if (k == 1) null else k;
                that((c orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const d = x(k - 1) orelse blk: {
                    const t = x(6);
                    break :blk t;
                };
                that((d orelse 9) == ([_]u8{ 7, 2, 3 })[k - 1]);
                const e = x(0) orelse switch (k) {
                    1 => x(0),
                    else => k,
                };
                that((e orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const f = x(0) orelse for ([_]u8{ 2, 3 }) |v| {
                    if (v == k) break v;
                } else null;
                that((f orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const g: ?u8 = x(0) orelse if (x(k - 1)) |v| v else null;
                that((g orelse 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                that((x(0) orelse if (k == 1) k else null) orelse 9 == ([_]u8{ 1, 9, 9 })[k - 1]);
                that((returned(k) orelse 9) == ([_]u8{ 9, 3, 3 })[k - 1]);
                const h = s(k - 1) orelse null;
                that(len(h) == ([_]usize{ 9, 3, 3 })[k - 1]);
                that(len(textOf(k)) == ([_]usize{ 9, 2, 2 })[k - 1] and len(s(0) orelse s(k)) == 3);
                var buf = [_]u8{ 1, 2 };
                const i = m(&buf, k - 1) orelse blk: {
                    break :blk s(1).?;
                };
                that(@TypeOf(i) == []const u8 and i.len == ([_]usize{ 3, 2, 2 })[k - 1]);
                const j = m(&buf, k - 1) orelse switch (k) {
                    1 => s(1).?,
                    else => "zz",
                };
                that(j.len == ([_]usize{ 3, 2, 2 })[k - 1]);
                const l = st(0) orelse blk: {
                    if (k == 1) break :blk null;
                    break :blk S{ .v = k };
                };
                that(if (l) |v| v.v == k else k == 1);
                const oe: ?E = null;
                const n: ?E = oe orelse if (k == 1) null else .c;
                that((n == .c) == (k != 1));
                calls = 0;
                const o = x(1) orelse blk: {
                    break :blk x(0);
                };
                that(o.? == 2 and calls == 1);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_null_behind_catch", That + """
            const S = struct { v: u8 };
            const five: u8 = 5;
            var calls: u8 = 0;
            var caught: u8 = 0;
            fn e(n: u8) error{ Zero, One }!u8 {
                calls += 1;
                return switch (n) {
                    0 => error.Zero,
                    1 => error.One,
                    else => n,
                };
            }
            fn x(n: u8) ?u8 {
                calls += 1;
                return if (n == 0) null else n + 1;
            }
            fn es(n: u8) ![]const u8 {
                return if (n == 0) error.Zero else "abc";
            }
            fn est(n: u8) !S {
                return if (n == 0) error.Zero else .{ .v = n };
            }
            fn ep(n: u8) !*const u8 {
                return if (n == 0) error.Zero else &five;
            }
            fn eo(n: u8) !?u8 {
                return if (n == 0) error.Zero else x(n - 1);
            }
            fn ea(n: u8) ![2]u8 {
                return if (n == 0) error.Zero else .{ n, 7 };
            }
            fn returned(n: u8) ?u8 {
                return e(n) catch null;
            }
            fn or9(v: ?u8) u8 {
                return v orelse 9;
            }
            fn check(k: u8) void {
                const a = e(k) catch null;
                that(@TypeOf(a) == ?u8 and or9(a) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const b: ?u8 = e(k) catch null;
                that(or9(b) == ([_]u8{ 9, 2, 3 })[k - 1] and or9(returned(k)) == or9(b) and or9(e(k) catch null) == or9(b));
                const c = e(k) catch x(k - 1);
                that(@TypeOf(c) == ?u8 and or9(c) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const d = e(0) catch if (k == 1) null else k;
                that(or9(d) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const f = e(k) catch |err| switch (err) {
                    error.Zero => null,
                    error.One => x(4),
                };
                that(or9(f) == ([_]u8{ 5, 2, 3 })[k - 1]);
                const g = e(k) catch |err| blk: {
                    if (err == error.One) caught += 1;
                    break :blk null;
                };
                that(@TypeOf(g) == ?u8 and or9(g) == ([_]u8{ 9, 2, 3 })[k - 1] and caught == @as(u8, if (k == 1) 1 else 0));
                const h = (e(0) catch null) orelse 4;
                that(@TypeOf(h) == u8 and h == 4);
                if (e(k) catch null) |v| that(v == k) else that(k == 1);
                var sum: u8 = 0;
                var n: u8 = 5;
                while (e(n) catch null) |v| : (n -= 1) sum += v;
                that(sum == 14 and n == 1);
                const i = es(k - 1) catch null;
                that(@TypeOf(i) == ?[]const u8 and if (i) |v| v.len == 3 else k == 1);
                const j = est(k - 1) catch null;
                that(if (j) |v| v.v == k - 1 else k == 1);
                const l = ep(k - 1) catch null;
                that(if (l) |p| p.* == 5 else k == 1);
                const m = eo(k - 1) catch null;
                that(@TypeOf(m) == ?u8 and or9(m) == ([_]u8{ 9, 9, 2 })[k - 1]);
                const o = ea(k - 1) catch null;
                that(@TypeOf(o) == ?[2]u8 and if (o) |r| r[0] == k - 1 and r[1] == 7 else k == 1);
                calls = 0;
                const p = e(2) catch x(0);
                that(p.? == 2 and calls == 1);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| {
                    check(k);
                    caught = 0;
                }
                return verdict();
            }
            """),
        ("peer_fallback_at_its_place", That + """
            const S = struct { n: u32, o: ?u32 = null };
            const g8: ?u8 = null;
            const from_file: u32 = g8 orelse 70000;
            fn x(k: u8) ?u8 {
                return if (k == 1) k else null;
            }
            fn e(k: u8) !u8 {
                return if (k == 1) k else error.Bad;
            }
            fn m(b: []u8, n: u8) ?[]u8 {
                return if (n == 1) b else null;
            }
            fn em(b: []u8, n: u8) ![]u8 {
                return if (n == 1) b else error.Bad;
            }
            fn f32o(k: u8) ?f32 {
                return if (k == 1) 1.5 else null;
            }
            fn wide(k: u8) u16 {
                return x(k) orelse 300;
            }
            fn given(n: u32) u32 {
                return n;
            }
            fn check(k: u8) void {
                const one = k == 1;
                var y: u16 = 300;
                _ = &y;
                const a: u32 = x(k) orelse 70000;
                that(a == @as(u32, if (one) 1 else 70000) and from_file == 70000);
                const b: u32 = e(k) catch 70000;
                that(b == a and wide(k) == @as(u16, if (one) 1 else 300));
                const c: u32 = x(k) orelse @intCast(y);
                that(c == @as(u32, if (one) 1 else 300));
                const d: u32 = e(k) catch @intCast(y);
                that(d == c);
                const f: ?u32 = x(k) orelse 70000;
                that(f.? == a);
                const g: ?u32 = x(k) orelse null;
                that((g orelse 9) == @as(u32, if (one) 1 else 9));
                const h: ?u32 = e(k) catch null;
                that((h orelse 9) == @as(u32, if (one) 1 else 9));
                const s = S{ .n = e(k) catch 70000, .o = x(k) orelse 80000 };
                that(s.n == a and s.o.? == @as(u32, if (one) 1 else 80000));
                that(given(x(k) orelse 70000) == a and given((x(k) orelse 70000)) == a);
                var v: u32 = 0;
                v = x(k) orelse 70000;
                v += e(k) catch 70000;
                that(v == 2 * a);
                const i: u32 = e(k) catch |err| switch (err) {
                    error.Bad => 70000,
                };
                that(i == a);
                const j: u32 = x(k) orelse blk: {
                    if (k == 2) break :blk 70000;
                    break :blk y;
                };
                that(j == ([_]u32{ 1, 70000, 300 })[k - 1]);
                const l = x(k) orelse y;
                that(@TypeOf(l) == u16 and l == wide(k));
                const n = e(k) catch y;
                that(@TypeOf(n) == u16 and n == wide(k));
                const o = x(k) orelse if (k == 2) y else @as(u32, 70000);
                that(@TypeOf(o) == u32 and o == ([_]u32{ 1, 300, 70000 })[k - 1]);
                const p = x(k) orelse 7;
                that(@TypeOf(p) == u8 and p == @as(u8, if (one) 1 else 7));
                const q = f32o(k) orelse 2.5;
                that(@TypeOf(q) == f32 and q == @as(f32, if (one) 1.5 else 2.5));
                const r: f64 = f32o(k) orelse 3.5;
                that(r == @as(f64, if (one) 1.5 else 3.5));
                var buf = [_]u8{ 1, 2 };
                const t: []const u8 = m(&buf, k) orelse "abc";
                that(t.len == @as(usize, if (one) 2 else 3));
                const u = em(&buf, k) catch "abcd";
                that(@TypeOf(u) == []const u8 and u.len == @as(usize, if (one) 2 else 4));
                const w: ?[]const u8 = m(&buf, k) orelse null;
                that(if (w) |z| z.len == 2 else !one);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_error_among_values", That + """
            const F = error{ One, Two };
            fn x(k: u8) ?u8 {
                return if (k == 1) k else null;
            }
            fn e(k: u8) F!u8 {
                return switch (k) {
                    1 => error.One,
                    2 => error.Two,
                    else => k,
                };
            }
            fn pick(k: u8) F {
                return if (k == 1) error.One else error.Two;
            }
            fn pickBySwitch(k: u8) F {
                return switch (k) {
                    1 => error.One,
                    else => error.Two,
                };
            }
            fn check(k: u8) void {
                const a = if (k == 1) k else error.Bad;
                that((a catch 9) == ([_]u8{ 1, 9, 9 })[k - 1]);
                const b = if (k == 1) error.Bad else k;
                that((b catch 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const c = switch (k) {
                    1 => error.Bad,
                    2 => k,
                    else => e(k),
                };
                that((c catch 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const d = blk: {
                    if (k == 1) break :blk error.Worse;
                    if (k == 2) break :blk k;
                    break :blk error.Bad;
                };
                that((d catch |err| @as(u8, if (err == error.Worse) 8 else 9)) == ([_]u8{ 8, 2, 9 })[k - 1]);
                const f = if (k == 1) e(3) else k;
                that((f catch 9) == ([_]u8{ 3, 2, 3 })[k - 1]);
                const g = switch (k) {
                    1 => null,
                    2 => error.Bad,
                    else => k,
                };
                that(if (g) |v| (v orelse 8) == ([_]u8{ 8, 0, 3 })[k - 1] else |_| k == 2);
                const h = x(k) orelse if (k == 2) error.Bad else k;
                that((h catch 9) == ([_]u8{ 1, 9, 3 })[k - 1]);
                const i = e(k) catch if (k == 1) error.Bad else k;
                that((i catch 9) == ([_]u8{ 9, 2, 3 })[k - 1]);
                const j = x(k) orelse blk: {
                    if (k == 2) break :blk error.Bad;
                    break :blk k;
                };
                that((j catch 9) == ([_]u8{ 1, 9, 3 })[k - 1]);
                const l = if (k == 1) error.One else error.Two;
                that((l == error.One) == (k == 1) and (pick(k) == l) and (pickBySwitch(k) == l));
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_literals_and_loops", That + """
            const E = enum { a, b, c };
            fn g(k: u8) ?E {
                return if (k == 1) .b else null;
            }
            fn inc(n: u8) u8 {
                return n + 1;
            }
            fn or9(v: ?u8) u8 {
                return v orelse 9;
            }
            fn check(k: u8) void {
                const one = k == 1;
                const a = if (one) E.a else .b;
                that(@TypeOf(a) == E and (a == .a) == one);
                const b = if (one) .a else E.b;
                that(@TypeOf(b) == E and (b == .a) == one);
                const c = switch (k) {
                    1 => .a,
                    2 => E.b,
                    else => .c,
                };
                that(@TypeOf(c) == E and @intFromEnum(c) == k - 1);
                const d = blk: {
                    if (one) break :blk .c;
                    break :blk E.a;
                };
                that((d == .c) == one);
                const e: E = (if (one) .c else .b);
                that((e == .c) == one and (e == .b) != one);
                const f = g(k) orelse .c;
                that(f == @as(E, if (one) .b else .c));
                const h: E = (g(k) orelse if (k == 2) .a else .c);
                that(h == ([_]E{ .b, .a, .c })[k - 1]);
                const i = g(k);
                that((i == .b) == one and (.b != i) != one and (i != .a));
                const u = if (one) k else undefined;
                that(@TypeOf(u) == u8 and (u == 1 or !one));
                const w = blk: {
                    if (!one) break :blk undefined;
                    break :blk [2]u8{ k, 7 };
                };
                that(w.len == 2 and (!one or w[1] == 7));
                that(inc(for ([_]u8{ 4, 1 }) |v| {
                    if (v == k) break v;
                } else 9) == ([_]u8{ 2, 10, 10 })[k - 1]);
                var n = k;
                that((1 + while (n < 5) : (n += 1) {
                    if (n == 3) break n;
                } else 9) == 4);
                that(or9(for ([_]u8{ 4, 1 }) |v| {
                    if (v == k) break v;
                } else null) == ([_]u8{ 1, 9, 9 })[k - 1]);
                that(or9(blk: {
                    if (one) break :blk null;
                    break :blk k;
                }) == ([_]u8{ 9, 2, 3 })[k - 1]);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
        ("peer_number_at_an_optional", That + """
            const S = struct { x: ?f32 = 0.25, n: ?u64 = 7 };
            fn f() ?f32 {
                return 0.1;
            }
            fn g(x: ?f32) f32 {
                return x orelse 0;
            }
            fn e() !?f32 {
                return 0.1;
            }
            fn b(k: u8) ?bool {
                return k > 1;
            }
            fn check(k: u8) void {
                const tenth: f32 = 0.1;
                const long_tenth: f128 = 0.1;
                const c: ?f32 = 0.5;
                const d: ?f32 = 1;
                const h: ?f32 = -0.5;
                that(c.? == 0.5 and d.? == 1 and h.? == -0.5);
                that(f().? == tenth and g(0.1) == tenth and (e() catch null).? == tenth);
                var v: ?f32 = null;
                v = 0.1;
                that(v.? == tenth);
                const s = S{};
                const t = S{ .x = 0.75, .n = 1 };
                that(s.x.? + t.x.? == 1 and s.n.? == 7 and t.n.? == 1);
                const list = [_]?f32{ 0.1, null };
                that(list[0].? == tenth and list[1] == null);
                const i: ?f32 = if (k == 1) 0.1 else null;
                that((i orelse 0) == if (k == 1) tenth else 0);
                const j: ?f32 = if (k == 1) 0.1 else 0.2;
                that((j.? == tenth) == (k == 1));
                const l: ?f128 = 0.1;
                that(l.? == long_tenth and l.? != @as(f128, @as(f64, 0.1)));
                const m: ?f64 = 0.1;
                that(m.? == 0.1);
                const n: ?i64 = -1;
                const o: ?u16 = switch (k) {
                    1 => 700,
                    else => null,
                };
                that(n.? == -1 and (o orelse 9) == @as(u16, if (k == 1) 700 else 9));
                const p: ?bool = k > 1;
                that(p.? == (k > 1) and b(k).? == (k > 1));
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
