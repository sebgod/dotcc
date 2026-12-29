#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #513, a value that is one of several strings or arrays, and of GH #514, a string behind
/// <c>comptime</c>: run by <see cref="ZigOptionalRunTests"/> and compared with zig by the <c>peer_*</c> rows of
/// <see cref="ZigOracleTests"/>. Each checks many values, in the order they are written, and returns 200 when all are right,
/// else the number of the first one whose text or length is wrong. The last one prints, so it returns 0: what a program
/// prints with <c>std.debug.print</c> is compared only then.</summary>
public static class ZigPeerTypePrograms
{
    /// <summary>What every program checks a text with: <c>a</c> as a slice, <c>a.len</c> as the value's own type has it.</summary>
    private const string Want = """
        const std = @import("std");
        var seen: u8 = 0;
        var wrong: u8 = 0;
        fn that(ok: bool) void {
            seen += 1;
            if (!ok and wrong == 0) wrong = seen;
        }
        fn want(got: []const u8, got_len: usize, expected: []const u8) void {
            that(got_len == expected.len and std.mem.eql(u8, got, expected));
        }
        fn sum(comptime Num: type, nums: []const Num) Num {
            var n: Num = 0;
            for (nums) |x| n += x;
            return n;
        }
        fn verdict() u8 {
            return if (wrong == 0) 200 else wrong;
        }

        """;

    /// <summary>The programs as (name, source, exit code, what it prints).</summary>
    public static readonly (string Name, string Source, int Exit, string Output)[] Programs =
    [
        ("peer_text_if_and_switch", Want + """
            fn check(k: u8) void {
                const a = if (k == 1) "abc" else "vwxyz";
                want(a, a.len, if (k == 1) "abc" else "vwxyz");
                const b = switch (k) {
                    1 => "vwxyz",
                    2 => "",
                    else => "abc",
                };
                want(b, b.len, if (k == 1) "vwxyz" else if (k == 2) "" else "abc");
                const c = if (k == 1) "one" else if (k == 2) "second" else "3";
                want(c, c.len, ([_][]const u8{ "one", "second", "3" })[k - 1]);
                const d = switch (k) {
                    1 => "one",
                    else => switch (k) {
                        2 => "second",
                        else => "3",
                    },
                };
                want(d, d.len, c);
                const yes = "yes";
                const no = "no";
                const e = if (k == 1) yes else no;
                want(e, e.len, if (k == 1) "yes" else "no");
                const f = (if (k == 2) "ab" ++ "cd" else "a\x00b");
                want(f, f.len, if (k == 2) "abcd" else "a\x00b");
                const g = if (k == 1) "abc" else "xyz";
                want(g, g.len, if (k == 1) "abc" else "xyz");
                that(@TypeOf(a) == [:0]const u8 and @TypeOf(b) == [:0]const u8 and @TypeOf(f) == [:0]const u8);
                that(a[a.len] == 0 and b[b.len] == 0);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_text_blocks_and_loops", Want + """
            fn check(k: u8) void {
                const a = blk: {
                    if (k == 1) break :blk "abc";
                    if (k == 2) break :blk "vwxyz";
                    break :blk "";
                };
                want(a, a.len, ([_][]const u8{ "abc", "vwxyz", "" })[k - 1]);
                const b = while (k == 1) {
                    break "first";
                } else "or not";
                want(b, b.len, if (k == 1) "first" else "or not");
                const c = for ([_]u8{ 2, 3 }) |x| {
                    if (x == k) break "found";
                } else "nothing";
                want(c, c.len, if (k == 1) "nothing" else "found");
                const d = if (k == 1) inner: {
                    break :inner "a block";
                } else "text";
                want(d, d.len, if (k == 1) "a block" else "text");
                const e = switch (k) {
                    1 => "text",
                    2 => inner: {
                        break :inner "a block";
                    },
                    else => "x",
                };
                want(e, e.len, ([_][]const u8{ "text", "a block", "x" })[k - 1]);
                const f = outer: {
                    const g = inner: {
                        if (k == 1) break :inner "abc";
                        if (k == 2) break :outer "from inside";
                        break :inner "vwxyz";
                    };
                    break :outer g;
                };
                want(f, f.len, ([_][]const u8{ "abc", "from inside", "vwxyz" })[k - 1]);
                const h = sw: switch (k) {
                    1 => break :sw "one",
                    2 => continue :sw 7,
                    7 => break :sw "seven",
                    else => break :sw "none",
                };
                want(h, h.len, ([_][]const u8{ "one", "seven", "none" })[k - 1]);
                const i = blk: {
                    inline for ([_]u8{ 1, 3 }) |x| {
                        if (x == k) break :blk "listed";
                    }
                    break :blk "not listed";
                };
                want(i, i.len, if (k == 2) "not listed" else "listed");
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_text_with_other_pointers", Want + """
            const c5 = [_]u8{ 'v', 'w', 'x', 'y', 'z' };
            fn check(k: u8) void {
                var buf = [_]u8{ 'v', 'w', 'x', 'y', 'z' };
                const long = if (k == 1) "abc" else "vwxyz";
                const s: []const u8 = "vwxyz";
                const z: [:0]const u8 = "vwxyz";
                const m: []u8 = &buf;
                const p: [*:0]const u8 = "vwxyz";
                const a = if (k == 1) "abc" else s;
                want(a, a.len, long);
                const b = if (k != 1) s else "abc";
                want(b, b.len, long);
                const c = if (k == 1) "abc" else z;
                want(c, c.len, long);
                that(@TypeOf(a) == []const u8 and @TypeOf(c) == [:0]const u8);
                const d = if (k == 1) "abc" else m;
                want(d, d.len, long);
                const e = if (k != 1) m else "abc";
                want(e, e.len, long);
                const f = if (k == 1) "abc" else &c5;
                want(f, f.len, long);
                const g = blk: {
                    if (k != 1) break :blk &c5;
                    break :blk "abc";
                };
                want(g, g.len, long);
                const h = if (k == 1) "abcdef"[0..3] else "vwxyz";
                want(h, h.len, long);
                const i = if (k == 1) "abc" else p;
                that(i[2] == long[2] and i[k + 1] == long[k + 1] and (k == 1 or i[4] == 'z') and i[long.len] == 0);
                const j = blk: {
                    if (k == 1) break :blk "abc";
                    if (k == 2) break :blk "vwxyz";
                    break :blk s;
                };
                want(j, j.len, long);
                const n = if (k == 1) "" else m[0..k];
                want(n, n.len, if (k == 1) "" else if (k == 2) "vw" else "vwx");
                const o = if (k == 1) "abc" else &[_]u8{ 'x', 'y', 'z' };
                want(o, o.len, if (k == 1) "abc" else "xyz");
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_text_captures_orelse_and_catch", Want + """
            fn half(k: u8) ?u8 {
                return if (k == 1) null else k;
            }
            fn fail(k: u8) !u8 {
                if (k == 2) return error.LongerName;
                return k;
            }
            fn optionalText(k: u8) ?*const [3:0]u8 {
                if (k == 1) return "abc";
                return null;
            }
            fn textOrError(k: u8) !*const [3:0]u8 {
                if (k == 1) return "abc";
                return error.No;
            }
            fn check(k: u8) void {
                const long = if (k == 1) "abc" else "vwxyz";
                const a = if (half(k)) |v| (if (v == 2) "two" else "three") else "none";
                want(a, a.len, ([_][]const u8{ "none", "two", "three" })[k - 1]);
                const b = if (fail(k)) |_| "fine" else |e| @errorName(e);
                want(b, b.len, if (k == 2) "LongerName" else "fine");
                const c = if (k == 1) "abc" else null;
                that((c == null) == (k != 1));
                if (c) |t| want(t, t.len, "abc");
                const d = c orelse "vwxyz";
                want(d, d.len, long);
                const e = optionalText(k) orelse "vwxyz";
                want(e, e.len, long);
                const f = optionalText(k) orelse blk: {
                    if (k == 2) break :blk "vwxyz";
                    break :blk "q";
                };
                want(f, f.len, ([_][]const u8{ "abc", "vwxyz", "q" })[k - 1]);
                const g = textOrError(k) catch "vwxyz";
                want(g, g.len, long);
                const h = textOrError(k) catch blk: {
                    if (k == 2) break :blk "vwxyz";
                    break :blk "q";
                };
                want(h, h.len, f);
                const o: ?[]const u8 = if (k == 2) "vwxyz" else null;
                const i = if (k == 1) "abc" else o;
                if (i) |t| want(t, t.len, long) else that(k == 3);
                const j = if (optionalText(k)) |t| t else "vwxyz";
                want(j, j.len, long);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_text_uses", Want + """
            const Row = struct { text: []const u8, n: u8 };
            var kept = "xyz";
            fn chosen(k: u8) [:0]const u8 {
                const r = if (k == 1) "abc" else "vwxyz";
                return r;
            }
            fn chosenByBlock(k: u8) []const u8 {
                const r = blk: {
                    if (k == 1) break :blk "abc";
                    break :blk "vwxyz";
                };
                return r;
            }
            fn clobber(n: u8) u8 {
                var b: [64]u8 = undefined;
                for (&b, 0..) |*x, i| x.* = @truncate(i + n);
                return b[n];
            }
            fn lenOf(s: anytype) usize {
                return s.len;
            }
            fn check(k: u8) void {
                const long = if (k == 1) "abc" else "vwxyz";
                const r = chosen(k);
                const s = chosenByBlock(k);
                that(clobber(k) == k + k);
                want(r, r.len, long);
                want(s, s.len, long);
                var v = if (k == 1) "abc" else "vwxyz";
                want(v, v.len, long);
                v = if (k == 3) "something longer" else v;
                want(v, v.len, if (k == 3) "something longer" else long);
                v = v[1..];
                want(v, v.len, if (k == 1) "bc" else if (k == 2) "wxyz" else "omething longer");
                var w = "abc";
                w = if (k == 1) "def" else "ghi";
                want(w, w.len, if (k == 1) "def" else "ghi");
                w = "jkl";
                kept = w;
                want(kept, kept.len, "jkl");
                that(lenOf(long) == long.len and lenOf(if (k == 1) "abc" else "vwxyz") == long.len);
                if (std.mem.eql(u8, if (k == 1) "abc" else "vwxyz", "abc")) that(k == 1) else that(k != 1);
                var n: usize = 0;
                for (long) |_| n += 1;
                for (if (k == 1) "abc" else "vwxyz") |_| n += 1;
                that(n == 2 * long.len);
                var buf: [32]u8 = undefined;
                @memcpy(buf[0..long.len], long);
                want(buf[0..long.len], long.len, long);
                const row: Row = .{ .text = long, .n = k };
                const rows = [_][]const u8{ long, "q" };
                want(row.text, row.text.len, rows[0]);
                const part = long[0..2];
                want(part, part.len, if (k == 1) "ab" else "vw");
                that(long.ptr[1] == long[1]);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_array_pointers", Want + """
            const Cell = struct { v: u8 };
            fn check(k: u8) void {
                const a = if (k == 1) &[_]i32{ 1, 2, 3 } else &[_]i32{ 4, 5, 6, 7, 8 };
                that(a.len == @as(usize, if (k == 1) 3 else 5) and sum(i32, a) == @as(i32, if (k == 1) 6 else 30));
                const b = switch (k) {
                    1 => &[_]u16{1},
                    2 => &[_]u16{ 2, 3 },
                    else => &[_]u16{ 4, 5, 6 },
                };
                that(b.len == k and sum(u16, b) == ([_]u16{ 1, 5, 15 })[k - 1]);
                const all4 = [_]u32{ 1, 2, 3, 4 };
                const c = if (k == 1) &all4 else all4[1..k];
                that(sum(u32, c) == ([_]u32{ 10, 2, 5 })[k - 1]);
                var buf = [_]u8{ 65, 66, 67, 68 };
                const d = if (k == 1) &buf else buf[0..k];
                d[0] = 90;
                that(buf[0] == 90 and d.len == ([_]usize{ 4, 2, 3 })[k - 1]);
                const x = [_]u8{ 1, 2 };
                const y = [_]u8{ 3, 4 };
                const e = if (k == 1) &x else &y;
                that(e.len == 2 and e[1] == @as(u8, if (k == 1) 2 else 4) and @TypeOf(e) == *const [2]u8);
                const f = if (k == 1) &[_]Cell{.{ .v = 1 }} else &[_]Cell{ .{ .v = 2 }, .{ .v = 3 } };
                var n: u8 = 0;
                for (f) |t| n += t.v;
                that(f.len == @as(usize, if (k == 1) 1 else 2) and n == @as(u8, if (k == 1) 1 else 5));
                const g = if (k == 1) &[_][]const u8{"a"} else &[_][]const u8{ "bc", "def" };
                that(g.len == @as(usize, if (k == 1) 1 else 2));
                want(g[g.len - 1], g[g.len - 1].len, if (k == 1) "a" else "def");
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_tuples", Want + """
            fn check(k: u8) void {
                const long = if (k == 1) "abc" else "vwxyz";
                const name, const n = if (k == 1) .{ "abc", k } else .{ "vwxyz", k };
                want(name, name.len, long);
                that(n == k);
                const level, const color = switch (k) {
                    1 => .{ "error", "\x1b[31m" },
                    2 => .{ "warning", "\x1b[1;33m" },
                    else => .{ "info", "" },
                };
                want(level, level.len, ([_][]const u8{ "error", "warning", "info" })[k - 1]);
                that(color.len == ([_]usize{ 5, 7, 0 })[k - 1]);
                const t = blk: {
                    if (k == 1) break :blk .{ "abc", @as(u8, 200) };
                    break :blk .{ "vwxyz", @as(u8, 100) };
                };
                want(t[0], t[0].len, long);
                const x = .{ "abc", k };
                const y = .{ "vwxyz", k };
                const u = if (k == 1) x else y;
                want(u[0], u[0].len, long);
                const s: []const u8 = "vwxyz";
                const v = if (k == 1) .{ "abc", @as(u8, 200) } else .{ s, @as(u16, 1000) };
                want(v[0], v[0].len, long);
                that(v[1] == @as(u16, if (k == 1) 200 else 1000));
                const w = if (k == 1) .{ "vwxyz", k } else if (k == 2) .{ "abc", k } else .{ "xyz", k };
                want(w[0], w[0].len, ([_][]const u8{ "vwxyz", "abc", "xyz" })[k - 1]);
                const q = if (k == 1) .{ .{ "abc", k }, k } else .{ .{ "vwxyz", k }, k };
                want(q[0][0], q[0][0].len, long);
            }
            pub fn main() u8 {
                for ([_]u8{ 1, 2, 3 }) |k| check(k);
                return verdict();
            }
            """, 200, ""),
        ("peer_comptime_text", Want + """
            const file = "file";
            const by_block = blk: {
                break :blk "abc";
            };
            const by_choice = blk: {
                if (file.len == 9) break :blk "no";
                break :blk "abcd";
            };
            const C = struct {
                const text = blk: {
                    break :blk "abc";
                };
                const other = if (file.len == 9) "no" else "abcd";
            };
            fn size(comptime s: []const u8) usize {
                return s.len;
            }
            fn keptText() []const u8 {
                const a = comptime "abcdefgh";
                return a;
            }
            fn clobber(n: u8) u8 {
                var b: [64]u8 = undefined;
                for (&b, 0..) |*x, i| x.* = @truncate(i + n);
                return b[n];
            }
            pub fn main() u8 {
                const a = comptime "abc";
                want(a, a.len, "abc");
                const b = comptime file;
                want(b, b.len, "file");
                const local = "local text";
                const l = comptime local;
                want(l, l.len, "local text");
                const c = comptime blk: {
                    break :blk "abc";
                };
                want(c, c.len, "abc");
                const d = comptime blk: {
                    if (file.len == 9) break :blk "no";
                    break :blk "abcd";
                };
                want(d, d.len, "abcd");
                const e = comptime ("ab" ++ "c");
                want(e, e.len, "abc");
                const f = comptime std.fmt.comptimePrint("{d}", .{123});
                want(f, f.len, "123");
                const g = comptime "abc".*;
                want(&g, g.len, "abc");
                var h = comptime "abc";
                h = "xyz";
                want(h, h.len, "xyz");
                want(comptime "abc", (comptime "abc").len, "abc");
                that(size(comptime "abc") == 3 and size(comptime file) == 4 and size(comptime ("ab" ++ "c")) == 3);
                that(size(comptime blk: {
                    break :blk "abc";
                }) == 3);
                const i: [a.len]u8 = @splat(65);
                want(&i, i.len, "AAA");
                want(by_block, by_block.len, "abc");
                want(by_choice, by_choice.len, "abcd");
                want(C.text, C.text.len, "abc");
                want(C.other, C.other.len, "abcd");
                const j = keptText();
                that(clobber(7) == 14);
                want(j, j.len, "abcdefgh");
                return verdict();
            }
            """, 200, ""),
        ("peer_of_all_at_once", Want + """
            const E = enum { a, b };
            fn clamp(val: anytype, lower: anytype, upper: anytype) @TypeOf(val, lower, upper) {
                const T = @TypeOf(val, lower, upper);
                const r: T = if (val < lower) lower else if (val > upper) upper else val;
                return r;
            }
            fn first(a: anytype, b: anytype) @TypeOf(a, b) {
                return a;
            }
            fn len(x: anytype) usize {
                return x.len;
            }
            // Two of the strings would meet at a slice, but each of them goes where the pointer to many does.
            fn texts(k: u8, z: [*:0]const u8) void {
                const a = switch (k) {
                    1 => "",
                    2 => "a",
                    else => z,
                };
                that(@TypeOf(a) == [*:0]const u8 and a[0] == ([_]u8{ 0, 'a', 'z' })[k - 1]);
                const name, const n = switch (k) {
                    1 => .{ "one", 1 },
                    2 => .{ "second", 2 },
                    else => .{ z, k },
                };
                that(name[0] == "osz"[k - 1] and n == k);
                const b, const c = switch (k) {
                    1 => .{ "one", z },
                    2 => .{ "second", "2" },
                    else => .{ z, "" },
                };
                that(b[1] == "nee"[k - 1] and c[0] == ([_]u8{ 'z', '2', 0 })[k - 1]);
            }
            fn besideUndefined(k: u8) void {
                const a = if (k == 1) "ab" else undefined;
                that(a.len == 2 and len(a) == 2 and @TypeOf(a) == *const [2:0]u8);
                if (k == 1) want(a, a.len, "ab");
                const b = switch (k) {
                    1 => "abc",
                    2 => "vwxyz",
                    else => undefined,
                };
                that(@TypeOf(b) == [:0]const u8);
                if (k == 2) want(b, b.len, "vwxyz");
            }
            fn numbers(k: u8, i: i16, f: f32, g: f64) void {
                that(@TypeOf(k, i) == i16 and @TypeOf(i, k) == i16 and @TypeOf(1, k, 2) == u8 and @TypeOf(k, 300) == u8 and @TypeOf(1, 2) == comptime_int);
                that(@TypeOf(f, g) == f64 and @TypeOf(g, f, 1) == f64 and @TypeOf(1, f) == f32 and @TypeOf(k == 1, true) == bool);
                const s: i8 = -1;
                that(@TypeOf(s, k) == i8 and @TypeOf(k, s) == u8 and @TypeOf(k, undefined) == u8 and @TypeOf(undefined, i) == i16);
                that(clamp(k, 0, 2) == @min(k, 2) and clamp(i, k, 700) == k and clamp(k, @as(u16, 300), 700) == 300);
                that(@TypeOf(clamp(k, 0, 2)) == u8 and @TypeOf(clamp(k, @as(u16, 300), 700)) == u16 and @sizeOf(@TypeOf(first(k, i))) == 2);
            }
            fn others(k: u8, o: ?u8, w: u16, e: E, z: [*:0]const u8, s: []const u8) void {
                const l2 = [_]u8{ 1, 2 };
                const l3 = [_]u8{ 1, 2, 3 };
                that(@TypeOf(k, null) == ?u8 and @TypeOf(o, k) == ?u8 and @TypeOf(1, o, k) == ?u8 and @TypeOf(w, o) == ?u16);
                that(@TypeOf("ab", "cd") == *const [2:0]u8 and @TypeOf("ab", "cde") == [:0]const u8 and @TypeOf("ab", s) == []const u8);
                that(@TypeOf("", "a", z) == [*:0]const u8 and @TypeOf(z, "foo", "ba") == [*:0]const u8);
                that(@TypeOf(&l2, &l3) == []const u8 and @TypeOf(&l2, &l2) == *const [2]u8 and @TypeOf(l2, l2) == [2]u8);
                that(@TypeOf(e, E.a) == E and @TypeOf(.b, e) == E);
                const f = first("ab", s);
                want(f, f.len, "ab");
            }
            pub fn main() u8 {
                var k: u8 = 1;
                while (k < 4) : (k += 1) {
                    texts(k, "zed");
                    besideUndefined(k);
                    numbers(k, -300, 1.5, 2.5);
                    others(k, null, 700, .b, "zed", "slice");
                }
                return verdict();
            }
            """, 200, ""),
        ("peer_printed_text", """
            const std = @import("std");
            fn show(k: u8) void {
                const a = if (k == 1) "abc" else "vwxyz";
                std.debug.print("{s} {d} {s}|", .{ a, a.len, if (k == 1) "-" else "" });
                const c = [_]u8{ 65, 66, 67 };
                const b = if (k == 1) "xyz" else &c;
                std.debug.print("{s} {s} {s}|", .{ b, c, &c });
                std.debug.print("{s}\n", .{switch (k) {
                    1 => "one",
                    else => "other",
                }});
            }
            pub fn main() void {
                show(1);
                show(2);
                const n = "c\x00d";
                std.debug.print("{s}|{s}|{s}\n", .{ "a\x00b", n, if (n.len == 3) "e\x00f" else "" });
            }
            """, 0, "abc 3 -|xyz ABC ABC|one\nvwxyz 5 |ABC ABC ABC|other\na\0b|c\0d|e\0f"),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name, source and exit code.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source, p.Exit });
}
