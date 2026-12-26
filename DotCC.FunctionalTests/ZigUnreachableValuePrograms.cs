#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #480, each returning 42 under zig: run by <see cref="ZigOptionalRunTests"/> and
/// compared with zig by the <c>unreachable_value_*</c> rows of <see cref="ZigOracleTests"/>.</summary>
public static class ZigUnreachableValuePrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("unreachable_value_orelse_scalars", """
            const C = enum { red, green };
            fn o(x: u8) ?u8 { return x; }
            fn o5(x: u5) ?u5 { return x; }
            fn of(x: f32) ?f32 { return x; }
            fn ob(x: bool) ?bool { return x; }
            fn oc(x: C) ?C { return x; }
            pub fn main() u8 {
                const a = o(1) orelse unreachable;
                const b = (o(2) orelse unreachable) + 2;
                const c = o5(3) orelse unreachable;
                const f = of(1.5) orelse unreachable;
                const t = ob(true) orelse unreachable;
                const e = oc(.green) orelse unreachable;
                const p = (o(4) orelse (unreachable));
                const n = o(5) orelse (o(6) orelse unreachable);
                var r: u8 = a + b + c + p + n;
                if (f == 1.5) r += 1;
                if (t) r += 1;
                if (e == .green) r += 1;
                var x: u8 = 0;
                x = o(10) orelse unreachable;
                x += o(12) orelse unreachable;
                _ = o(1) orelse unreachable;
                var w: u8 = 3;
                while (o(w) orelse unreachable > 0) w -= 1;
                return r + x + w;
            }
            """),
        ("unreachable_value_orelse_aggregates", """
            const S = struct { v: u8 };
            const U = union(enum) { a: u8, b: void };
            const P = struct { x: u8, y: u8 };
            fn o(x: u8) ?u8 { return x; }
            fn os(x: u8) ?S { return .{ .v = x }; }
            fn ou(x: u8) ?U { return .{ .a = x }; }
            fn ot(x: u8) ?struct { u8, u8 } { return .{ x, x + 1 }; }
            fn str(x: u8) ?[]const u8 { return if (x == 0) null else "abc"; }
            fn id(comptime T: type, x: T) ?T { return x; }
            fn dbl(x: u8) u8 { return x * 2; }
            fn op(p: *u8) ?*u8 { return p; }
            pub fn main() u8 {
                const sv = (os(3) orelse unreachable).v;
                const uv = switch (ou(4) orelse unreachable) { .a => |q| q, .b => 0 };
                const a, const b = ot(5) orelse unreachable;
                const s = str(1) orelse unreachable;
                const g = id(u8, 7) orelse unreachable;
                const d = dbl(o(2) orelse unreachable);
                const h = P{ .x = o(1) orelse unreachable, .y = 2 };
                var z: u8 = 7;
                const pz = op(&z) orelse unreachable;
                const len: u8 = @intCast(s.len);
                return sv + uv + a + b + len + g + d + h.x + h.y + pz.*;
            }
            """),
        ("unreachable_value_capture_if", """
            fn o(x: u8) ?u8 { return x; }
            fn no() ?u8 { return null; }
            fn e(x: u8) !u8 { if (x == 9) return error.N; return x; }
            fn s(x: u8) ?[]const u8 { _ = x; return "xy"; }
            fn ret(x: u8) u8 { return if (o(x)) |v| v else unreachable; }
            pub fn main() u8 {
                const a = (if (o(1)) |x| x else unreachable) + 2;
                const b = if (o(2)) |x| x else unreachable;
                const c: u8 = if (o(3)) |x| x else unreachable;
                const d = if (e(4)) |x| x else |_| unreachable;
                const f = if (o(0)) |_| @as(u8, 5) else unreachable;
                const g = if (no()) |_| unreachable else s(1).?;
                const h = if (e(9)) |_| unreachable else |_| @as(u8, 6);
                const i: u8 = if (no()) |_| unreachable else 7;
                const j: []const u8 = if (o(1)) |_| "hello" else unreachable;
                const k: []const u8 = if (no()) |_| unreachable else "ab";
                const glen: u8 = @intCast(g.len);
                const jlen: u8 = @intCast(j.len);
                const klen: u8 = @intCast(k.len);
                return a + b + c + d + f + glen + h + i + jlen + klen + ret(3);
            }
            """),
        ("unreachable_value_sinks_and_loops", """
            const P = struct { x: u8, y: u8 };
            fn e(x: u8) ![]const u8 { if (x == 9) return error.N; return "abcd"; }
            fn s(x: u8) ?[]const u8 { return if (x == 0) null else "abc"; }
            fn twice(x: u8) u8 { return x * 2; }
            fn err(k: u8) !u8 { return if (k == 1) 0 else unreachable; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const a: []const u8 = if (k == 1) "abc" else unreachable;
                const b: []const u8 = switch (k) { 1 => "ab", else => unreachable };
                const d: []const u8 = e(1) catch unreachable;
                const f: []const u8 = s(1) orelse unreachable;
                const arr = [_]u8{ 1, 2, 3 };
                const g = for (arr) |x| { if (x == 3) break x; } else unreachable;
                var i: u8 = 0;
                const h = while (i < 10) : (i += 1) { if (i == 5) break i; } else unreachable;
                if (k == 0) _ = twice(unreachable);
                const fp: *const fn (u8) u8 = &twice;
                if (k == 0) _ = fp(unreachable);
                const m: u8 = switch (k) { 1 => 20, else => unreachable };
                const n = if (k == 1) @as(u8, 2) else unreachable;
                const q = P{ .x = 0, .y = if (k == 1) 0 else unreachable };
                const z = err(k) catch unreachable;
                const alen: u8 = @intCast(a.len);
                const blen: u8 = @intCast(b.len);
                const dlen: u8 = @intCast(d.len);
                const flen: u8 = @intCast(f.len);
                return alen + blen + dlen + flen + g + h + m + n + q.y + z;
            }
            """),
        ("unreachable_value_issue_programs", """
            const S = struct { v: u8 };
            fn o(x: u8) ?u8 { return x; }
            fn o5(x: u5) ?u5 { return x; }
            fn os(x: u8) ?S { return .{ .v = x }; }
            fn e(x: u8) !u8 { if (x == 9) return error.N; return x; }
            pub fn main() u8 {
                const a = o(1) orelse unreachable;
                const c = o5(1) orelse unreachable;
                const x = (o(1) orelse unreachable) + 2;
                const y = (if (o(1)) |v| v else unreachable) + 2;
                const z = (os(1) orelse unreachable).v + 2;
                const w = (e(1) catch unreachable) + 2;
                return (a + 2) + (c + 2) + x + y + z + w + 24;
            }
            """),
        ("unreachable_value_string_len", """
            fn o(x: u8) ?u8 {
                if (x == 0) return null;
                return x;
            }
            fn e(x: u8) !u8 {
                if (x == 0) return error.Zero;
                return x;
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const a = if (o(1)) |_| "abc" else unreachable;
                const b = if (o(0)) |_| unreachable else "abc";
                const c = if (e(1)) |_| "abc" else |_| unreachable;
                const d = while (o(k)) |_| {
                    break "abc";
                } else unreachable;
                const f = if (k == 1) "abc" else unreachable;
                const g = switch (k) {
                    1 => "abc",
                    else => unreachable,
                };
                const h = if (o(1)) |_| "abc" else "xyz";
                const i = blk: {
                    break :blk "abc";
                };
                const s: []const u8 = a;
                var visited: usize = 0;
                for (a) |_| visited += 1;
                for (d) |_| visited += 1;
                const total = a.len + b.len + c.len + d.len + f.len + g.len + h.len + i.len + s.len + visited;
                return @intCast(total + 9);
            }
            """),
        ("unreachable_value_string_copy", """
            const greeting = "hello";
            const letters = "abc".*;
            var direct = "xyz".*;
            var copied = greeting.*;
            fn fresh() u8 {
                const s = "abc";
                var a = s.*;
                a[0] += 1;
                return a[0];
            }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const s = "abc";
                var a = s.*;
                a[0] = 'x';
                if (s[0] != 'a' or a[0] != 'x' or a.len != 3 or a[3] != 0) return 1;
                var b = greeting.*;
                b[0] = 'J';
                if (greeting[0] != 'h' or b[0] != 'J' or b.len != 5 or b[5] != 0) return 2;
                var c = "hello".*;
                c[4] = 'p';
                if (c[4] != 'p' or c[0] != 'h' or c.len != 5) return 3;
                if (fresh() != 'b' or fresh() != 'b') return 4;
                var d = a;
                d[1] = 'y';
                if (a[1] != 'b' or d[1] != 'y' or d.len != 3 or d[3] != 0) return 5;
                var e = letters;
                e[0] = 'q';
                if (letters[0] != 'a' or e[0] != 'q' or letters.len != 3) return 6;
                direct[0] = 'w';
                copied[0] = 'c';
                if (direct[0] != 'w' or direct.len != 3 or copied[0] != 'c' or greeting[0] != 'h') return 7;
                var t = s;
                _ = &t;
                if (t.len != 3 or t[2] != 'c') return 8;
                var f = if (k == 1) s.* else unreachable;
                f[0] = 'z';
                var g = blk: {
                    break :blk s.*;
                };
                g[0] = 'z';
                if (s[0] != 'a' or f[0] != 'z' or g[0] != 'z' or f.len != 3 or g.len != 3) return 9;
                var h: [3]u8 = s.*;
                h[0] = 'z';
                h = s.*;
                if (h[0] != 'a' or h.len != 3) return 10;
                const view: []const u8 = &a;
                if (view.len != 3) return 11;
                return 42;
            }
            """),
        ("unreachable_value_string_block_arm", """
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const a = if (k == 1) "abc" else blk: {
                    break :blk "xyz";
                };
                const b = switch (k) {
                    1 => "abc",
                    2 => blk: {
                        break :blk "xyz";
                    },
                    else => unreachable,
                };
                return @intCast(a.len + b.len + 36);
            }
            """),
        ("unreachable_value_array_sentinel", """
            var global: [3:7]u8 = blk: {
                break :blk .{ 1, 2, 3 };
            };
            fn o(x: u8) ?u8 { return x; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                var at: usize = 3;
                _ = &at;
                const source: [3:7]u8 = .{ 1, 2, 3 };
                var a: [3:7]u8 = blk: {
                    var y: [3:7]u8 = .{ 1, 2, 3 };
                    y[0] = 5;
                    break :blk y;
                };
                a[1] = 9;
                if (a[at] != 7 or a[0] != 5 or a.len != 3) return 1;
                var b = blk: {
                    break :blk source;
                };
                b[0] = 9;
                if (b[at] != 7 or b[2] != 3 or source[0] != 1) return 2;
                var c = switch (k) {
                    1 => blk: {
                        break :blk source;
                    },
                    else => unreachable,
                };
                c[0] = 9;
                var d = if (k == 1) source else unreachable;
                d[0] = 9;
                var e = if (o(1)) |_| source else unreachable;
                e[0] = 9;
                var f = switch (k) {
                    1 => source,
                    else => unreachable,
                };
                f[0] = 9;
                if (c[at] != 7 or d[at] != 7 or e[at] != 7 or f[at] != 7 or source[0] != 1) return 3;
                var i: u8 = 0;
                var g = while (i < 9) : (i += 1) {
                    if (i == 4) break source;
                } else unreachable;
                g[0] = 9;
                const h: [3:7]u8 = blk: {
                    break :blk .{ 4, 5, 6 };
                };
                var j = h;
                j[0] = 9;
                if (g[at] != 7 or h[at] != 7 or h[0] != 4 or j[at] != 7 or global[at] != 7) return 4;
                const plain: [3]u8 = .{ 1, 2, 3 };
                const met = if (k == 1) source else plain;
                if (@sizeOf(@TypeOf(met)) != 3 or @sizeOf(@TypeOf(d)) != 4) return 5;
                return 42;
            }
            """),
        ("unreachable_value_string_nul", """
            fn length(s: [*:0]const u8) usize {
                var n: usize = 0;
                while (s[n] != 0) n += 1;
                return n;
            }
            fn o(x: u8) ?u8 { return x; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const s = "abcdefghijklmnop";
                var before: [16]u8 = @splat('Z');
                before[k] = 'Y';
                var a = blk: {
                    break :blk "abcdefghijklmnop".*;
                };
                var b = switch (k) {
                    1 => blk: {
                        break :blk s.*;
                    },
                    else => unreachable,
                };
                var c = blk: {
                    var y: [16:0]u8 = s.*;
                    y[1] = 'x';
                    break :blk y;
                };
                var d = if (k == 1) "abcdefghijklmnop".* else unreachable;
                var e = if (o(1)) |_| "abcdefghijklmnop".* else unreachable;
                var f = switch (k) {
                    1 => s.*,
                    else => unreachable,
                };
                var g = if (k == 2) unreachable else d;
                a[0] = 'x';
                b[0] = 'x';
                c[0] = 'x';
                d[0] = 'x';
                e[0] = 'x';
                f[0] = 'x';
                g[0] = 'x';
                if (s[0] != 'a') return 1;
                if (length(&a) != 16 or length(&b) != 16 or length(&c) != 16) return 2;
                if (length(&d) != 16 or length(&e) != 16 or length(&f) != 16 or length(&g) != 16) return 3;
                return if (before[k] == 'Y') 42 else 4;
            }
            """),
        ("unreachable_value_array_of_pointers", """
            fn f() u8 { return 20; }
            fn g() u8 { return 22; }
            fn call(h: *const fn () u8) u8 { return h(); }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                var a: u8 = 10;
                var pa: *u8 = &a;
                _ = &pa;
                var t = blk: {
                    const u = [_]*const fn () u8{ &f, &g };
                    break :blk u;
                };
                var direct = t;
                t[0] = &g;
                if (call(t[0]) != 22 or call(direct[0]) != 20) return 1;
                direct = t;
                if (call(direct[0]) != 22) return 2;
                var chosen = if (k == 1) direct else unreachable;
                chosen[0] = &f;
                var v = blk: {
                    const u = [_]*anyopaque{ &a, &k };
                    break :blk u;
                };
                _ = &v;
                var w = blk: {
                    const u = [_]**u8{ &pa, &pa };
                    break :blk u;
                };
                _ = &w;
                var o = blk: {
                    const u = [_]?u8{ null, 5 };
                    break :blk u;
                };
                _ = &o;
                const first: *u8 = @ptrCast(v[0]);
                if (first.* != 10 or w[1].*.* != 10 or o[0] != null or o[1].? != 5) return 3;
                return call(chosen[0]) + call(chosen[1]);
            }
            """),
        ("unreachable_value_string_sizeof", """
            const g = "abc".*;
            var h = "abcd".*;
            const Holder = struct { text: @TypeOf(g) };
            fn sized(x: anytype) usize { return @sizeOf(@TypeOf(x)) * 10 + x.len; }
            fn isThree(comptime T: type) bool { return T == [3:0]u8; }
            pub fn main() u8 {
                const s = "abc";
                const a = "abc".*;
                var b = s.*;
                _ = &b;
                const plain: [3]u8 = s.*;
                const Text = @TypeOf(b);
                if (@sizeOf(@TypeOf(a)) != 4 or @sizeOf(Text) != 4 or @sizeOf(@TypeOf("abc".*)) != 4) return 1;
                if (@sizeOf(@TypeOf(g)) != 4 or @sizeOf(@TypeOf(h)) != 5 or @sizeOf(@TypeOf(plain)) != 3) return 2;
                if (a.len != 3 or b.len != 3 or g.len != 3 or h.len != 4) return 3;
                if (sized(a) != 43 or sized(plain) != 33) return 4;
                if (!isThree(@TypeOf(a)) or !isThree(Text) or @TypeOf(a) == [3]u8) return 5;
                var held = Holder{ .text = a };
                held.text[0] = 'x';
                var end: usize = 3;
                _ = &end;
                if (held.text[2] != 'c' or held.text[end] != 0 or @sizeOf(Holder) != 4) return 6;
                var other: Text = undefined;
                other = held.text;
                if (other[0] != 'x' or other[end] != 0) return 7;
                const filled = Holder{ .text = .{ 1, 2, 3 } };
                if (filled.text.len != 3 or filled.text[1] != 2 or filled.text[end] != 0 or held.text.len != 3) return 8;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_places", """
            const a = "abc".*;
            const seven: [3:7]u8 = .{ 1, 2, 3 };
            const Spelled = struct { t: [3:0]u8, b: u8 };
            fn make() @TypeOf(a) { return "xyz".*; }
            fn id(v: anytype) @TypeOf(v) { return v; }
            fn ofParam(v: [3:0]u8, end: usize) u8 {
                var x: @TypeOf(a) = v;
                _ = &x;
                return if (x[0] == 'x' and x[end] == 0 and v[end] == 0) 1 else 0;
            }
            fn ofSeven(v: [3:7]u8, end: usize) u8 {
                var x: [3:7]u8 = v;
                _ = &x;
                return x[end];
            }
            pub fn main() u8 {
                var end: usize = 3;
                _ = &end;
                var x: @TypeOf(a) = make();
                _ = &x;
                if (x[0] != 'x' or x.len != 3 or x[end] != 0) return 1;
                var y: @TypeOf(a) = id(a);
                _ = &y;
                if (y[2] != 'c' or y.len != 3 or y[end] != 0) return 2;
                var s: Spelled = .{ .t = "xyz".*, .b = 9 };
                _ = &s;
                var z: @TypeOf(a) = s.t;
                _ = &z;
                if (z[0] != 'x' or z[end] != 0 or s.t[end] != 0 or s.b != 9) return 3;
                if (ofParam("xyz".*, end) != 1) return 4;
                if (ofSeven(seven, end) != 7 or ofSeven(.{ 4, 5, 6 }, end) != 7) return 5;
                var picked: @TypeOf(seven) = id(seven);
                _ = &picked;
                return if (picked[end] == 7) 42 else 6;
            }
            """),
        ("unreachable_value_sentinel_types", """
            const S = struct { zero: [3:0]u8, none: [3]u8, one: [3:1]u8 };
            fn params(v: [3]u8, w: [3:0]u8) u8 {
                const a = "abc".*;
                if (@TypeOf(a) == @TypeOf(v)) return 1;
                if (@TypeOf(a) != @TypeOf(w)) return 2;
                if (@TypeOf(v) == @TypeOf(w)) return 3;
                return 0;
            }
            fn size(comptime T: type, v: T) usize { return @sizeOf(T) * 10 + v.len; }
            pub fn main() u8 {
                const a = "abc".*;
                var plain: [3]u8 = .{ 1, 2, 3 };
                _ = &plain;
                if (@TypeOf(a) == @TypeOf(plain)) return 1;
                if (@TypeOf(plain) != [3]u8 or @TypeOf(a) != [3:0]u8) return 2;
                if (params(plain, a) != 0) return 3;
                var s: S = undefined;
                _ = &s;
                if (@TypeOf(a) != @TypeOf(s.zero) or @TypeOf(a) == @TypeOf(s.none) or @TypeOf(s.zero) == @TypeOf(s.one)) return 4;
                if (@sizeOf([3:0]u8) != 4 or @sizeOf([3:0]u16) != 8 or @sizeOf(S) != 11 or @offsetOf(S, "none") + 3 > 11) return 5;
                if (size(@TypeOf(a), a) != 43 or size([3]u8, .{ 1, 2, 3 }) != 33) return 6;
                var k: u8 = 1;
                _ = &k;
                const met = if (k == 1) a else plain;
                if (@TypeOf(met) != [3]u8 or @sizeOf(@TypeOf(met)) != 3 or met[0] != 'a') return 7;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_storage", """
            const y: [3:7]u8 = .{ 1, 2, 3 };
            var g: @TypeOf(y) = .{ 4, 5, 6 };
            var blank: @TypeOf(y) = undefined;
            var spelled: [3:7]u8 = y;
            const H = struct { t: [3:7]u8, b: u8 };
            const D = struct { t: [3:7]u8 = @splat(0), u: [2:5]u8 = .{ 1, 2 }, b: u8 = 9 };
            const fixed: H = .{ .t = .{ 1, 2, 3 }, .b = 9 };
            fn make() [3:7]u8 { return .{ 4, 5, 6 }; }
            fn local(n: u8) [3:7]u8 {
                var x: [3:7]u8 = .{ 1, 2, 3 };
                x[0] = n;
                return x;
            }
            fn fill(p: *[3:7]u8) void { p.* = .{ 7, 8, 9 }; }
            pub fn main() u8 {
                var end: usize = 3;
                _ = &end;
                if (@sizeOf(@TypeOf(g)) != 4 or g[end] != 7 or g[0] != 4) return 1;
                blank = g;
                if (blank[2] != 6 or blank[end] != 7) return 2;
                spelled[0] = 9;
                if (spelled[0] != 9 or spelled[end] != 7 or y[0] != 1) return 3;
                const h = H{ .t = g, .b = 9 };
                const m = H{ .t = make(), .b = 8 };
                if (h.t[0] != 4 or h.t[end] != 7 or h.b != 9 or m.t[2] != 6 or m.t[end] != 7 or m.b != 8) return 4;
                const r = local(5);
                if (r[0] != 5 or r[end] != 7 or local(6)[end] != 7) return 5;
                var s: H = undefined;
                s.b = 9;
                s.t = .{ 1, 2, 3 };
                if (s.t[end] != 7 or s.b != 9) return 6;
                s.t = r;
                fill(&g);
                if (s.t[0] != 5 or s.t[end] != 7 or s.b != 9 or g[0] != 7 or g[end] != 7) return 7;
                const d: D = .{};
                end = 2;
                if (d.t[3] != 7 or d.t[0] != 0 or d.u[end] != 5 or d.b != 9 or fixed.t[3] != 7 or fixed.b != 9) return 8;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_rows", """
            var g: [2][3:7]u8 = .{ .{ 1, 2, 3 }, .{ 4, 5, 6 } };
            fn o(b: bool) ?[3:7]u8 {
                if (b) return .{ 1, 2, 3 };
                return null;
            }
            fn table() [4:9]u8 {
                var t: [4:9]u8 = undefined;
                for (&t, 0..) |*e, i| e.* = @intCast(i * 2);
                return t;
            }
            pub fn main() u8 {
                var end: usize = 3;
                _ = &end;
                const r: [3:7]u8 = .{ 7, 8, 9 };
                var x: [2][3:7]u8 = .{ r, .{ 4, 5, 6 } };
                _ = &x;
                if (@sizeOf(@TypeOf(x)) != 8 or x[0][end] != 7 or x[1][0] != 4 or x[1][end] != 7) return 1;
                x[0] = x[1];
                g[1] = r;
                if (x[0][2] != 6 or x[0][end] != 7 or g[0][end] != 7 or g[1][0] != 7 or g[1][end] != 7) return 2;
                var sum: u32 = 0;
                for (x) |row| {
                    for (row) |c| sum += c;
                    sum += row[end];
                }
                if (sum != 44) return 3;
                const p = o(true) orelse unreachable;
                const q = o(false) orelse r;
                if (p[0] != 1 or p[end] != 7 or q[0] != 7 or q[end] != 7) return 4;
                const t = comptime table();
                end = 4;
                if (t.len != 4 or t[3] != 6 or t[end] != 9) return 5;
                const back: [3]u8 = r;
                if (back.len != 3 or back[2] != 9 or @sizeOf(@TypeOf(back)) != 3) return 6;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_undefined", """
            const H = struct { t: [3:7]u8, b: u8 };
            const D = struct { t: [3:7]u8 = undefined, b: u8 = 9 };
            var g: H = .{ .t = undefined, .b = 9 };
            var gd: D = .{};
            fn blank() [3:7]u8 { return undefined; }
            fn sum(v: [3:7]u8, w: [3]u8, k: u8) u8 {
                var x = v;
                var y = w;
                x[0] = k;
                y[0] = k;
                return x[0] + y[0];
            }
            pub fn main() u8 {
                var end: usize = 3;
                _ = &end;
                var h = H{ .t = undefined, .b = 9 };
                var d: D = .{};
                if (h.b != 9 or d.b != 9 or g.b != 9 or gd.b != 9) return 1;
                h.t = .{ 1, 2, 3 };
                d.t = h.t;
                g.t = h.t;
                gd.t = d.t;
                if (h.t[end] != 7 or d.t[end] != 7 or g.t[end] != 7 or gd.t[end] != 7 or gd.t[2] != 3) return 2;
                h.t = undefined;
                h.t = .{ 4, 5, 6 };
                if (h.b != 9 or h.t[1] != 5 or h.t[end] != 7) return 3;
                var r = blank();
                r = h.t;
                var rows: [2][3:7]u8 = .{ undefined, .{ 1, 2, 3 } };
                rows[0] = r;
                if (rows[0][0] != 4 or rows[0][end] != 7 or rows[1][end] != 7) return 4;
                return sum(undefined, undefined, 21);
            }
            """),
        ("unreachable_value_sentinel_zeroes", """
            const std = @import("std");
            const H = struct { t: [2:7]u8, b: u8 };
            const N = struct { h: H, r: [2][2:7]u8, p: [2]u8 };
            pub fn main() u8 {
                var end: usize = 2;
                _ = &end;
                var rows = std.mem.zeroes([2][2:7]u8);
                _ = &rows;
                if (rows[0][end] != 7 or rows[1][end] != 7 or rows[1][0] != 0) return 1;
                var one = std.mem.zeroes([2:7]u8);
                _ = &one;
                if (one[end] != 7 or one[1] != 0) return 2;
                var n = std.mem.zeroes(N);
                _ = &n;
                if (n.h.t[end] != 7 or n.h.t[0] != 0 or n.h.b != 0 or n.r[1][end] != 7 or n.p[1] != 0) return 3;
                var many = std.mem.zeroes([2]H);
                _ = &many;
                if (many[1].t[end] != 7 or many[1].b != 0) return 4;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_enum", """
            const Color = enum { none, red, green };
            const H = struct { t: [2:.none]Color, u: [2:stop]Color = .{ .red, .none }, b: u8 };
            const stop: Color = .green;
            var g: [2:.green]Color = .{ .red, .none };
            var blank: [2:.green]Color = undefined;
            fn first(v: [2:.none]Color) Color { return v[0]; }
            fn make() [2:.none]Color { return .{ .red, .green }; }
            fn makeGreen() [2:stop]Color { return .{ .red, .none }; }
            fn count(p: [*:.none]const Color) u8 {
                var n: u8 = 0;
                while (p[n] != .none) n += 1;
                return n;
            }
            pub fn main() u8 {
                var end: usize = 2;
                _ = &end;
                const h: H = .{ .t = .{ .red, .green }, .b = 9 };
                if (h.t[end] != .none or h.t[1] != .green or h.u[end] != .green or h.b != 9) return 1;
                const m = make();
                const n = makeGreen();
                if (m[end] != .none or n[end] != .green or first(m) != .red) return 2;
                blank = n;
                if (g[end] != .green or blank[end] != .green or blank[0] != .red) return 3;
                const s: [:.none]const Color = &m;
                if (count(&m) != 2 or s.len != 2 or s[end] != .none) return 4;
                if (@TypeOf(n) != [2:.green]Color or @TypeOf(n) == [2:.none]Color or @TypeOf(n) == [2]Color) return 5;
                const rows: [2][1:stop]Color = .{ .{.red}, .{.none} };
                if (rows[0][end - 1] != .green or rows[1][0] != .none or rows[1][end - 1] != stop) return 6;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_elements", """
            const H = struct {
                b: [2:true]bool = .{ false, false },
                f: [2:1.5]f32 = .{ 2, 3 },
                w: [2:1]f64 = .{ 2, 3 },
                i: [2:-1]i8 = .{ 1, 2 },
                u: [2:0xffff_ffff_ffff_ffff]u64 = .{ 1, 2 },
                p: [2:null]?*const u8 = .{ &five, null },
                o: [2:null]?u8 = .{ 1, 2 },
                z: [2:0]?u8 = .{ 1, null },
            };
            const five: u8 = 5;
            var g: H = .{};
            fn halves() [2:1.5]f32 { return .{ 2, 3 }; }
            fn first(v: [2:1.5]f32) f32 { return v[0]; }
            fn none() [2:null]?u8 { return .{ 1, 2 }; }
            fn twice(p: *const u8) [2:null]?*const u8 { return .{ p, p }; }
            fn check(h: H, end: usize) u8 {
                if (!h.b[end] or h.b[0] or h.f[end] != 1.5 or h.w[end] != 1 or h.i[end] != -1) return 1;
                if (h.u[end] != 0xffff_ffff_ffff_ffff or h.p[end] != null or h.p[0].?.* != 5) return 2;
                if (h.o[end] != null or h.o[1].? != 2 or h.z[end] == null or h.z[end].? != 0 or h.z[1] != null) return 3;
                return 0;
            }
            pub fn main() u8 {
                var end: usize = 2;
                _ = &end;
                const h: H = .{};
                if (check(h, end) != 0) return check(h, end);
                if (check(g, end) != 0) return 10 + check(g, end);
                const f = halves();
                if (f[end] != 1.5 or first(f) != 2 or none()[end] != null) return 4;
                const t = twice(&five);
                if (t[1].?.* != 5 or t[end] != null) return 6;
                if (@TypeOf(f) == [2:2.5]f32 or @TypeOf(h.w) != [2:1.0]f64) return 5;
                return 42;
            }
            """),
        ("unreachable_value_sentinel_join", """
            const x: [2:0]u8 = "ab".*;
            const y: [2:0]u8 = "cd".*;
            const z = x ++ y;
            const s: [2:7]u8 = .{ 1, 2 };
            const H = struct { t: [4:0]u8 = z, u: [4]u8 = x ++ y, b: u8 };
            var g: H = .{ .t = x ++ y, .b = 9 };
            var gt: [4:0]u8 = x ++ y;
            fn last(v: [4:0]u8) u8 { return v[3]; }
            fn lastPlain(v: [4]u8) u8 { return v[3]; }
            fn make() [4:0]u8 { return x ++ y; }
            fn ends(v: [4:7]u8, end: usize) u8 { return v[3] + v[end]; }
            pub fn main() u8 {
                var end: usize = 4;
                _ = &end;
                const h: H = .{ .t = x ++ y, .b = 9 };
                if (last(x ++ y) != 'd' or lastPlain(x ++ y) != 'd' or last(z) != 'd' or h.t[3] != 'd' or h.t[end] != 0 or h.b != 9) return 1;
                if (g.t[3] != 'd' or g.t[end] != 0 or g.b != 9 or g.u[2] != 'c' or make()[end] != 0) return 2;
                var l: [4:0]u8 = x ++ y;
                var i = x ++ y;
                gt[0] = 'q';
                l[0] = 'q';
                i[0] = 'q';
                if (l[1] != 'b' or l[end] != 0 or i[end] != 0 or z[0] != 'a' or make()[0] != 'a' or gt[1] != 'b') return 3;
                if (@TypeOf(i) != [4:0]u8 or @sizeOf(@TypeOf(z)) != 5 or @sizeOf(@TypeOf(x ++ y)) != 5) return 4;
                var a: [2:0]u8 = x;
                var b: [2]u8 = .{ 5, 6 };
                a[0] = 4;
                b[0] = 5;
                const j = a ++ b;
                if (@TypeOf(j) != [4:0]u8 or j[0] != 4 or j[3] != 6 or j[end] != 0) return 5;
                const rows: [2][4:0]u8 = .{ x ++ y, z };
                if (rows[0][3] != 'd' or rows[1][0] != 'a' or rows[1][end] != 0) return 7;
                if (ends(s ++ s, end) != 9 or @TypeOf(s ++ x) != [4]u8 or @TypeOf(s ++ b) != [4:7]u8) return 6;
                return 42;
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
