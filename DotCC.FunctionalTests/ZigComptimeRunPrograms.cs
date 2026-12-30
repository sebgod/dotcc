#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of a function that <c>comptime</c> calls for what it does or finds wrong, not for a value
/// (<c>comptime check()</c>, <c>try comptime check()</c>, GH #606), of functions that give the same when they run and when
/// they are evaluated, and of ones that ask which it is (<c>@inComptime()</c>, GH #611). Run by
/// <see cref="ZigOptionalRunTests"/> and compared with zig by the <c>comptime_*</c> rows of <see cref="ZigOracleTests"/>. Each
/// checks many values, in the order they are written, and returns 200 when all are right, else the number of the first wrong
/// one.</summary>
public static class ZigComptimeRunPrograms
{
    /// <summary>A sum of values, which two evaluations of one function are compared by.</summary>
    private const string Sum = """
        const Sum = struct {
            v: i64 = 7,
            fn put(self: *Sum, n: i64) void {
                self.v = @rem(self.v * 31 + n + 1000, 65521);
            }
        };

        """;

    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("comptime_calls_without_a_value", ZigPlacePrograms.That + """
            const S = struct {
                n: u8 = 1,
                l: [3]u8 = .{ 1, 2, 3 },
                fn add(self: *S, k: u8) void {
                    self.n += k;
                    self.l[1] += k;
                }
                fn check(self: *const S, want: u8) !void {
                    if (self.n != want) return error.Wrong;
                }
            };
            fn need(ok: bool) !void {
                if (!ok) return error.Needed;
            }
            fn both() !void {
                var s: S = .{};
                s.add(4);
                try s.check(5);
                try need(s.l[1] == 6);
                for (0..3) |i| s.add(@intCast(i));
                try need(s.n == 8);
            }
            fn sums(comptime T: type, n: T) !void {
                var sum: T = 0;
                var i: T = 1;
                while (i <= n) : (i += 1) sum += i;
                try need(sum == n * (n + 1) / 2);
            }
            fn nothing(n: u8) void {
                var k = n;
                k += 1;
                if (k == 0) unreachable;
            }
            fn fails(n: u8) !void {
                if (n == 1) return error.One;
                if (n == 2) try need(false);
            }
            fn found(n: u8) !u8 {
                if (n > 3) return error.TooBig;
                return n + 1;
            }
            fn all() !void {
                try both();
                try comptime both();
                comptime nothing(3);
                try comptime sums(u8, 10);
                try comptime sums(u64, 100);
                try comptime need(@sizeOf(S) == 4);
            }
            pub fn main() u8 {
                all() catch return 100;
                (comptime fails(0)) catch return 101;
                that(if (comptime fails(1)) |_| false else |e| e == error.One);
                that(if (comptime fails(2)) |_| false else |e| e == error.Needed);
                that(if (comptime fails(3)) |_| true else |_| false);
                that(((comptime found(2)) catch 9) == 3);
                that(((comptime found(4)) catch 9) == 9);
                const three = (comptime found(2)) catch return 102;
                that(three == 3);
                const kept: anyerror!u8 = comptime found(7);
                that(if (kept) |_| false else |e| e == error.TooBig);
                const good: anyerror!u8 = comptime found(1);
                that((good catch 0) == 2);
                return verdict();
            }
            """),
        ("comptime_assertions", ZigPlacePrograms.That + """
            const std = @import("std");
            const S = struct { a: u8 = 1, l: [2]u8 = .{ 3, 4 } };
            fn low(k: u8) error{Low}!u8 {
                return if (k < 3) error.Low else k;
            }
            fn checks(k: u8) !void {
                var s: S = .{};
                s.a += k;
                try std.testing.expect(s.a == k + 1);
                try std.testing.expectEqual(k + 1, s.a);
                try std.testing.expectEqual(S{ .a = k + 1 }, s);
                try std.testing.expectEqualSlices(u8, &.{ 3, 4 }, &s.l);
                try std.testing.expectEqualStrings("abc", "abcd"[0..3]);
                try std.testing.expectError(error.Low, low(k));
                const none: ?u8 = if (k > 9) k else null;
                try std.testing.expectEqual(@as(?u8, null), none);
            }
            fn only(k: u8) !void {
                try std.testing.expect(k == 9);
            }
            fn all() !void {
                try checks(1);
                try comptime checks(1);
                try comptime checks(2);
                try comptime only(9);
            }
            pub fn main() u8 {
                that(if (all()) |_| true else |_| false);
                that(if (only(1)) |_| false else |_| true);
                that(if (comptime only(1)) |_| false else |_| true);
                return verdict();
            }
            """),
        ("comptime_and_defer", ZigPlacePrograms.That + Sum + """
            const S = struct { v: u8 = 1, l: [2]u8 = .{ 1, 2 } };
            fn bad(sum: *Sum, n: u8) !u8 {
                sum.put(n);
                if (n > 1) return error.Big;
                return n;
            }
            fn order(sum: *Sum) void {
                defer sum.put(1);
                defer {
                    defer sum.put(2);
                    sum.put(3);
                }
                sum.put(4);
            }
            fn early(sum: *Sum, k: u8) u8 {
                defer sum.put(5);
                if (k == 1) return 6;
                defer sum.put(7);
                sum.put(8);
                return 9;
            }
            fn failing(sum: *Sum, k: u8) !u8 {
                defer sum.put(10);
                errdefer sum.put(11);
                const x = try bad(sum, k);
                errdefer sum.put(12);
                if (k == 0) return error.Zero;
                return x + 1;
            }
            fn loops(sum: *Sum) void {
                var i: u8 = 0;
                while (i < 5) : (i += 1) {
                    defer sum.put(i);
                    if (i == 1) continue;
                    if (i == 3) break;
                    sum.put(13);
                }
            }
            fn labels(sum: *Sum) u8 {
                const w: u8 = blk: {
                    defer sum.put(14);
                    if (sum.v > 0) break :blk 15;
                    break :blk 16;
                };
                sum.put(w);
                return w;
            }
            fn taken(s: *S) S {
                defer s.v = 90;
                defer s.l[1] = 91;
                return s.*;
            }
            fn all(k: u8) i64 {
                var sum: Sum = .{};
                order(&sum);
                sum.put(early(&sum, k));
                sum.put(failing(&sum, k) catch |e| if (e == error.Zero) 100 else 101);
                loops(&sum);
                sum.put(labels(&sum));
                var s: S = .{};
                const t = taken(&s);
                sum.put(t.v);
                sum.put(t.l[1]);
                sum.put(s.v);
                sum.put(s.l[1]);
                return sum.v;
            }
            pub fn main() u8 {
                var k: u8 = 0;
                while (k < 3) : (k += 1) {
                    const evaluated = switch (k) {
                        0 => comptime all(0),
                        1 => comptime all(1),
                        else => comptime all(2),
                    };
                    that(all(k) == evaluated);
                }
                that(all(0) != all(1) and all(1) != all(2));
                return verdict();
            }
            """),
        ("comptime_gives_what_runs", ZigPlacePrograms.That + Sum + """
            const I = struct { v: u8 = 1, w: u16 = 2 };
            const S = struct { v: u8 = 1, i: I = .{}, l: [3]u8 = .{ 1, 2, 3 }, o: ?u8 = 4, p: ?*const I = null };
            fn number(sum: *Sum, k: u8) void {
                var o: ?u8 = 250;
                o.? += k;
                o.? +%= 9;
                sum.put(o.?);
                o.? = if (k == 1) 5 else 6;
                if (o) |x| sum.put(x);
                var f: ?f32 = 1.5;
                f.? *= 0.1;
                sum.put(@intFromFloat(f.? * 100000));
                var u: ?u64 = 1 << 40;
                u.? /= 1 << 30;
                sum.put(@intCast(u.?));
                var n: ?u8 = null;
                sum.put(n orelse 77);
                n = k;
                sum.put(n orelse 77);
            }
            fn parts(sum: *Sum, k: u8) void {
                var s: ?S = .{};
                s.?.v = 5 + k;
                s.?.i.w = 300;
                s.?.l[k] += 5;
                s.?.o.? += k;
                const before = s.?;
                s.?.i = .{ .v = 9 };
                s.?.l = .{ 7, 8, 9 };
                sum.put(before.v);
                sum.put(before.i.w);
                sum.put(before.l[k]);
                sum.put(before.o.?);
                sum.put(s.?.i.w);
                sum.put(s.?.l[k]);
                for (&s.?.l) |*x| x.* += 1;
                for (s.?.l) |x| sum.put(x);
            }
            fn pointers(sum: *Sum, k: u8) void {
                const none: ?*const I = null;
                const some: ?*const I = &.{ .v = 8 };
                if (none) |x| sum.put(x.v) else sum.put(60);
                if (some) |x| sum.put(x.v) else sum.put(61);
                sum.put(if (some != null and none == null) 62 else 63);
                const i: I = .{ .v = 30 + k };
                const s: S = .{ .p = &i };
                sum.put(if (s.p) |x| x.v else 64);
                var a = [_]u8{ 1, 2, 3 };
                const x = &a[k];
                const y = &a[k];
                const z = &a[0];
                x.* += 40;
                sum.put(y.*);
                sum.put(if (x == y) 65 else 66);
                sum.put(if (x == z) 67 else 68);
            }
            fn numbers(sum: *Sum, k: u8) void {
                const zero: f64 = @floatFromInt(k - k);
                const nan = zero / zero;
                sum.put(if (nan == nan) 70 else 71);
                sum.put(if (nan < 1 or nan > 1 or nan <= 1 or nan >= 1) 72 else 73);
                sum.put(if (nan != nan) 74 else 75);
                sum.put(if (zero == -zero) 76 else 77);
                sum.put(if (1 / zero > 1e300) 78 else 79);
                var i: i8 = 100;
                i +%= @intCast(k * 50);
                sum.put(i);
                i = @divTrunc(i, 7);
                sum.put(@rem(i, 5));
            }
            fn all(comptime f: fn (*Sum, u8) void, k: u8) i64 {
                var sum: Sum = .{};
                f(&sum, k);
                return sum.v;
            }
            fn same(comptime f: fn (*Sum, u8) void) void {
                var k: u8 = 1;
                _ = &k;
                that(all(f, k) == comptime all(f, 1));
                that(all(f, k + 1) == comptime all(f, 2));
                that(all(f, k) != all(f, k + 1));
            }
            pub fn main() u8 {
                same(number);
                same(parts);
                same(pointers);
                same(numbers);
                return verdict();
            }
            """),
        ("comptime_byte_swap", ZigPlacePrograms.That + """
            fn swapped(comptime T: type, comptime n: T, want: T) void {
                var k = n;
                _ = &k;
                that(@byteSwap(k) == want);
                that((comptime @byteSwap(n)) == want);
                that(@byteSwap(@byteSwap(k)) == n);
            }
            fn lanes(comptime T: type, a: T, b: T) bool {
                var v: @Vector(4, T) = .{ a, b, 0, a };
                _ = &v;
                const w = @byteSwap(v);
                return w[0] == @byteSwap(a) and w[1] == @byteSwap(b) and w[2] == 0 and w[3] == w[0];
            }
            pub fn main() u8 {
                swapped(u8, 0x12, 0x12);
                swapped(u16, 0x1234, 0x3412);
                swapped(u24, 0x123456, 0x563412);
                swapped(u32, 0x12345678, 0x78563412);
                swapped(u40, 0x123456789a, 0x9a78563412);
                swapped(u48, 0x123456789abc, 0xbc9a78563412);
                swapped(u56, 0x123456789abcde, 0xdebc9a78563412);
                swapped(u64, 0x123456789abcdef1, 0xf1debc9a78563412);
                swapped(i8, -50, -50);
                swapped(i16, 0x12f4, -3054);
                swapped(i24, 0x1234f6, -642030);
                swapped(i32, 0x123456f8, -128568302);
                swapped(i40, 0x12345678fa, -23750888430);
                swapped(i48, -3, -2199023255553);
                swapped(i56, 0x12, 0x12000000000000);
                swapped(u0, 0, 0);
                swapped(usize, 1, 1 << 56);
                that(lanes(u16, 0x0102, 7));
                that(lanes(u24, 0x010203, 7));
                that(lanes(i24, -2, 0x010203));
                that(lanes(u32, 0x01020304, 7));
                that(lanes(u40, 0x0102030405, 7));
                that(lanes(u64, 0x0102030405060708, 7));
                return verdict();
            }
            """),
        ("comptime_asked", ZigPlacePrograms.That + """
            const E = enum { run, at };
            fn held() u8 {
                const x = @inComptime();
                const y: bool = !x;
                return @as(u8, @intFromBool(x)) * 4 + @as(u8, @intFromBool(y)) * 2 + @intFromBool(@inComptime());
            }
            fn stored(k: u8) u8 {
                const S = struct {
                    a: bool,
                    n: u8,
                    fn twice(s: @This()) u8 {
                        return if (@inComptime()) s.n * 2 else s.n * 3;
                    }
                };
                const s: S = .{ .a = @inComptime(), .n = k };
                var o: ?bool = @inComptime();
                if (o) |v| {
                    if (v) return s.twice() + 1;
                }
                o = null;
                return if (s.a) 9 else s.twice();
            }
            fn sized() usize {
                const n = if (@inComptime()) 4 else 5;
                var a: [n]u8 = undefined;
                a[0] = 1;
                return a.len;
            }
            fn picked() E {
                return switch (@inComptime()) {
                    true => .at,
                    false => .run,
                };
            }
            fn told(comptime b: bool) u8 {
                return if (b) 1 else 2;
            }
            fn argument() u8 {
                return told(@inComptime()) * 10 + plain(@inComptime());
            }
            fn plain(b: bool) u8 {
                return if (b) 1 else 2;
            }
            fn more(k: u8) bool {
                if (@inComptime()) return k > 5;
                return k > 3;
            }
            fn generic(comptime T: type, k: T) u8 {
                if (more(5) and k > 0) return 1;
                if (!more(5) or k == 7) return 3;
                return 2;
            }
            fn count(comptime T: type) T {
                var n: T = 0;
                inline for (0..3) |i| {
                    if (@inComptime()) n += 1 else n += i;
                    const x = @inComptime();
                    if (x and i == 1) n += 10;
                }
                while (n < 6 and !@inComptime()) n += 2;
                return n;
            }
            fn Sized() type {
                if (@inComptime()) return [3]u8;
                return [4]u8;
            }
            fn asks() bool {
                return @inComptime();
            }
            fn steps(n: u8) u8 {
                if (n == 0) return if (asks()) 1 else 2;
                return steps(n - 1) + 1;
            }
            fn swap(a: *u8, b: *u8) void {
                const t = a.*;
                a.* = b.*;
                b.* = if (@inComptime()) t + 1 else t;
            }
            fn swaps(k: u8) u8 {
                var l = [_]u8{ k, k + 1 };
                swap(&l[0], &l[1]);
                return l[0] * 10 + l[1];
            }
            pub fn main() u8 {
                that(held() == 2);
                that((comptime held()) == 5);
                that(stored(3) == 9);
                that((comptime stored(3)) == 7);
                that(sized() == 5);
                that((comptime sized()) == 4);
                that(picked() == .run);
                that((comptime picked()) == .at);
                that(argument() == 12);
                that((comptime argument()) == 11);
                that(generic(u8, 1) == 1);
                that((comptime generic(u8, 1)) == 3);
                that(generic(u8, 0) == 2);
                that(count(u16) == 7);
                that((comptime count(u16)) == 13);
                that(@sizeOf(Sized()) == 3);
                that(steps(2) == 4);
                that((comptime steps(3)) == 4);
                that(swaps(1) == 21);
                that((comptime swaps(1)) == 22);
                return verdict();
            }
            """),
        ("comptime_assertion_errors", ZigPlacePrograms.That + """
            const std = @import("std");
            fn low(k: u8) !u8 {
                if (k == 0) return error.Low;
                if (k == 1) return error.High;
                return k;
            }
            fn check(k: u8) !void {
                switch (k) {
                    0 => try std.testing.expect(k == 6),
                    1 => try std.testing.expectError(error.Low, low(0)),
                    else => return error.Own,
                }
            }
            fn code(k: u8) u8 {
                check(k) catch |e| return switch (e) {
                    error.TestUnexpectedResult => 1,
                    error.TestUnexpectedError, error.TestExpectedError => 2,
                    error.Own => 3,
                };
                return 4;
            }
            fn told(k: u8) u8 {
                check(k) catch |e| return if (e == error.TestUnexpectedResult) 1 else 3;
                return 4;
            }
            fn only(k: u8) !void {
                check(k) catch |e| {
                    if (e != error.TestUnexpectedResult) return e;
                };
            }
            pub fn main() u8 {
                that(code(0) == 1);
                that(code(1) == 4);
                that(code(2) == 3);
                that((comptime told(0)) == 1);
                that((comptime told(1)) == 4);
                that((comptime told(2)) == 3);
                that(if (only(0)) |_| true else |_| false);
                that(if (only(2)) |_| false else |e| e == error.Own);
                check(0) catch |e| that(std.mem.eql(u8, @errorName(e), "TestUnexpectedResult"));
                check(0) catch |e| that(e == error.TestUnexpectedResult);
                that(seen == 10);
                return verdict();
            }
            """),
        // All of the operand of a `comptime` is computed at compile time (GH #164): an untaken side is never analysed, and
        // every function that it calls is told so. Each function gives another value when it runs.
        ("comptime_whole_operands", ZigPlacePrograms.That + """
            const std = @import("std");
            const Order = enum { lt, eq, gt };
            fn t() bool {
                return @inComptime();
            }
            fn no() bool {
                return !@inComptime();
            }
            fn w() u8 {
                return if (@inComptime()) 1 else 2;
            }
            fn cmp() Order {
                return if (@inComptime()) .gt else .lt;
            }
            const St = struct {
                n: u8,
                fn take(self: St, x: ?u8) ?u8 {
                    if (x) |v| return v;
                    return if (self.n == 0) null else self.n + w();
                }
            };
            const full = St{ .n = 4 };
            const empty = St{ .n = 0 };
            fn good() error{Bad}!u8 {
                return w() + 6;
            }
            fn bad() error{Bad}!u8 {
                return if (@inComptime()) error.Bad else 3;
            }
            fn g(e: anyerror) u8 {
                return if (e == error.Bad) w() + 20 else 0;
            }
            fn may() error{Bad}!void {
                if (!@inComptime()) return error.Bad;
            }
            fn id(x: u8) u8 {
                return x;
            }
            const Name = struct {
                b: [2]u8 = .{ 'a', 'b' },
                fn slice(self: *const Name) []const u8 {
                    return &self.b;
                }
            };
            const s: Name = .{};
            fn yes() bool {
                return comptime (t() or @compileError("untaken"));
            }
            fn five() u8 {
                return comptime (full.take(null) orelse @compileError("few"));
            }
            pub fn main() u8 {
                that(yes());
                that(five() == 5);
                that((comptime (w() + w() * 3)) == 4);
                that(comptime (no() or t()));
                that(!(comptime (no() and @compileError("untaken"))));
                that(comptime (t() and t()));
                that(comptime (cmp() == .gt));
                that((comptime (empty.take(null) orelse w() + 8)) == 9);
                that((comptime (empty.take(null) orelse full.take(null) orelse @compileError("x"))) == 5);
                that((comptime (good() catch unreachable)) == 7);
                that((comptime (good() catch @compileError("untaken"))) == 7);
                that((comptime (bad() catch |e| g(e))) == 21);
                that((comptime (bad() catch w() + 30)) == 31);
                comptime (may() catch return 9);
                const typed: u8 = comptime (w() + 4);
                that(typed == 5);
                const flag: bool = comptime (no() or t());
                that(flag);
                that(id(comptime (w() + 5)) == 6);
                const list = [_]u8{ comptime (w() + 2), w() };
                that(list[0] == 3 and list[1] == 2);
                var rounds: u8 = 0;
                for (0..comptime (w() * 3)) |_| rounds += 1;
                that(rounds == 3);
                var steps: u8 = 0;
                while (steps < comptime (w() + 1)) steps += 1;
                that(steps == 2);
                that(switch (comptime (w() + 1)) {
                    2 => true,
                    else => false,
                });
                const some: ?u8 = comptime (full.take(null) orelse null);
                that(some.? == 5);
                if (comptime (empty.take(null) orelse full.take(null))) |x| that(x == 5) else that(false);
                const joined = comptime (s.slice() ++ "cd");
                that(std.mem.eql(u8, joined, "abcd"));
                return verdict();
            }
            """),
        // `comptime` takes everything to its right, as in zig's grammar (GH #164): the ten programs of the issue, each in
        // a container of its own, written without parentheses. Each gives another answer if `comptime` takes less.
        ("comptime_takes_the_rest", ZigPlacePrograms.That + """
            const A = struct {
                fn t() bool { return false; }
                fn w() bool { return @inComptime(); }
                pub fn main() u8 { const x = comptime t() or w(); return if (x) 1 else 0; }
            };
            const B = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { return comptime w() + w() * 10; }
            };
            const C = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { const a = [_]u8{ comptime w() + w(), w() }; return a[0] * 10 + a[1]; }
            };
            const D = struct {
                fn w() ?u8 { return if (@inComptime()) null else 2; }
                fn k() u8 { return if (@inComptime()) 5 else 6; }
                pub fn main() u8 { return comptime w() orelse k(); }
            };
            const E = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { return if (comptime w() == 1 and w() == 1) 7 else 8; }
            };
            const F = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { const x = !comptime (w() == 1) or w() == 2; return if (x) 3 else 4; }
            };
            const G = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                fn f(a: u8, b: u8) u8 { return a * 10 + b; }
                pub fn main() u8 { return f(comptime w() + 0, w()) + f(0, comptime w() * w()); }
            };
            const H = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { var n: u8 = 0; while (n < comptime w() + w()) n += 1; return n; }
            };
            const I = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { return switch (comptime w() + w()) { 2 => 5, 3 => 6, else => 7 }; }
            };
            const J = struct {
                fn w() u8 { return if (@inComptime()) 1 else 2; }
                pub fn main() u8 { return w() + comptime w() + w(); }
            };
            pub fn main() u8 {
                that(A.main() == 1);
                that(B.main() == 11);
                that(C.main() == 22);
                that(D.main() == 5);
                that(E.main() == 7);
                that(F.main() == 4);
                that(G.main() == 13);
                that(H.main() == 2);
                that(I.main() == 5);
                that(J.main() == 4);
                return verdict();
            }
            """),
        ("comptime_written_order", ZigPlacePrograms.That + """
            const St = struct {
                n: u8 = 0,
                fn next(self: *St) u8 { self.n += 1; return self.n; }
                fn maybe(self: *St) ?u8 { self.n += 1; return if (self.n > 9) null else self.n; }
                fn none(self: *St) ?u8 { self.n += 1; return null; }
                fn flag(self: *St) bool { self.n += 1; return true; }
                fn down(self: *St) bool { self.n += 1; return false; }
            };
            fn f(a: u8, b: u8) u8 { return a * 10 + b; }
            fn e(s: *St) error{Bad}!u8 { s.n += 1; return if (s.n > 9) error.Bad else s.n; }
            const P = struct { a: u8, b: u8 };
            fn caught() u8 { comptime var s: St = .{}; return comptime f(s.next(), e(&s) catch 0); }
            fn absent() u8 { comptime var s: St = .{}; return comptime f(s.next(), s.none() orelse s.next()); }
            fn field() u8 {
                comptime var s: St = .{};
                const p = comptime P{ .a = s.next(), .b = s.maybe() orelse 0 };
                return p.a * 10 + p.b;
            }
            fn grouped() u8 { comptime var s: St = .{}; return comptime (s.next() * 10 + (s.maybe() orelse 0)); }
            fn bare() u8 { comptime var s: St = .{}; return comptime s.next() * 10 + (s.maybe() orelse 0); }
            fn read() u8 { comptime var s: St = .{}; return comptime s.n * 100 + (s.maybe() orelse 0) * 10 + s.n; }
            fn value() u8 { comptime var s: St = .{}; return comptime f(s.next(), if (s.flag()) s.next() else 0); }
            fn both() u8 {
                comptime var s: St = .{};
                if (comptime s.flag() and s.flag()) return comptime s.next();
                return 99;
            }
            fn kept() u8 {
                comptime var s: St = .{};
                const b = comptime s.flag() and s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn either() u8 {
                comptime var s: St = .{};
                const b = comptime s.down() or s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn neither() u8 {
                comptime var s: St = .{};
                const b = comptime s.down() and s.flag();
                const n = comptime s.next();
                return if (b) 99 else n;
            }
            pub fn main() u8 {
                that(caught() == 12);
                that(absent() == 13);
                that(field() == 12);
                that(grouped() == 12);
                that(bare() == 12);
                that(read() == 11);
                that(value() == 13);
                that(both() == 3);
                that(kept() == 3);
                that(either() == 3);
                that(neither() == 2);
                return verdict();
            }
            """),
        // What is written ahead of an asked side and does not run where it is lowered: an arm, a prong, a block, a loop.
        ("comptime_written_ahead", ZigPlacePrograms.That + """
            const St = struct {
                n: u8 = 0,
                fn next(self: *St) u8 { self.n += 1; return self.n; }
                fn maybe(self: *St) ?u8 { self.n += 1; return if (self.n > 9) null else self.n; }
                fn none(self: *St) ?u8 { self.n += 1; return null; }
                fn flag(self: *St) bool { self.n += 1; return true; }
                fn down(self: *St) bool { self.n += 1; return false; }
            };
            const P = struct { a: u8, b: u8 };
            fn id(x: u8) u8 { return x; }
            fn f(a: u8, b: u8) u8 { return a * 10 + b; }
            fn flag(s: *St) bool { s.n += 1; return true; }
            fn down(s: *St) bool { s.n += 1; return false; }
            fn fail(s: *St) error{Bad}!u8 { s.n += 1; return error.Bad; }
            fn touch(s: *St, e: anyerror) u8 { s.n += 1; return if (e == error.Bad) s.n else 0; }
            fn arm() u8 {
                comptime var s: St = .{};
                return comptime f(if (id(1) == 1) s.next() else 0, s.maybe() orelse 0);
            }
            fn asked_arm() u8 {
                comptime var s: St = .{};
                return comptime f(if (s.next() == 1) s.next() else 0, s.maybe() orelse 0);
            }
            fn prong() u8 {
                comptime var s: St = .{};
                return comptime f(switch (s.next()) { 1 => s.next(), else => 0 }, s.maybe() orelse 0);
            }
            fn field() u8 {
                comptime var s: St = .{};
                const p = comptime P{ .a = if (flag(&s)) s.next() else 0, .b = s.maybe() orelse 0 };
                return f(p.a, p.b);
            }
            fn block() u8 {
                comptime var s: St = .{};
                return comptime f(blk: { break :blk s.next(); }, s.maybe() orelse 0);
            }
            fn caught() u8 {
                comptime var s: St = .{};
                return comptime f(fail(&s) catch |e| touch(&s, e), s.maybe() orelse 0);
            }
            fn counted() u8 {
                comptime var s: St = .{};
                return comptime (for (0..3) |i| { if (s.next() > 2) break @as(u8, @intCast(i)); } else 9) * 10 + (s.maybe() orelse 0);
            }
            fn chain() u8 {
                comptime var s: St = .{};
                const b = comptime s.flag() and s.next() > 0 and s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn grouped_and() u8 {
                comptime var s: St = .{};
                const b = comptime (s.flag() and flag(&s)) and s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn grouped_or() u8 {
                comptime var s: St = .{};
                const b = comptime (s.down() or down(&s)) or s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn block_and() u8 {
                comptime var s: St = .{};
                const b = comptime blk: { break :blk s.flag(); } and s.flag();
                const n = comptime s.next();
                return if (b) n else 99;
            }
            fn asked_and() u8 {
                comptime var s: St = .{};
                return comptime (if (s.flag() and flag(&s)) s.next() else 0);
            }
            fn prong_block() u8 {
                comptime var s: St = .{};
                return comptime (switch (s.next()) { 1 => blk: { break :blk s.next(); }, else => s.next() }) * 10 + (s.maybe() orelse 0);
            }
            fn arm_block() u8 {
                comptime var s: St = .{};
                return comptime (if (s.next() == 1) blk: { break :blk s.next(); } else s.next()) * 10 + (s.maybe() orelse 0);
            }
            fn fallback_prong() u8 {
                comptime var s: St = .{};
                return comptime (s.none() orelse switch (s.next()) { 2 => s.next(), else => s.next() }) * 10 + (s.maybe() orelse 0);
            }
            fn looped() u8 {
                comptime var s: St = .{};
                return comptime (while (s.n < 3) { _ = s.next(); } else s.n) * 10 + (s.maybe() orelse 0);
            }
            fn looped_capture() u8 {
                comptime var s: St = .{};
                return comptime (while (s.maybe()) |v| { if (v > 2) break v; } else 0) * 10 + (s.maybe() orelse 0);
            }
            fn untaken() u8 {
                comptime var s: St = .{};
                return comptime (if (s.flag()) s.next() else @compileError("not taken")) * 10 + (s.maybe() orelse 0);
            }
            pub fn main() u8 {
                that(arm() == 12);
                that(asked_arm() == 23);
                that(prong() == 23);
                that(field() == 23);
                that(block() == 12);
                that(caught() == 23);
                that(counted() == 24);
                that(chain() == 4);
                that(grouped_and() == 4);
                that(grouped_or() == 4);
                that(block_and() == 3);
                that(asked_and() == 3);
                that(prong_block() == 23);
                that(arm_block() == 23);
                that(fallback_prong() == 34);
                that(looped() == 34);
                that(looped_capture() == 34);
                that(untaken() == 23);
                return verdict();
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows of name and source.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
