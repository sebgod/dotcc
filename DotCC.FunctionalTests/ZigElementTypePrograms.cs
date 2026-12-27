#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #481: a pointer, a function pointer or an array as the element type of an allocator
/// call or of <c>std.ArrayList</c>. Each names the exit code zig gives it. Run by <see cref="ZigElementTypeRunTests"/>,
/// and <see cref="Programs"/> is compared with zig by <see cref="ZigOracleTests"/>.</summary>
public static class ZigElementTypePrograms
{
    /// <summary>The programs every zig version dotcc is checked against takes, as (name, source, exit).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        ("element_types_slice_of_pointers_and_create_array", """
            const std = @import("std");
            const N = struct { v: u8, kids: std.ArrayList(*N) = .empty };
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var c = N{ .v = 3 };
                const s = try a.alloc(*N, 2);
                defer a.free(s);
                s[0] = &c;
                const p = try a.create([4]u8);
                defer a.destroy(p);
                p[3] = 4;
                return s[0].v * 10 + p[3];
            }
            """, 34),
        ("element_types_create_empty_array", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const p = try a.create([0]u8); defer a.destroy(p); return @intCast(p.len + 3); }
            """, 3),
        ("element_types_alloc_arrays", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.alloc([4]u8, 3); defer a.free(s); s[1][2] = 7; s[2] = .{ 1, 2, 3, 4 }; return s[1][2] * 10 + s[2][3]; }
            """, 74),
        ("element_types_create_pointer", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const p = try a.create(*u8); defer a.destroy(p); var x: u8 = 6; p.* = &x; p.*.* += 1; return x; }
            """, 7),
        ("element_types_alloc_pointers", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.alloc(*u8, 3); defer a.free(s); var x: u8 = 6; s[1] = &x; s[1].* += 1; return x; }
            """, 7),
        ("element_types_alloc_optional_pointers", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.alloc(?*u8, 3); defer a.free(s); var x: u8 = 6; s[0] = null; s[1] = &x; if (s[1]) |p| p.* += 1; return if (s[0] == null) x else 0; }
            """, 7),
        ("element_types_dupe_pointers", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.dupe(*const u8, &.{ &@as(u8, 3), &@as(u8, 4) }); defer a.free(s); return s[0].* * 10 + s[1].*; }
            """, 34),
        ("element_types_list_of_pointers", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; var l: std.ArrayList(*u8) = .empty; defer l.deinit(a); var x: u8 = 6; try l.append(a, &x); l.items[0].* += 1; return x; }
            """, 7),
        ("element_types_list_of_arrays", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; var l: std.ArrayList([2]u8) = .empty; defer l.deinit(a); try l.append(a, .{ 3, 4 }); return l.items[0][0] * 10 + l.items[0][1]; }
            """, 34),
        ("element_types_arena_pointers", """
            const std = @import("std");
            pub fn main() !u8 { var g = std.heap.ArenaAllocator.init(std.heap.page_allocator); defer g.deinit(); const a = g.allocator(); const s = try a.alloc(*u8, 2); var x: u8 = 3; s[0] = &x; s[0].* += 1; return x; }
            """, 4),
        ("element_types_fba_pointers", """
            const std = @import("std");
            pub fn main() u8 { var x: u8 = 3; var b: [64]u8 = undefined; var fb = std.heap.FixedBufferAllocator.init(&b); const s = fb.allocator().alloc(*u8, 2) catch return 9; s[1] = &x; s[1].* += 1; return x; }
            """, 4),
        ("element_types_list_of_self_pointers", """
            const std = @import("std");
            const N = struct { v: u8, kids: std.ArrayList(*N) = .empty };
            pub fn main() !u8 { const a = std.heap.page_allocator; var r = N{ .v = 1 }; var c = N{ .v = 3 }; defer r.kids.deinit(a); try r.kids.append(a, &c); var t: u8 = 0; for (r.kids.items) |k| t += k.v; return t; }
            """, 3),
        ("element_types_list_of_function_pointers", """
            const std = @import("std");
            const F = *const fn () u8;
            fn three() u8 {
                return 3;
            }
            fn four() u8 {
                return 4;
            }
            pub fn main() !u8 {
                var l: std.ArrayList(F) = .empty;
                defer l.deinit(std.heap.page_allocator);
                try l.append(std.heap.page_allocator, &three);
                const g = l.items[0];
                return g();
            }
            """, 3),
        ("element_types_opaque_allocator", """
            const std = @import("std");
            const P = struct { a: u8, b: u16 };
            fn run(a: std.mem.Allocator) !u8 {
                var x: u8 = 3;
                const ps = try a.alloc(*u8, 3);
                defer a.free(ps);
                ps[2] = &x;
                ps[2].* += 1;
                const rows = try a.alloc([4]u8, 3);
                defer a.free(rows);
                @memset(rows, .{ 0, 0, 0, 0 });
                rows[1] = .{ 1, 2, 3, 4 };
                const structs = try a.alloc([2]P, 2);
                defer a.free(structs);
                structs[1][1] = .{ .a = 5, .b = 6 };
                const pp = try a.alloc([2]*u8, 2);
                defer a.free(pp);
                pp[1][0] = &x;
                const dbl = try a.alloc(**u8, 2);
                defer a.free(dbl);
                dbl[1] = &ps[2];
                const any = try a.alloc(*anyopaque, 2);
                defer a.free(any);
                any[1] = &x;
                const back: *u8 = @ptrCast(any[1]);
                const grid = try a.create([2][3]u8);
                defer a.destroy(grid);
                grid[1][2] = 8;
                const one = try a.create(*u8);
                defer a.destroy(one);
                one.* = &x;
                return @intCast(x + rows[1][3] + structs[1][1].a + structs[1].len + pp[1][0].* + dbl[1].*.* + back.* + grid[1][2] + one.*.*);
            }
            pub fn main() !u8 {
                var g = std.heap.ArenaAllocator.init(std.heap.page_allocator);
                defer g.deinit();
                var b: [512]u8 align(16) = undefined;
                var fb = std.heap.FixedBufferAllocator.init(&b);
                const p = try run(std.heap.page_allocator);
                const q = try run(g.allocator());
                const r = try run(fb.allocator());
                if (p != q or q != r) return 1;
                return p;
            }
            """, 39),
        ("element_types_realloc", """
            const std = @import("std");
            fn run(a: std.mem.Allocator) !u8 {
                var x: u8 = 3;
                var y: u8 = 4;
                var ps = try a.alloc(*u8, 2);
                ps[0] = &x;
                ps[1] = &y;
                ps = try a.realloc(ps, 5);
                ps[4] = &x;
                var rows = try a.alloc([2]u8, 2);
                rows[0] = .{ 1, 2 };
                rows[1] = .{ 3, 4 };
                rows = try a.realloc(rows, 4);
                rows[3] = .{ 5, 6 };
                const got: u8 = ps[0].* + ps[1].* + ps[4].* + rows[0][1] + rows[1][0] + rows[3][1];
                const n: u8 = @intCast(ps.len + rows.len);
                a.free(ps);
                a.free(rows);
                return got * 2 + n;
            }
            pub fn main() !u8 {
                const page = std.heap.page_allocator;
                var x: u8 = 9;
                var ps = try page.alloc(*u8, 1);
                ps[0] = &x;
                ps = try page.realloc(ps, 3);
                const first = ps[0].*;
                page.free(ps);
                var b: [256]u8 align(16) = undefined;
                var fb = std.heap.FixedBufferAllocator.init(&b);
                const f = fb.allocator();
                var fs = try f.alloc([2]u8, 1);
                fs[0] = .{ 6, 7 };
                fs = try f.realloc(fs, 2);
                const p = try run(page);
                if (p != try run(f)) return 1;
                return p + first + fs[0][1] + @as(u8, @intCast(fs.len));
            }
            """, 69),
        ("element_types_resize_and_remap", """
            const std = @import("std");
            fn opaqueRun(a: std.mem.Allocator) !u8 {
                var x: u8 = 3;
                var ps = try a.alloc(*u8, 2);
                ps[0] = &x;
                var r: u8 = 0;
                if (a.resize(ps, 3)) {
                    ps = ps.ptr[0..3];
                    ps[2] = &x;
                    r += 1;
                }
                if (a.remap(ps, 4)) |moved| {
                    ps = moved;
                    ps[3] = &x;
                    r += 2;
                }
                r += ps[0].* + @as(u8, @intCast(ps.len));
                a.free(ps);
                return r;
            }
            pub fn main() !u8 {
                var b: [256]u8 align(16) = undefined;
                var fb = std.heap.FixedBufferAllocator.init(&b);
                const f = fb.allocator();
                var x: u8 = 5;
                var ps = try f.alloc(*u8, 2);
                ps[0] = &x;
                if (!f.resize(ps, 3)) return 1;
                ps = ps.ptr[0..3];
                ps[2] = &x;
                const more = f.remap(ps, 4) orelse return 2;
                more[3] = &x;
                const got: u8 = more[0].* + more[2].* + more[3].* + @as(u8, @intCast(more.len));
                var g = std.heap.ArenaAllocator.init(std.heap.page_allocator);
                defer g.deinit();
                var b2: [256]u8 align(16) = undefined;
                var fb2 = std.heap.FixedBufferAllocator.init(&b2);
                const q = try opaqueRun(fb2.allocator());
                return got * 4 + q;
            }
            """, 86),
        ("element_types_dupe_arrays_on_an_arena", """
            const std = @import("std");
            pub fn main() !u8 {
                // The arena is never freed, so nothing but the values says how much `dupe` copied.
                var g = std.heap.ArenaAllocator.init(std.heap.page_allocator);
                const a = g.allocator();
                const src = [_][2]u8{ .{ 1, 2 }, .{ 3, 4 }, .{ 5, 6 } };
                const s = try a.dupe([2]u8, &src);
                const page = try std.heap.page_allocator.dupe([2]u8, s);
                defer std.heap.page_allocator.free(page);
                return @intCast(s[0][1] + s[1][0] + s[2][1] + page[2][0] + page.len);
            }
            """, 19),
        ("element_types_dupe_function_pointers", """
            const std = @import("std");
            const F = *const fn () u8;
            fn three() u8 {
                return 3;
            }
            fn four() u8 {
                return 4;
            }
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const s = try a.dupe(F, &.{ &three, &four });
                defer a.free(s);
                const f = s[0];
                const g = s[1];
                return f() * 10 + g();
            }
            """, 34),
        ("element_types_whole_array_through_a_pointer", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const p = try a.create([2]u8);
                p.* = .{ 3, 4 };
                var copy = p.*;
                copy[0] = 9;
                const q = try a.create([2]u8);
                q.* = p.*;
                p[1] = 8;
                const r: u8 = copy[0] * 10 + q[0] + q[1];
                a.destroy(p);
                a.destroy(q);
                return r;
            }
            """, 97),
        ("element_types_fba_array_alignment", """
            const std = @import("std");
            pub fn main() u8 {
                var b: [13]u8 align(8) = undefined;
                var fb = std.heap.FixedBufferAllocator.init(&b);
                const a = fb.allocator();
                const one = a.create(u8) catch return 1;
                one.* = 2;
                const rows = a.alloc([4]u8, 3) catch return 2;
                rows[2] = .{ 1, 2, 3, 4 };
                return one.* + rows[2][3] * 10;
            }
            """, 42),
        ("element_types_memset_of_arrays", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const s = try a.alloc([2]u8, 3);
                defer a.free(s);
                @memset(s, .{ 4, 5 });
                return s[0][0] + s[2][1] * 2;
            }
            """, 14),
        ("element_types_list_of_pointers_members", """
            const std = @import("std");
            fn val(p: ?*u8) u8 {
                return if (p) |q| q.* else 0;
            }
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var v = [_]u8{ 1, 2, 3, 4, 5, 6, 7, 8 };
                var l: std.ArrayList(*u8) = .empty;
                defer l.deinit(a);
                try l.append(a, &v[0]);
                try l.appendSlice(a, &.{ &v[1], &v[2] });
                try l.insert(a, 1, &v[3]);
                try l.insertSlice(a, 0, &.{ &v[4], &v[5] });
                try l.appendNTimes(a, &v[6], 2);
                try l.replaceRange(a, 0, 1, &.{ &v[7], &v[7] });
                try l.ensureTotalCapacity(a, 32);
                l.appendAssumeCapacity(&v[0]);
                l.appendNTimesAssumeCapacity(&v[1], 1);
                l.replaceRangeAssumeCapacity(0, 1, &.{&v[2]});
                var sum: u8 = 0;
                for (l.items) |p| sum += p.*;
                const first = l.orderedRemove(0);
                const swapped = l.swapRemove(1);
                const last = l.pop();
                sum += first.* + swapped.* + val(last);
                return sum + @as(u8, @intCast(l.items.len));
            }
            """, 62),
        ("element_types_list_of_function_pointers_members", """
            const std = @import("std");
            const F = *const fn () u8;
            fn one() u8 {
                return 1;
            }
            fn two() u8 {
                return 2;
            }
            fn three() u8 {
                return 3;
            }
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var l: std.ArrayList(F) = .empty;
                defer l.deinit(a);
                try l.append(a, &one);
                try l.appendSlice(a, &.{ &two, &three });
                try l.insert(a, 0, &three);
                try l.insertSlice(a, 1, &.{&two});
                try l.appendNTimes(a, &one, 2);
                try l.replaceRange(a, 0, 1, &.{&one});
                try l.ensureUnusedCapacity(a, 8);
                l.appendAssumeCapacity(&two);
                var sum: u8 = 0;
                for (l.items) |f| sum += f();
                const x = l.orderedRemove(1);
                const y = l.swapRemove(0);
                const z = l.pop() orelse return 1;
                return sum + x() + y() + z() + @as(u8, @intCast(l.items.len));
            }
            """, 22),
        ("element_types_list_of_arrays_members", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var l: std.ArrayList([2]u8) = .empty;
                defer l.deinit(a);
                var e = [2]u8{ 1, 2 };
                try l.append(a, e);
                e[0] = 9;
                try l.appendSlice(a, &.{ .{ 3, 4 }, .{ 5, 6 } });
                try l.insert(a, 1, e);
                try l.insertSlice(a, 0, &.{.{ 7, 8 }});
                try l.appendNTimes(a, .{ 2, 2 }, 2);
                try l.replaceRange(a, 0, 1, &.{.{ 1, 1 }});
                try l.ensureTotalCapacity(a, 16);
                l.appendAssumeCapacity(.{ 4, 4 });
                l.appendNTimesAssumeCapacity(.{ 3, 3 }, 1);
                l.replaceRangeAssumeCapacity(0, 1, &.{.{ 6, 6 }});
                var sum: u8 = 0;
                for (l.items) |row| sum += row[0] + row[1];
                const first = l.orderedRemove(0);
                const swapped = l.swapRemove(0);
                const last = l.pop() orelse return 1;
                const got = l.items[0];
                l.items[0][0] = 100;
                sum += first[0] + swapped[1] + last[1] + got[0];
                return sum + @as(u8, @intCast(l.items.len));
            }
            """, 87),
        ("element_types_slices_of_other_pointers", """
            const std = @import("std");
            const F = *const fn () u8;
            fn five() u8 {
                return 5;
            }
            fn six() u8 {
                return 6;
            }
            fn first(s: []const F) u8 {
                const f = s[0];
                return f();
            }
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var x: u8 = 3;
                var px: *u8 = &x;
                var fs = [_]F{ &five, &six };
                const s: []F = &fs;
                const t = s[1..2];
                const g = t[0];
                var ds = [_]**u8{ &px, &px };
                const d: []**u8 = &ds;
                d[1].*.* += 1;
                var anys = [_]*anyopaque{ &x, &x };
                const an: []*anyopaque = &anys;
                const b: *u8 = @ptrCast(an[1]);
                var grid = [_][2]*u8{ .{ &x, &x }, .{ &x, &x } };
                const gs: [][2]*u8 = &grid;
                gs[1][1].* += 1;
                const l = try a.alloc(F, 2);
                defer a.free(l);
                @memset(l, &six);
                return first(s) + g() + d[0].*.* + b.* + gs[0][0].* + first(l) + @as(u8, @intCast(s.len + d.len + an.len + gs.len));
            }
            """, 40),
        ("element_types_list_of_optional_pointers", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var x: u8 = 3;
                var l: std.ArrayList(?*u8) = .empty;
                defer l.deinit(a);
                try l.append(a, null);
                try l.append(a, &x);
                const last = l.pop() orelse return 1;
                var r: u8 = if (last) |p| p.* else 0;
                if (l.items[0] == null) r += 10;
                return r + @as(u8, @intCast(l.items.len));
            }
            """, 14),
        ("error_union_array_two_calls", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                const a = e(1) catch return 9;
                const b = e(5) catch return 9;
                return a[0] * 10 + b[0];
            }
            """, 15),
        ("error_union_array_try", """
            fn e() ![2]u8 { return .{ 1, 2 }; }
            pub fn main() !u8 { const a = try e(); return a[1]; }
            """, 2),
        ("error_union_array_var_catch", """
            fn e(k: u8) error{N}![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 { var a = e(1) catch return 9; const b = e(5) catch return 9; a[0] += 1; return a[0] * 10 + b[0]; }
            """, 25),
        ("error_union_array_returned_local", """
            fn e(k: u8) ![2]u8 { var t: [2]u8 = .{ k, 2 }; t[1] += 1; return t; }
            pub fn main() !u8 { const a = try e(1); const b = try e(5); return a[0] * 10 + b[0] + a[1]; }
            """, 18),
        ("error_union_array_returned_field", """
            const S = struct {
                b: [2]u8,
                fn get(self: *S) ![2]u8 { return self.b; }
            };
            pub fn main() !u8 { var s = S{ .b = .{ 1, 2 } }; const a = try s.get(); s.b[0] = 9; const b = try s.get(); return a[0] * 10 + b[0]; }
            """, 19),
        ("error_union_array_forwarded", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            fn f(k: u8) ![2]u8 { return e(k); }
            fn g(k: u8) ![2]u8 { const v = try e(k); return v; }
            pub fn main() !u8 { const a = try f(1); const b = try g(3); return a[0] * 10 + b[0]; }
            """, 13),
        ("error_union_array_try_positions", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            const S = struct { b: [2]u8 };
            fn sum(x: [2]u8) u8 { return x[0] + x[1]; }
            pub fn main() !u8 {
                const s = S{ .b = try e(1) };
                const i = (try e(2))[1];
                const j = sum(try e(3));
                var t: S = .{ .b = .{ 0, 0 } };
                t.b = try e(4);
                var rows: [3][2]u8 = undefined;
                var k: u8 = 0;
                while (k < 3) : (k += 1) rows[k] = try e(k + 5);
                return s.b[0] + i + j + t.b[0] + rows[0][0] + rows[2][0] * 10;
            }
            """, 87),
        ("error_union_array_loop_two_sites", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() !u8 {
                var acc: u8 = 0;
                var k: u8 = 1;
                while (k < 4) : (k += 1) {
                    const v = try e(k);
                    const w = try e(k + 10);
                    acc += v[0] + w[0];
                }
                return acc;
            }
            """, 42),
        ("error_union_array_catch_fallbacks", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                const f: [2]u8 = .{ 7, 7 };
                const a = e(0) catch .{ 3, 4 };
                const b = e(0) catch f;
                const c = e(0) catch |err| if (err == error.N) [2]u8{ 5, 6 } else [2]u8{ 0, 0 };
                const d = e(0) catch blk: {
                    break :blk [2]u8{ 8, 9 };
                };
                const g = e(1) catch blk: {
                    break :blk [2]u8{ 8, 9 };
                };
                return a[1] + b[0] + c[1] + d[0] * 2 + g[0];
            }
            """, 34),
        ("error_union_array_catch_fallback_is_a_copy", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                var f: [2]u8 = .{ 7, 7 };
                var g = e(0) catch f;
                g[0] = 1;
                f[1] = 3;
                return f[0] * 10 + g[1] + g[0];
            }
            """, 78),
        ("error_union_array_if_while_captures", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                var total: u8 = 0;
                if (e(3)) |v| {
                    total += v[0];
                } else |_| {
                    total += 100;
                }
                if (e(0)) |v| {
                    total += v[0];
                } else |_| {
                    total += 10;
                }
                var k: u8 = 3;
                while (e(k)) |v| {
                    total += v[0] + v[1];
                    k -= 1;
                } else |_| {
                    total += 1;
                }
                total += if (e(4)) |v| v[0] else |_| 0;
                return total;
            }
            """, 30),
        ("error_union_array_read_again", """
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                const r = e(2);
                var c = r catch return 1;
                c[0] = 9;
                const d = r catch return 1;
                return c[0] * 10 + d[0];
            }
            """, 92),
        ("error_union_nested_array", """
            fn e(k: u8) ![2][2]u8 { if (k == 0) return error.N; return .{ .{ k, 2 }, .{ 3, 4 } }; }
            pub fn main() !u8 { var a = try e(1); const b = try e(5); a[1][0] += 1; return a[0][0] * 100 + a[1][0] * 10 + b[0][0]; }
            """, 145),
        ("error_union_sentinel_array", """
            fn e(k: u8) ![2:0]u8 { var t: [2:0]u8 = .{ k, 2 }; t[0] += 1; return t; }
            fn lit() ![2:0]u8 { return .{ 4, 5 }; }
            pub fn main() !u8 { const a = try e(1); const b = try lit(); return a[0] * 10 + a[2] + b[1] + b[2] + @as(u8, @intCast(a.len)); }
            """, 27),
        ("error_union_struct_array", """
            const P = struct { x: u8, y: u8 };
            fn e(k: u8) ![2]P { return .{ .{ .x = k, .y = 2 }, .{ .x = 3, .y = 4 } }; }
            pub fn main() !u8 { var a = try e(1); const b = try e(5); a[1].y += 1; return a[0].x * 10 + a[1].y + b[0].x; }
            """, 20),
        ("error_union_pointer_array", """
            fn e(p: *u8, q: *u8) ![2]*u8 { return .{ p, q }; }
            pub fn main() !u8 { var x: u8 = 3; var y: u8 = 4; const a = try e(&x, &y); a[0].* += 1; return x * 10 + a[1].*; }
            """, 44),
        ("error_union_empty_array", """
            fn e(k: u8) ![0]u8 { if (k == 0) return error.N; return .{}; }
            pub fn main() !u8 { const a = try e(1); return @intCast(a.len + 3); }
            """, 3),
        ("error_union_optional_array", """
            fn e(k: u8) !?[2]u8 { if (k == 0) return null; return .{ k, 2 }; }
            pub fn main() !u8 { const a = (try e(1)).?; const b = try e(0); return a[0] * 10 + a[1] + @intFromBool(b == null); }
            """, 13),
        ("error_union_pointer_if_capture", """
            var g: u8 = 6;
            fn e() !*u8 { return &g; }
            pub fn main() u8 {
                if (e()) |p| {
                    p.* += 1;
                } else |_| {}
                return g;
            }
            """, 7),
        ("error_union_pointer_while_capture", """
            var g: u8 = 3;
            fn e() !*u8 { if (g >= 6) return error.Done; return &g; }
            pub fn main() u8 {
                while (e()) |p| {
                    p.* += 1;
                } else |_| {}
                return g;
            }
            """, 6),
        ("error_union_pointer_catch", """
            var g: u8 = 6;
            var h: u8 = 2;
            fn e(k: u8) !*u8 { if (k == 0) return error.N; return &h; }
            pub fn main() u8 {
                const p = e(0) catch &g;
                const q = e(1) catch &g;
                p.* += 1;
                q.* += 1;
                var k: u8 = 0;
                k += (e(0) catch &g).*;
                return g * 10 + h + k;
            }
            """, 80),
        ("error_union_pointer_try_and_discard", """
            var g: u8 = 6;
            fn e() !*u8 { return &g; }
            fn f() !*u8 { return e(); }
            fn run() !u8 {
                _ = try e();
                const p = try f();
                p.* += 1;
                (try e()).* += 1;
                return p.*;
            }
            pub fn main() u8 { return run() catch 0; }
            """, 8),
        ("error_union_function_pointer", """
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn e(k: u8) !*const fn () u8 { if (k == 0) return error.N; return if (k == 1) &three else &four; }
            pub fn main() !u8 {
                const f = try e(1);
                const h = e(0) catch &four;
                var total: u8 = f() * 10 + h();
                if (e(2)) |g| {
                    total += g();
                } else |_| {}
                _ = try e(1);
                const last = try e(2);
                return total + last();
            }
            """, 42),
        ("error_union_orelse_error_array", """
            fn f(o: ?[2]u8) error{E}![2]u8 { return o orelse error.E; }
            pub fn main() u8 {
                const a = f(.{ 3, 4 }) catch return 9;
                _ = f(null) catch return a[0] * 10 + a[1];
                return 1;
            }
            """, 34),
        ("error_union_orelse_error_pointer", """
            var g: u8 = 5;
            fn f(o: ?*u8) error{E}!*u8 { return o orelse error.E; }
            pub fn main() u8 {
                const a = f(&g) catch return 9;
                a.* += 1;
                _ = f(null) catch return g;
                return 1;
            }
            """, 6),
        ("error_union_expect_error", """
            const std = @import("std");
            fn e(k: u8) ![2]u8 { if (k == 0) return error.N; return .{ k, 2 }; }
            pub fn main() u8 {
                std.testing.expectError(error.N, e(0)) catch return 9;
                std.testing.expectError(error.N, e(1)) catch return 3;
                return 1;
            }
            """, 3),
        ("error_union_array_catch_operand_and_noreturn", """
            fn e(k: u8) ![2]u8 {
                if (k == 0) return error.N;
                return .{ k, 2 };
            }
            fn sum(x: [2]u8) u8 {
                return x[0] + x[1];
            }
            pub fn main() u8 {
                const a = e(3) catch unreachable;
                const b = e(4) catch unreachable;
                const f: [2]u8 = .{ 5, 6 };
                const c = e(0) catch f;
                const d = e(7) catch f;
                const first = sum(e(0) catch .{ 1, 2 });
                const g = first + sum(e(8) catch f);
                var h: [2]u8 = undefined;
                h = e(9) catch f;
                _ = e(1) catch f;
                return a[0] * 10 + b[0] + c[1] + d[0] + g + h[0];
            }
            """, 69),
        ("pointer_sentinel_slices_freed", """
            const std = @import("std");
            const F = *const fn () u8;
            fn four() u8 {
                return 4;
            }
            var end: u8 = 0;
            fn run(a: std.mem.Allocator, x: *u8) !u8 {
                const s = try a.allocSentinel(?*u8, 2, null);
                defer a.free(s);
                s[0] = x;
                s[1] = x;
                const d = try a.dupeSentinel(*u8, &.{ x, x, x }, &end);
                defer a.free(d);
                const f = try a.dupeSentinel(F, &.{&four}, &four);
                defer a.free(f);
                const g = f[0];
                return s[0].?.* + d[2].* + g() + @as(u8, @intFromBool(s[2] == null)) * 10;
            }
            pub fn main() !u8 {
                var x: u8 = 3;
                const page = std.heap.page_allocator;
                const s = try page.allocSentinel(?*u8, 2, null);
                defer page.free(s);
                s[0] = &x;
                s[1] = &x;
                const c: [:null]const ?*u8 = try page.dupeSentinel(?*u8, s, null);
                defer page.free(c);
                // Room for one block of four pointers: the second fits only when the first gave its sentinel's slot back.
                var tight: [32]u8 align(16) = undefined;
                var one = std.heap.FixedBufferAllocator.init(&tight);
                const o = one.allocator();
                const t = try o.allocSentinel(?*u8, 3, null);
                o.free(t);
                const u = try o.dupeSentinel(*u8, &.{ &x, &x, &x }, &end);
                o.free(u);
                const v = try o.alloc(*u8, 4);
                o.free(v);
                var buf: [512]u8 align(16) = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const b = fba.allocator();
                var arena = std.heap.ArenaAllocator.init(page);
                defer arena.deinit();
                const n = try run(page, &x) + try run(b, &x) + try run(arena.allocator(), &x);
                return n + c[1].?.* + s[0].?.* + @as(u8, @intFromBool(c[2] == null));
            }
            """, 67),
        ("pointer_elements_compared_and_copied", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var x: u8 = 3;
                var y: u8 = 3;
                const s = try a.alloc(*u8, 2);
                defer a.free(s);
                const same = [_]*u8{ &x, &y };
                @memcpy(s, &same);
                const other = [_]*u8{ &y, &x };
                const o = [_]?*u8{ &x, null };
                const q = [_]?*u8{ &x, null };
                const many: [*]const *u8 = &other;
                var n: u8 = 0;
                if (std.mem.eql(*u8, s, &same)) n += 1;
                if (!std.mem.eql(*u8, s, &other)) n += 2;
                if (!std.mem.eql(*u8, s, same[0..1])) n += 4;
                if (std.mem.eql(?*u8, &o, &q)) n += 8;
                @memcpy(s, many);
                if (std.mem.eql(*u8, s, &other)) n += 16;
                return n;
            }
            """, 31),
    ];

    /// <summary>Programs that use <c>getLast</c>, whose result differs between the zig versions dotcc is checked
    /// against (zig 0.17-dev returns <c>?T</c>), so zig is not asked about them.</summary>
    public static readonly (string Name, string Source, int Exit)[] ZigMasterPrograms =
    [
        ("element_types_get_last", """
            const std = @import("std");
            const F = *const fn () u8;
            fn four() u8 {
                return 4;
            }
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var x: u8 = 3;
                var ps: std.ArrayList(*u8) = .empty;
                defer ps.deinit(a);
                if (ps.getLast() != null) return 1;
                try ps.append(a, &x);
                var fs: std.ArrayList(F) = .empty;
                defer fs.deinit(a);
                try fs.append(a, &four);
                var rows: std.ArrayList([2]u8) = .empty;
                defer rows.deinit(a);
                if (rows.getLast() != null) return 2;
                try rows.append(a, .{ 5, 6 });
                const p = ps.getLast() orelse return 3;
                const f = fs.getLast() orelse return 4;
                const r = rows.getLast() orelse return 5;
                return p.* + f() + r[1];
            }
            """, 13),
    ];
}
