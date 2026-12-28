#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #483: a type of size zero takes no room in the emitted program. Each names the exit
/// code zig gives it and, where it prints, its stderr (compared only when the program exits 0). Run by
/// <see cref="ZigZeroSizeRunTests"/> and compared with zig by <see cref="ZigOracleTests"/>.</summary>
public static class ZigZeroSizePrograms
{
    /// <summary>The programs, as (name, source, exit, stderr).</summary>
    public static readonly (string Name, string Source, int Exit, string Output)[] Programs =
    [
        ("zero_size_sizes", """
            const std = @import("std");
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            const U = union { z: Z };
            const E = struct { a: Z, b: [0]u8, c: void };
            pub fn main() void {
                std.debug.print("{} {} {} {}\n", .{ @sizeOf(Z), @sizeOf(S), @sizeOf([3]Z), @sizeOf(struct { a: [0]u8 }) });
                std.debug.print("{} {}\n", .{ @sizeOf(U), @sizeOf(E) });
            }
            """, 0, "0 1 0 0\n0 0"),
        ("zero_size_offsets", """
            const std = @import("std");
            const Z = struct {};
            const T = struct { e: Z, a: u8 };
            pub fn main() void {
                var t = T{ .e = .{}, .a = 7 };
                _ = &t;
                std.debug.print("{} {}\n", .{ @offsetOf(T, "a"), @intFromPtr(&t.a) - @intFromPtr(&t) });
            }
            """, 0, "0 0"),
        ("zero_size_struct_sizes_in_the_exit_code", """
            const Z = struct {};
            const A = struct { e: Z };
            const B = struct { e: Z, a: u8 };
            pub fn main() u8 { return @sizeOf(Z) * 100 + @sizeOf(A) * 10 + @sizeOf(B); }
            """, 1, ""),
        ("zero_size_array_sizes_in_the_exit_code", """
            const Z = struct {};
            pub fn main() u8 { const a: [3]Z = @splat(.{}); return @sizeOf(@TypeOf(a)) * 10 + @sizeOf([4]Z) + @sizeOf(void) + @as(u8, a.len); }
            """, 3, ""),
        ("zero_size_initializer_runs_its_call_once", """
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            pub fn main() u8 {
                var s = S{ .e = make(), .a = 7 };
                _ = &s;
                return calls * 10 + s.a;
            }
            """, 17, ""),
        ("zero_size_store_runs_its_call_once", """
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            pub fn main() u8 {
                var s = S{ .e = .{}, .a = 7 };
                s.e = make();
                const p = &s;
                p.e = make();
                return calls * 10 + s.a;
            }
            """, 27, ""),
        ("zero_size_store_through_a_pointer", """
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            fn set(p: *Z) void { p.* = make(); }
            pub fn main() u8 {
                var s = S{ .e = .{}, .a = 7 };
                set(&s.e);
                const got = s.e;
                _ = got;
                return calls * 10 + s.a;
            }
            """, 17, ""),
        ("zero_size_store_evaluates_the_target", """
            const Z = struct {};
            var calls: u8 = 0;
            fn at() usize { calls += 1; return 1; }
            fn make() Z { calls += 10; return .{}; }
            pub fn main() u8 {
                var a: [3]Z = @splat(.{});
                a[at()] = make();
                return calls + @as(u8, a.len);
            }
            """, 14, ""),
        ("zero_size_elements_and_pointer_steps", """
            const Z = struct {};
            const R = struct { a: u8, r: [3]Z, b: u8 };
            pub fn main() u8 {
                var s = R{ .a = 2, .r = @splat(.{}), .b = 5 };
                const p = &s.r[1];
                const q: [*]Z = &s.r;
                const moved = q + 2;
                s.r[2] = .{};
                p.* = .{};
                const diff = @intFromPtr(moved) - @intFromPtr(q);
                const base = @intFromPtr(p) - @intFromPtr(&s.r);
                var n: u8 = 0;
                for (s.r) |_| n += 1;
                return @intCast(diff + base + n + s.a * 10 + s.b * 40 - 200 + s.r.len);
            }
            """, 26, ""),
        ("zero_size_field_of_a_union_payload", """
            const Z = struct {};
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            const U = union(enum) { z: Z, v: u8 };
            pub fn main() u8 {
                var u = U{ .z = make() };
                switch (u) {
                    .z => |*p| p.* = make(),
                    .v => return 0,
                }
                const v = switch (u) {
                    .z => calls * 10,
                    .v => 1,
                };
                u = .{ .v = 3 };
                return v + u.v;
            }
            """, 23, ""),
        ("zero_size_global_initializer_runs_nothing", """
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            var g = S{ .e = .{}, .a = 9 };
            pub fn main() u8 {
                g.e = .{};
                return g.a;
            }
            """, 9, ""),
        ("zero_size_void_field", """
            const S = struct { e: void, a: u8 };
            var calls: u8 = 0;
            fn make() void { calls += 1; }
            pub fn main() u8 {
                var s = S{ .e = {}, .a = 7 };
                s.e = make();
                return calls * 10 + s.a;
            }
            """, 17, ""),
        ("zero_size_whole_array_copies_write_nothing", """
            const Z = struct {};
            const R = struct { a: u8, r: [3]Z, b: u8 };
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            fn three() [3]Z { calls += 10; return @splat(.{}); }
            pub fn main() u8 {
                var s = R{ .a = 2, .r = .{ make(), make(), make() }, .b = 5 };
                var t = R{ .a = 1, .r = @splat(.{}), .b = 1 };
                _ = &t;
                s.r = t.r;
                s.r = three();
                const c = s.r;
                var d: [3]Z = c;
                @memcpy(&d, &s.r);
                @memcpy(&s.r, &d);
                @memset(&s.r, make());
                for (&s.r) |*e| e.* = make();
                return calls + s.a * 20 + s.b * 3;
            }
            """, 72, ""),
        ("zero_size_globals_and_addresses", """
            const Z = struct {};
            const S = struct { e: Z, a: u8 };
            var calls: u8 = 0;
            fn make() Z { calls += 1; return .{}; }
            var g = S{ .e = .{}, .a = 7 };
            var h: [2]Z = .{ .{}, .{} };
            const k = S{ .e = .{}, .a = 2 };
            fn mk() S { calls += 5; return .{ .e = make(), .a = 1 }; }
            pub fn main() u8 {
                const p = &g.e;
                const q = &h[1];
                q.* = make();
                p.* = make();
                const x = mk().e;
                _ = x;
                const y = mk();
                return calls * 2 + y.a + g.a + k.a;
            }
            """, 38, ""),
        ("zero_size_alloc_of_void", """
            const std = @import("std");
            pub fn main() u8 { const s = std.heap.page_allocator.alloc(void, 5) catch return 1; return @intCast(s.len); }
            """, 5, ""),
        ("zero_size_alloc_of_an_empty_struct", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.alloc(Z, 5); defer a.free(s); return @intCast(s.len); }
            """, 5, ""),
        ("zero_size_create_of_void", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const p = try a.create(void); p.* = {}; a.destroy(p); return 3; }
            """, 3, ""),
        ("zero_size_loop_over_allocated_voids", """
            const std = @import("std");
            pub fn main() !u8 { const a = std.heap.page_allocator; const s = try a.alloc(void, 4); defer a.free(s); var n: u8 = 0; for (s) |_| n += 1; return n; }
            """, 4, ""),
        ("zero_size_create_reaches_no_allocator", """
            const std = @import("std");
            const Z = struct {};
            var calls: u8 = 0;
            var resizes: u8 = 0;
            fn alloc(c: *anyopaque, n: usize, a: std.mem.Alignment, r: usize) ?[*]u8 { _ = c; calls += 1; return std.heap.page_allocator.rawAlloc(n, a, r); }
            fn resize(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) bool { _ = c; _ = m; _ = a; _ = n; _ = r; resizes += 1; return false; }
            fn remap(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) ?[*]u8 { _ = c; _ = m; _ = a; _ = n; _ = r; calls += 1; return null; }
            fn free(c: *anyopaque, m: []u8, a: std.mem.Alignment, r: usize) void { _ = c; calls += 1; std.heap.page_allocator.rawFree(m, a, r); }
            const vt = std.mem.Allocator.VTable{ .alloc = alloc, .resize = resize, .remap = remap, .free = free };
            pub fn main() !u8 { var x: u8 = 0; const a = std.mem.Allocator{ .ptr = &x, .vtable = &vt }; const p = try a.create(Z); a.destroy(p); return calls; }
            """, 0, ""),
        ("zero_size_alloc_reaches_no_allocator", """
            const std = @import("std");
            const Z = struct {};
            var calls: u8 = 0;
            var resizes: u8 = 0;
            fn alloc(c: *anyopaque, n: usize, a: std.mem.Alignment, r: usize) ?[*]u8 { _ = c; calls += 1; return std.heap.page_allocator.rawAlloc(n, a, r); }
            fn resize(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) bool { _ = c; _ = m; _ = a; _ = n; _ = r; resizes += 1; return false; }
            fn remap(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) ?[*]u8 { _ = c; _ = m; _ = a; _ = n; _ = r; calls += 1; return null; }
            fn free(c: *anyopaque, m: []u8, a: std.mem.Alignment, r: usize) void { _ = c; calls += 1; std.heap.page_allocator.rawFree(m, a, r); }
            const vt = std.mem.Allocator.VTable{ .alloc = alloc, .resize = resize, .remap = remap, .free = free };
            pub fn main() !u8 { var x: u8 = 0; const a = std.mem.Allocator{ .ptr = &x, .vtable = &vt }; const s = try a.alloc(Z, 3); a.free(s); return calls; }
            """, 0, ""),
        ("zero_size_create_of_arrays_and_wrappers", """
            const std = @import("std");
            const Z = struct {};
            var calls: u8 = 0;
            var resizes: u8 = 0;
            fn alloc(c: *anyopaque, n: usize, a: std.mem.Alignment, r: usize) ?[*]u8 { _ = c; calls += 1; return std.heap.page_allocator.rawAlloc(n, a, r); }
            fn resize(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) bool { _ = c; _ = m; _ = a; _ = n; _ = r; resizes += 1; return false; }
            fn remap(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) ?[*]u8 { _ = c; _ = m; _ = a; _ = n; _ = r; calls += 1; return null; }
            fn free(c: *anyopaque, m: []u8, a: std.mem.Alignment, r: usize) void { _ = c; calls += 1; std.heap.page_allocator.rawFree(m, a, r); }
            const vt = std.mem.Allocator.VTable{ .alloc = alloc, .resize = resize, .remap = remap, .free = free };
            pub fn main() !u8 { var x: u8 = 0; const a = std.mem.Allocator{ .ptr = &x, .vtable = &vt }; const p = try a.create([0]u8); a.destroy(p); const q = try a.create(struct { e: Z }); a.destroy(q); const u = try a.create(u8); a.destroy(u); return calls; }
            """, 2, ""),
        ("zero_size_every_call_on_a_vtable_allocator", """
            const std = @import("std");
            const Z = struct {};
            var calls: u8 = 0;
            var resizes: u8 = 0;
            fn alloc(c: *anyopaque, n: usize, a: std.mem.Alignment, r: usize) ?[*]u8 { _ = c; calls += 1; return std.heap.page_allocator.rawAlloc(n, a, r); }
            fn resize(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) bool { _ = c; _ = m; _ = a; _ = n; _ = r; resizes += 1; return false; }
            fn remap(c: *anyopaque, m: []u8, a: std.mem.Alignment, n: usize, r: usize) ?[*]u8 { _ = c; _ = m; _ = a; _ = n; _ = r; calls += 1; return null; }
            fn free(c: *anyopaque, m: []u8, a: std.mem.Alignment, r: usize) void { _ = c; calls += 1; std.heap.page_allocator.rawFree(m, a, r); }
            const vt = std.mem.Allocator.VTable{ .alloc = alloc, .resize = resize, .remap = remap, .free = free };
            pub fn main() !u8 {
                var x: u8 = 0; const a = std.mem.Allocator{ .ptr = &x, .vtable = &vt };
                const s = try a.alloc(void, 4);
                const t = try a.alloc(Z, 2);
                const d = try a.dupe(Z, t);
                a.free(d);
                const c = try a.create(void);
                a.destroy(c);
                const m = a.remap(s, 9) orelse return 100;
                const grown: u8 = @intCast(m.len);
                const ok = a.resize(t, 5);
                a.free(t);
                a.free(m);
                var list: std.ArrayList(void) = .empty;
                try list.append(a, {});
                try list.appendSlice(a, &.{ {}, {} });
                try list.insert(a, 1, {});
                _ = list.orderedRemove(0);
                _ = list.pop();
                try list.ensureTotalCapacity(a, 100);
                const n: u8 = @intCast(list.items.len);
                list.deinit(a);
                std.debug.print("{} {} {} {} {}\n", .{ calls, resizes, grown, ok, n });
                return 0;
            }
            """, 0, "0 1 9 false 2"),
        ("zero_size_memory_helpers_touch_nothing", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const s = try a.alloc(Z, 4);
                const t = try a.alloc(Z, 4);
                @memset(s, .{});
                @memcpy(t, s);
                const d = try a.dupe(Z, s);
                const n: u8 = @intCast(s.len + t.len + d.len);
                a.free(d);
                a.free(t);
                a.free(s);
                return n;
            }
            """, 12, ""),
        ("zero_size_fixed_buffer_and_arena", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !u8 {
                var buf: [8]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const a = fba.allocator();
                const s = try a.alloc(Z, 100);
                const p = try a.create(Z);
                a.destroy(p);
                const r = a.remap(s, 7) orelse return 100;
                const byte = try a.alloc(u8, 8);
                a.free(byte);
                a.free(r);
                var arena = std.heap.ArenaAllocator.init(std.heap.page_allocator);
                defer arena.deinit();
                const b = arena.allocator();
                const v = try b.alloc(void, 6);
                const q = try b.create(void);
                b.destroy(q);
                const w = try b.dupe(void, v);
                b.free(w);
                b.free(v);
                std.debug.print("{} {} {}\n", .{ r.len, w.len, s.len });
                return 0;
            }
            """, 0, "7 6 100"),
        ("zero_size_create_keeps_its_alignment", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                const p = try a.create([0]u64);
                defer a.destroy(p);
                const s = try a.alloc([0]u32, 3);
                defer a.free(s);
                const lo: u8 = @intCast(@intFromPtr(p) % 8);
                const hi: u8 = @intCast(@intFromPtr(s.ptr) % 4);
                return lo * 10 + hi + @as(u8, @intCast(s.len));
            }
            """, 3, ""),
        ("zero_size_array_list_of_an_empty_struct", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !u8 {
                var buf: [4]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&buf);
                const a = fba.allocator();
                var list: std.ArrayList(Z) = .empty;
                defer list.deinit(a);
                const before = list.capacity;
                try list.append(a, .{});
                list.appendAssumeCapacity(.{});
                try list.appendNTimes(a, .{}, 1000);
                try list.appendSlice(a, &.{ .{}, .{} });
                try list.insert(a, 3, .{});
                try list.insertSlice(a, 0, &.{.{}});
                const last = list.pop();
                const got = list.orderedRemove(2);
                _ = got;
                _ = list.swapRemove(0);
                const full = list.capacity == ~@as(usize, 0);
                var n: usize = 0;
                for (list.items) |*e| {
                    e.* = .{};
                    n += 1;
                }
                std.debug.print("{} {} {} {} {}\n", .{ before, full, last != null, list.items.len, n });
                return 0;
            }
            """, 0, "0 true true 1003 1003"),
        ("zero_size_array_list_through_the_default_allocator", """
            const std = @import("std");
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var list: std.ArrayList(void) = .empty;
                defer list.deinit(a);
                try list.append(a, {});
                try list.append(a, {});
                const first = list.pop();
                const second = list.pop();
                const none = list.pop();
                var n: u8 = 0;
                if (first != null) n += 2;
                if (second != null) n += 4;
                if (none != null) n += 8;
                return n;
            }
            """, 6, ""),
        ("zero_size_optionals_and_error_unions_sizes", """
            const std = @import("std");
            const Z = struct {};
            const E = error{A};
            const S = struct { r: E!void, o: ?Z, b: u8 };
            const O = struct { a: ?void, b: u8, c: E!Z };
            fn line(comptime T: type) void {
                var at_compile_time: [@sizeOf(T)]u8 = undefined;
                var a: [2]T = undefined;
                _ = &at_compile_time;
                _ = &a;
                std.debug.print("{} {} {}\n", .{ at_compile_time.len, @sizeOf(T), @intFromPtr(&a[1]) - @intFromPtr(&a[0]) });
            }
            pub fn main() void {
                line(?Z);
                line(?void);
                line(E!void);
                line(E!Z);
                line(E!?void);
                line(S);
                line([2]E!void);
                line(O);
                line(?[0]u8);
            }
            """, 0, "1 1 1\n1 1 1\n2 2 2\n2 2 2\n4 4 4\n4 4 4\n4 4 4\n4 4 4\n1 1 1"),
        ("zero_size_optionals_and_error_unions_flow", """
            const std = @import("std");
            const Z = struct {};
            const E = error{ A, B };
            var calls: u8 = 0;
            fn makeZ() Z { calls += 1; return .{}; }
            fn some(x: bool) ?Z { if (x) return makeZ(); return null; }
            fn none() ?void { return null; }
            fn has() ?void { return {}; }
            fn ev(x: u8) E!void { if (x == 1) return error.A; if (x == 2) return error.B; }
            fn ez(x: u8) E!Z { if (x == 1) return error.A; return makeZ(); }
            fn eo(x: u8) E!?void { if (x == 1) return error.A; if (x == 2) return null; return {}; }
            fn through(x: u8) E!void { try ev(x); const v = try ez(x); _ = v; }
            fn orErr(o: ?Z) E!Z { return o orelse error.B; }
            pub fn main() !void {
                var n: u32 = 0;
                if (some(true)) |_| n += 1;
                if (some(false)) |_| { n += 100; } else n += 2;
                if (none() == null) n += 4;
                if (has() != null) n += 8;
                std.debug.print("{} {}\n", .{ n, calls });
                const a = some(true).?;
                _ = a;
                has().?;
                const b = some(false) orelse makeZ();
                _ = b;
                const c = some(true) orelse makeZ();
                _ = c;
                std.debug.print("{}\n", .{calls});
                through(1) catch |err| std.debug.print("{s}\n", .{@errorName(err)});
                through(2) catch |err| std.debug.print("{s}\n", .{@errorName(err)});
                try through(0);
                ev(1) catch {};
                const d = ez(1) catch makeZ();
                _ = d;
                const e = ez(0) catch return;
                _ = e;
                if (ev(2)) {
                    std.debug.print("ok\n", .{});
                } else |err| {
                    std.debug.print("else {s}\n", .{@errorName(err)});
                }
                if (ez(0)) |_| {
                    std.debug.print("value\n", .{});
                } else |err| {
                    std.debug.print("else {s}\n", .{@errorName(err)});
                }
                for ([_]u8{ 0, 1, 2 }) |i| {
                    if (eo(i)) |o| {
                        std.debug.print("{}\n", .{o == null});
                    } else |err| {
                        std.debug.print("{s}\n", .{@errorName(err)});
                    }
                }
                if (orErr(null)) |_| {} else |err| std.debug.print("{s}\n", .{@errorName(err)});
                const f = try orErr(.{});
                _ = f;
                var o: ?Z = null;
                std.debug.print("{}\n", .{o == null});
                o = .{};
                if (o) |*p| { _ = p; std.debug.print("some\n", .{}); }
                var k: u8 = 0;
                while (some(k < 3)) |_| k += 1;
                std.debug.print("{} {}\n", .{ k, calls });
            }
            """, 0, "15 1\n4\nA\nB\nelse B\nvalue\nfalse\nA\ntrue\nB\ntrue\nsome\n3 11"),
        ("zero_size_error_union_main", """
            const E = error{A};
            fn f() E!void { return error.A; }
            pub fn main() !void { try f(); }
            """, 1, ""),
        ("zero_size_list_pop", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !void {
                const a = std.heap.page_allocator;
                var l: std.ArrayList(Z) = .empty;
                defer l.deinit(a);
                try l.append(a, .{});
                try l.append(a, .{});
                var n: u8 = 0;
                while (l.pop()) |_| n += 1;
                std.debug.print("{} {}\n", .{ n, l.pop() == null });
                var v: std.ArrayList(void) = .empty;
                try v.append(a, {});
                std.debug.print("{}\n", .{v.pop() == null});
            }
            """, 0, "2 true\nfalse"),
        ("zero_size_void_optionals_return_a_value", """
            const std = @import("std");
            const E = error{A};
            var calls: u8 = 0;
            fn a() ?void { calls += 1; return {}; }
            fn b() ?void { calls += 1; return; }
            fn c() E!?void { calls += 1; return {}; }
            fn d(x: bool) ?void { if (x) return {}; return null; }
            pub fn main() !void {
                var n: u8 = 0;
                if (a() != null) n += 1;
                const x: u8 = if (b() != null) 1 else 0;
                const y: u8 = if ((try c()) != null) 1 else 0;
                const z: u8 = if (d(true) != null) 1 else 0;
                std.debug.print("{} {} {} {}\n", .{ n, x, y, z });
                std.debug.print("{}\n", .{d(false) != null});
            }
            """, 0, "1 1 1 1\nfalse"),
        ("zero_size_u0_and_one_tag_enums", """
            const std = @import("std");
            const Z = struct {};
            const S = struct { a: u0, b: u8 };
            const F = enum { only };
            const G = enum {};
            const H = enum(u8) { only };
            const U = union(enum) { z: Z };
            const V = union(enum) { a: u8 };
            const H1 = struct { f: F, u: U, o: ?u0, n: u8 };
            const P = packed struct(u8) { a: u3, z: u0, b: u5 };
            var g: u0 = 0;
            var gs: S = .{ .a = 0, .b = 9 };
            var calls: u8 = 0;
            fn make() u0 { calls += 1; return 0; }
            fn id(x: u0) u0 { return x; }
            pub fn main() !void {
                std.debug.print("{} {} {} {}\n", .{ @sizeOf(u0), @bitSizeOf(u0), @sizeOf(@Int(.unsigned, 0)), @sizeOf(S) });
                std.debug.print("{} {} {} {} {}\n", .{ @sizeOf(F), @sizeOf(G), @sizeOf(H), @sizeOf(U), @sizeOf(V) });
                std.debug.print("{} {} {} {}\n", .{ @bitSizeOf(Z), @bitSizeOf(void), @bitSizeOf([3]Z), @bitSizeOf(F) });
                std.debug.print("{} {} {}\n", .{ @sizeOf(H1), @sizeOf(P), @sizeOf([4]u0) });
                var x: u0 = 0;
                _ = &x;
                var y: u1 = 1;
                _ = &y;
                var w: u8 = 200;
                _ = &w;
                const t: u0 = @truncate(w);
                var s = S{ .a = make(), .b = 7 };
                s.a = make();
                const p = &s.a;
                p.* = make();
                var arr: [3]u0 = .{ 0, 0, 0 };
                arr[1] = make();
                std.debug.print("{} {} {} {} {} {} {} {}\n", .{ x, y << x, t, s.a, p.*, arr[1], g, gs.a });
                std.debug.print("{} {} {}\n", .{ calls, s.b, id(s.a) });
                var u = U{ .z = .{} };
                _ = &u;
                switch (u) { .z => std.debug.print("z\n", .{}) }
                var f: F = .only;
                _ = &f;
                std.debug.print("{} {}\n", .{ f == .only, @intFromEnum(f) });
                var h = H1{ .f = .only, .u = .{ .z = .{} }, .o = 0, .n = 3 };
                h.f = .only;
                std.debug.print("{} {} {} {} {}\n", .{ h.f == .only, h.u == .z, h.o.?, h.n, h.o == null });
                var v = V{ .a = 3 };
                _ = &v;
                std.debug.print("{} {}\n", .{ v == .a, v.a });
                var pk: P = .{ .a = 5, .z = 0, .b = 17 };
                _ = &pk;
                std.debug.print("{} {} {}\n", .{ pk.a, pk.z, pk.b });
                const al = std.heap.page_allocator;
                const m = try al.alloc(u0, 5);
                defer al.free(m);
                var n: u8 = 0;
                for (m) |it| { n += 1; n += it; }
                m[2] = 0;
                const c = try al.create(F);
                c.* = .only;
                std.debug.print("{} {} {} {}\n", .{ m.len, n, m[2], c.* == .only });
                al.destroy(c);
                const d = try al.dupe(u0, m);
                var list: std.ArrayList(u0) = .empty;
                defer list.deinit(al);
                try list.append(al, 0);
                try list.append(al, 0);
                const popped = list.pop().?;
                var fl: std.ArrayList(F) = .empty;
                defer fl.deinit(al);
                try fl.append(al, .only);
                std.debug.print("{} {} {} {}\n", .{ d.len, list.items.len, popped, fl.items[0] == .only });
            }
            """, 0, "0 0 0 1\n0 0 1 0 1\n0 0 0 0\n2 1 0\n0 1 0 0 0 0 0 0\n4 7 0\nz\ntrue 0\ntrue true 0 3 false\ntrue 3\n5 0 17\n5 5 0 true\n5 1 0 true"),
        ("zero_size_fields_of_a_packed_struct", """
            const std = @import("std");
            const P = packed struct(u8) { a: u3, z: u0, b: u5 };
            const Q = packed struct(u8) { z: u0, a: u3, v: void, b: u5, t: u0 };
            pub fn main() !void {
                var p: P = .{ .a = 5, .z = 0, .b = 17 };
                _ = &p;
                var q: Q = .{ .z = 0, .a = 2, .v = {}, .b = 3, .t = 0 };
                _ = &q;
                std.debug.print("{} {} {} {}\n", .{ @sizeOf(P), @as(u8, @bitCast(p)), @sizeOf(Q), @as(u8, @bitCast(q)) });
                std.debug.print("{} {} {} {}\n", .{ q.z, q.a, q.b, q.t });
            }
            """, 0, "1 141 1 26\n0 2 3 0"),
        ("zero_size_field_reads_and_stores_keep_their_place", """
            const std = @import("std");
            const Z = struct {};
            const S = struct { e: Z, n: u8 };
            var log: u32 = 0;
            fn n(k: u32) u32 { log = log * 10 + k; return k; }
            fn mk(k: u32) Z { _ = n(k); return .{}; }
            fn sp(q: *S, k: u32) *S { _ = n(k); return q; }
            fn take(a: u32, e: Z, b: u32) void { _ = a; _ = e; _ = b; }
            pub fn main() void {
                var s = S{ .e = .{}, .n = 0 };
                take(n(1), sp(&s, 2).e, n(3));
                take(n(4), mk(5), n(6));
                sp(&s, 7).e = mk(8);
                std.debug.print("{}\n", .{log});
            }
            """, 0, "12345678"),
        ("zero_size_optionals_compare_with_a_value_and_an_optional", """
            const std = @import("std");
            const F = enum { only };
            var calls: u8 = 0;
            fn some() ?F { calls += 1; return .only; }
            pub fn main() void {
                var o: ?F = .only;
                var q: ?F = null;
                _ = &o;
                _ = &q;
                std.debug.print("{} {} {} {}\n", .{ o == F.only, o != F.only, o == q, o != q });
                std.debug.print("{} {}\n", .{ q == F.only, q != F.only });
                var u: ?u0 = 0;
                var v: ?u0 = null;
                _ = &u;
                _ = &v;
                std.debug.print("{} {} {} {}\n", .{ u == 0, u != 0, u == v, v != v });
                std.debug.print("{} {}\n", .{ some() == o, calls });
            }
            """, 0, "true false false true\nfalse true\ntrue false false false\ntrue 1"),
        ("zero_size_memset_and_memcpy_in_a_continue_expression", """
            const std = @import("std");
            const Z = struct {};
            const S = struct { items: [3]Z };
            var calls: u8 = 0;
            fn sl(s: *S) []Z { calls += 1; return &s.items; }
            pub fn main() void {
                var s = S{ .items = .{ .{}, .{}, .{} } };
                var t = S{ .items = .{ .{}, .{}, .{} } };
                var i: u8 = 0;
                while (i < 2) : (@memset(sl(&s), .{})) i += 1;
                var j: u8 = 0;
                while (j < 2) : (@memcpy(sl(&s), sl(&t))) j += 1;
                std.debug.print("{} {} {}\n", .{ i, j, calls });
            }
            """, 0, "2 2 6"),
        ("zero_size_void_field_initializers_run", """
            const std = @import("std");
            const S = struct { e: void, a: u8 };
            const T = struct { v: [2]void, a: u8 };
            var calls: u8 = 0;
            fn mkv() void { calls += 1; }
            pub fn main() void {
                var x = S{ .e = mkv(), .a = 7 };
                _ = &x;
                var y = T{ .v = .{ mkv(), mkv() }, .a = 8 };
                _ = &y;
                std.debug.print("{} {} {}\n", .{ calls, x.a, y.a });
            }
            """, 0, "3 7 8"),
        ("zero_size_elements_of_a_tuple", """
            const std = @import("std");
            const Z = struct {};
            const T = struct { Z, u8 };
            var calls: u8 = 0;
            fn mkz() Z { calls += 1; return .{}; }
            fn mk(k: u8) u8 { calls += 1; return k; }
            pub fn main() void {
                var t: T = .{ mkz(), mk(4) };
                _ = &t;
                const z = t[0];
                _ = z;
                var arr: [2]T = .{ t, .{ .{}, 5 } };
                _ = &arr;
                std.debug.print("{} {} {} {} {}\n", .{ @sizeOf(T), @sizeOf(@TypeOf(arr)), t[1], arr[1][1], calls });
                var a: u0 = 0;
                _ = &a;
                const r = @addWithOverflow(a, a);
                std.debug.print("{} {}\n", .{ r[0], r[1] });
            }
            """, 0, "1 2 4 5 2\n0 0"),
        ("zero_size_void_calls_that_take_an_address", """
            const std = @import("std");
            const S = struct { e: void, a: u8 };
            const V = struct { v: [2]void, a: u8 };
            var log: u32 = 0;
            fn bump(p: *u8) void { p.* += 1; }
            fn rise(p: *u8) error{A}!void { p.* += 1; if (p.* > 100) return error.A; }
            fn note(p: *u8, k: u32) void { p.* += 1; log = log * 10 + k; }
            fn n(k: u32) u32 { log = log * 10 + k; return k; }
            fn at(s: *S, k: u32) *S { log = log * 10 + k; return s; }
            fn take(a: u32, s: S, b: u32) void { _ = a; _ = s; _ = b; }
            fn give(p: *u8) ?void { return bump(p); }
            fn some(o: ?void) bool { return o != null; }
            const O = struct { o: ?void, a: u8 };
            const C = struct {
                x: u8,
                fn inc(self: *C, by: u8) void { self.x += by; }
            };
            pub fn main() !void {
                var c: u8 = 0;
                const s = S{ .e = bump(&c), .a = 7 };
                std.debug.print("{} {}\n", .{ c, s.a });
                const t = .{ bump(&c), @as(u8, 5) };
                std.debug.print("{} {}\n", .{ c, t[1] });
                const f: *const fn (*u8) void = &bump;
                var v = V{ .v = .{ bump(&c), f(&c) }, .a = c };
                _ = &v;
                std.debug.print("{} {}\n", .{ c, v.a });
                var o = C{ .x = 1 };
                const u = S{ .e = o.inc(4), .a = o.x };
                std.debug.print("{} {}\n", .{ o.x, u.a });
                take(n(1), .{ .e = note(&c, 2), .a = 0 }, n(3));
                var w = s;
                at(&w, 4).e = note(&c, 5);
                var i: u8 = 0;
                while (i < 2) : (at(&w, 6).e = note(&c, 7)) i += 1;
                std.debug.print("{} {}\n", .{ log, c });
                var o1: ?void = bump(&c);
                _ = &o1;
                std.debug.print("{} {}\n", .{ c, o1 == null });
                o1 = null;
                o1 = bump(&c);
                std.debug.print("{} {}\n", .{ c, o1 == null });
                const g = give(&c) == null;
                const h = some(bump(&c));
                const j = O{ .o = bump(&c), .a = 3 };
                std.debug.print("{} {} {} {} {}\n", .{ c, g, h, j.o == null, j.a });
                const k = S{ .e = try rise(&c), .a = 7 };
                std.debug.print("{} {}\n", .{ c, k.a });
                const l = .{ try rise(&c), @as(u8, 5) };
                std.debug.print("{} {}\n", .{ c, l[1] });
                var yes = true;
                _ = &yes;
                const m = S{ .e = if (yes) bump(&c) else {}, .a = 7 };
                const q = S{ .e = if (!yes) bump(&c) else {}, .a = 8 };
                std.debug.print("{} {} {}\n", .{ c, m.a, q.a });
                var none: ?void = null;
                _ = &none;
                const x = S{ .e = none orelse bump(&c), .a = 9 };
                none = {};
                const y = S{ .e = none orelse bump(&c), .a = 1 };
                std.debug.print("{} {} {}\n", .{ c, x.a, y.a });
            }
            """, 0, "1 7\n2 5\n4 4\n5 5\n123456767 8\n9 false\n10 false\n13 false true false 3\n14 7\n15 5\n16 7 8\n17 9 1"),
        ("zero_size_tuples", """
            const std = @import("std");
            const Z = struct {};
            const Two = struct { Z, Z };
            const N = struct { Two, u8 };
            const A = struct { [0]u8, u8 };
            const H = struct { t: Two, b: u8 };
            var calls: u8 = 0;
            fn mkz() Z { calls += 1; return .{}; }
            fn none() [0]u8 { calls += 1; return .{}; }
            pub fn main() !void {
                var x: N = .{ .{ mkz(), mkz() }, 5 };
                _ = &x;
                const inner = x[0];
                _ = inner[1];
                var y: A = .{ none(), 6 };
                _ = &y;
                var h = H{ .t = .{ mkz(), .{} }, .b = 7 };
                h.t = .{ .{}, mkz() };
                h.t[0] = mkz();
                const p = &h.t[1];
                p.* = mkz();
                var n: u8 = 0;
                for (y[0]) |b| n += b;
                std.debug.print("{} {} {} {} {} {}\n", .{ x[1], y[1], y[0].len, h.b, n, calls });
                var o: ?Two = null;
                std.debug.print("{} ", .{o == null});
                o = .{ .{}, .{} };
                std.debug.print("{}\n", .{o == null});
                const al = std.heap.page_allocator;
                const m = try al.alloc(Two, 3);
                defer al.free(m);
                m[1] = .{ .{}, .{} };
                std.debug.print("{} {s} {}\n", .{ m.len, "", y[1] });
                const last: struct { u8, Z } = .{ 9, mkz() };
                std.debug.print("{} {}\n", .{ last[0], calls });
            }
            """, 0, "5 6 0 7 0 7\ntrue false\n3  6\n9 8"),
        ("zero_size_void_values_of_every_shape_run_in_place", """
            const std = @import("std");
            const E = error{A};
            const S = struct { e: void, a: u8 };
            const O = struct { o: ?void, a: u8 };
            var log: u64 = 0;
            fn n(k: u32) u32 { log = log * 10 + k; return k; }
            fn note(p: *u8, k: u32) void { p.* += 1; _ = n(k); }
            fn rise(p: *u8, k: u32) E!void { p.* += 1; if (k == 0) return error.A; _ = n(k); }
            fn yes(p: *u8, k: u32) bool { note(p, k); return true; }
            fn take(a: u32, s: S, b: u32) void { _ = a; _ = s; _ = b; }
            fn some(o: ?void) bool { return o != null; }
            fn fails(p: *u8) E!u8 {
                const s = S{ .e = try rise(p, 0), .a = 1 };
                return s.a;
            }
            fn show(c: u8) void { std.debug.print("{} {}\n", .{ log, c }); log = 0; }
            pub fn main() !void {
                var c: u8 = 0;
                take(n(1), .{ .e = try rise(&c, 2), .a = 0 }, n(3));
                take(n(4), .{ .e = if (yes(&c, 5)) note(&c, 6) else {}, .a = 0 }, n(7));
                show(c);
                var never = false;
                _ = &never;
                const s = S{ .e = if (yes(&c, 1)) (if (never) note(&c, 2) else try rise(&c, 3)) else {}, .a = c };
                std.debug.print("{} ", .{s.a});
                show(c);
                var w = s;
                var i: u8 = 0;
                while (i < 2) : (w.e = if (i == 1) note(&c, 4) else try rise(&c, 5)) i += 1;
                w.e = if (never) {} else note(&c, 6);
                w.e = try rise(&c, 7);
                show(c);
                var o: ?void = try rise(&c, 1);
                const had = o != null;
                o = null;
                o = if (never) {} else note(&c, 2);
                const p = O{ .o = o orelse note(&c, 3), .a = c };
                const q = some(try rise(&c, 4));
                std.debug.print("{} {} {} {} ", .{ had, p.o == null, p.a, q });
                show(c);
                var none: ?void = null;
                _ = &none;
                const t = .{ none orelse note(&c, 5), @as(u8, 5), if (never) {} else note(&c, 6) };
                var r: E!void = note(&c, 7);
                r = if (never) error.A else note(&c, 8);
                std.debug.print("{} {} ", .{ t[1], if (r) |_| true else |_| false });
                show(c);
                const f = fails(&c) catch 9;
                std.debug.print("{} ", .{f});
                show(c);
            }
            """, 0, "1234567 3\n5 13 5\n4567 9\ntrue false 11 true 124 12\n5 true 5678 16\n9 0 17"),
        ("zero_size_void_calls_of_the_runtime_run_in_place", """
            const std = @import("std");
            const S = struct { e: void, a: u8 };
            pub fn main() !void {
                var c: u8 = 3;
                _ = &c;
                var buf = [_]u8{ 1, 2, 3 };
                var src = [_]u8{ 4, 5, 6 };
                _ = &src;
                const a = S{ .e = @memset(&buf, c), .a = buf[0] };
                const b = S{ .e = @memcpy(&buf, &src), .a = buf[2] };
                std.debug.print("{} {}\n", .{ a.a, b.a });
                var store: [64]u8 = undefined;
                var fba = std.heap.FixedBufferAllocator.init(&store);
                const al = fba.allocator();
                const m = try al.alloc(u8, 40);
                const d = S{ .e = al.free(m), .a = 1 };
                const p = try al.create(u32);
                p.* = 7;
                const e = .{ al.destroy(p), @as(u8, 2) };
                const pg = std.heap.page_allocator;
                const again = try pg.create(u32);
                const g = S{ .e = pg.destroy(again), .a = 3 };
                std.debug.print("{} {} {}\n", .{ d.a, e[1], g.a });
                var list: std.ArrayList(u8) = .empty;
                const f = S{ .e = try list.append(pg, c), .a = list.items[0] };
                const h = S{ .e = list.appendAssumeCapacity(c + 1), .a = list.items[1] };
                std.debug.print("{} {} {}\n", .{ f.a, h.a, list.items.len });
                const j = S{ .e = list.deinit(pg), .a = 4 };
                const k = S{ .e = std.debug.print("{} {s} {}\n", .{ c, "in place", c > 2 }), .a = 5 };
                var o: ?void = null;
                _ = &o;
                o = {};
                const q = S{ .e = o.?, .a = 6 };
                std.debug.print("{} {} {}\n", .{ j.a, k.a, q.a });
            }
            """, 0, "3 6\n1 2 3\n3 4 2\n3 in place true\n4 5 6"),
        ("zero_size_void_values_that_need_statements", """
            const std = @import("std");
            const E = error{A};
            const S = struct { e: void, a: u8 };
            var log: u64 = 0;
            fn note(p: *u8, k: u32) void { p.* += 1; log = log * 10 + k; }
            fn rise(p: *u8, k: u32) E!void { p.* += 1; if (k == 0) return error.A; log = log * 10 + k; }
            fn leaves(p: *u8, k: u32) void {
                const s = S{ .e = rise(p, k) catch return, .a = 8 };
                note(p, s.a);
            }
            fn skips(p: *u8, o: ?void) void {
                const s = S{ .e = o orelse return, .a = 9 };
                note(p, s.a);
            }
            pub fn main() void {
                var c: u8 = 0;
                const a = S{ .e = switch (c) { 0 => note(&c, 1), else => {} }, .a = c };
                const b = S{ .e = rise(&c, 0) catch note(&c, 2), .a = c };
                const d = S{ .e = rise(&c, 3) catch {}, .a = c };
                const e = S{ .e = rise(&c, 0) catch |err| note(&c, if (err == error.A) 4 else 5), .a = c };
                std.debug.print("{} {} {} {} {}\n", .{ log, a.a, b.a, d.a, e.a });
                var o: ?void = null;
                _ = &o;
                o = {};
                const f = S{ .e = blk: { if (c > 200) break :blk; note(&c, 6); }, .a = c };
                const g = S{ .e = if (o) |_| note(&c, 7) else {}, .a = c };
                std.debug.print("{} {} {}\n", .{ log, f.a, g.a });
                leaves(&c, 0);
                leaves(&c, 7);
                skips(&c, null);
                skips(&c, {});
                std.debug.print("{} {}\n", .{ log, c });
            }
            """, 0, "1234 1 3 4 6\n123467 7 8\n123467789 12"),
        ("zero_size_void_calls_of_the_runtime_take_constants", """
            const std = @import("std");
            const S = struct { e: void, a: i64 };
            const K = enum { big, small };
            pub fn main() !void {
                var i8s: [2]i8 = undefined;
                var u8s: [2]u8 = undefined;
                var f32s: [2]f32 = undefined;
                var wide: [2]u64 = undefined;
                var maybe: [2]?i8 = undefined;
                var x: u8 = 7;
                _ = &x;
                const fill = 5;
                const a = S{ .e = @memset(&i8s, -1), .a = i8s[1] };
                const b = S{ .e = @memset(&u8s, 'a' + 1), .a = u8s[1] };
                const c = S{ .e = @memset(&u8s, fill), .a = u8s[0] };
                const d = S{ .e = @memset(&f32s, -1.5), .a = @intFromFloat(f32s[1] * 2) };
                const e = S{ .e = @memset(&wide, x), .a = @intCast(wide[1]) };
                const f = S{ .e = @memset(&maybe, -2), .a = maybe[1] orelse 0 };
                std.debug.print("{} {} {} {} {} {}\n", .{ a.a, b.a, c.a, d.a, e.a, f.a });
                @memset(&wide, fill);
                @memset(&i8s, -3);
                std.debug.print("{} {}\n", .{ wide[1], i8s[0] });

                const al = std.heap.page_allocator;
                var list: std.ArrayList(i8) = .empty;
                defer list.deinit(al);
                try list.ensureTotalCapacity(al, 16);
                const g = S{ .e = list.appendAssumeCapacity(-1), .a = list.items[0] };
                const h = S{ .e = list.appendNTimesAssumeCapacity(-2 * 3, fill), .a = list.items[5] };
                const i = S{ .e = list.replaceRangeAssumeCapacity(1, 4 - 2, &.{ 8, fill, -9 }), .a = list.items[3] };
                std.debug.print("{} {} {} {}\n", .{ g.a, h.a, i.a, list.items.len });
                const j = S{ .e = list.shrinkRetainingCapacity(6 - 2), .a = @intCast(list.items.len) };
                const k = S{ .e = list.shrinkRetainingCapacity(list.items.len - 1), .a = @intCast(list.items.len) };
                var kinds: std.ArrayList(K) = .empty;
                defer kinds.deinit(al);
                try kinds.ensureTotalCapacity(al, 4);
                const l = S{ .e = kinds.appendAssumeCapacity(.small), .a = @intFromEnum(kinds.items[0]) };
                std.debug.print("{} {} {}\n", .{ j.a, k.a, l.a });
            }
            """, 0, "-1 98 5 -3 7 -2\n5 -3\n-1 -6 -9 7\n4 3 1"),
        ("zero_size_void_locals", """
            const std = @import("std");
            const E = error{A};
            const S = struct { e: void, a: u8 };
            var log: u64 = 0;
            fn note(k: u32) void { log = log * 10 + k; }
            fn rise(fails: bool) E!void { note(1); if (fails) return error.A; }
            fn some(none: bool) ?void { note(2); if (none) return null; return {}; }
            fn take(v: void, k: u32) void { _ = v; note(k); }
            fn show() void { std.debug.print("{} ", .{log}); log = 0; }
            fn run(bad: bool) E!void {
                const a: void = rise(bad) catch {};
                take(a, 3);
                var b: void = rise(bad) catch {};
                _ = &b;
                take(b, 3);
                show();
                const c: void = rise(bad) catch note(4);
                take(c, 3);
                const d: void = rise(bad) catch |err| note(if (err == error.A) 5 else 6);
                take(d, 3);
                const e: void = rise(bad) catch |err| {
                    if (err == error.A) note(7);
                };
                take(e, 3);
                show();
                const f: void = some(bad) orelse {};
                take(f, 3);
                const g: void = some(bad) orelse note(8);
                take(g, 3);
                const h: void = if (bad) note(9) else note(6);
                take(h, 3);
                show();
                const i: void = note(5);
                const j = S{ .e = i, .a = 4 };
                const k: ?void = i;
                b = rise(bad) catch {};
                b = rise(bad) catch note(6);
                std.debug.print("{} {} ", .{ j.a, k != null });
                show();
                const m: void = try rise(bad);
                take(m, 3);
                show();
            }
            pub fn main() void {
                run(false) catch note(9);
                run(true) catch note(9);
                show();
            }
            """, 0, "1313 131313 232363 4 true 511 13 1313 143153173 2328393 4 true 5116 19 "),
        ("zero_size_void_stores", """
            const std = @import("std");
            const E = error{A};
            const S = struct { e: void, a: u8 };
            var log: u64 = 0;
            var global: void = {};
            fn note(k: u32) void { log = log * 10 + k; }
            fn rise(fails: bool) E!void { note(1); if (fails) return error.A; }
            fn some(none: bool) ?void { note(2); if (none) return null; return {}; }
            fn take(v: void, k: u32) void { _ = v; note(k); }
            fn pair(k: u8) struct { void, u8 } { note(3); return .{ {}, k }; }
            fn width(none: bool) ?u0 { if (none) return null; return 0; }
            fn caught(bad: bool) void { return rise(bad) catch {}; }
            fn noted(bad: bool) void { return rise(bad) catch note(5); }
            fn missed(bad: bool) void { return some(bad) orelse note(6); }
            fn show() void { std.debug.print("{} ", .{log}); log = 0; }
            fn run(bad: bool) !void {
                var y: void = {};
                y = rise(bad) catch {};
                y = some(bad) orelse note(6);
                y = if (bad) note(7) else note(8);
                take(y, 4);
                global = rise(bad) catch |err| note(if (err == error.A) 5 else 9);
                take(global, 4);
                show();
                caught(bad);
                noted(bad);
                missed(bad);
                show();
                const a: void, const b = pair(4);
                take(a, b);
                var c: u8 = 0;
                y, c = pair(5);
                take(y, c);
                show();
                const al = std.heap.page_allocator;
                var list: std.ArrayList(void) = .empty;
                try list.append(al, note(4));
                try list.ensureTotalCapacity(al, 8);
                list.appendAssumeCapacity(note(5));
                const s = S{ .e = list.appendAssumeCapacity(note(6)), .a = @intCast(list.items.len) };
                const t = S{ .e = list.appendNTimesAssumeCapacity(note(7), 3), .a = @intCast(list.items.len) };
                std.debug.print("{} {} ", .{ s.a, t.a });
                show();
                const o = width(bad);
                const d: u8 = o orelse 5;
                const e: i32 = o orelse -4;
                const f: ?u8 = o orelse null;
                const g: u64 = o orelse d;
                std.debug.print("{} {} {} {}\n", .{ d, e, f orelse 7, g });
            }
            pub fn main() !void {
                try run(false);
                try run(true);
            }
            """, 0, "128414 112 3435 3 6 4567 0 0 0 0\n12674154 11526 3435 3 6 4567 5 -4 7 5"),
        ("zero_size_values_beside_null", """
            const std = @import("std");
            const E = error{A};
            const Z = struct {};
            var log: u64 = 0;
            fn note(k: u32) void { log = log * 10 + k; }
            fn zed(fails: bool) E!Z { note(1); if (fails) return error.A; return .{}; }
            fn maybe(none: bool) ?Z { note(2); if (none) return null; return .{}; }
            fn rise(fails: bool) E!void { note(3); if (fails) return error.A; }
            fn some(none: bool) ?void { note(4); if (none) return null; return {}; }
            fn returned(bad: bool) ?void { return rise(bad) catch null; }
            fn run(bad: bool) void {
                const a: ?Z = zed(bad) catch null;
                const b = zed(bad) catch null;
                const c = maybe(bad) orelse maybe(!bad);
                const d = if (bad) null else Z{};
                const e: ?Z = for (0..3) |i| {
                    if (i == 1 and bad) break Z{};
                } else null;
                std.debug.print("{} {} {} {} {} {}\n", .{ log, a != null, b != null, c != null, d != null, e != null });
                log = 0;
                const f: ?void = rise(bad) catch null;
                const g: ?void = rise(bad) catch note(5);
                const h: ?void = some(bad) orelse null;
                const i: ?void = if (bad) null else note(6);
                const j = returned(bad);
                std.debug.print("{} {} {} {} {} {}\n", .{ log, f != null, g != null, h != null, i != null, j != null });
                log = 0;
                var k = maybe(bad);
                const p = &k;
                _ = p.* orelse Z{};
                const l: ?u0 = if (bad) null else 0;
                const m: u8 = l orelse 5;
                const n: ?u8 = l orelse null;
                std.debug.print("{} {} {}\n", .{ p.* == null, m, n orelse 7 });
                log = 0;
            }
            pub fn main() void {
                run(false);
                run(true);
            }
            """, 0, "112 true true true true false\n33463 true true true true true\nfalse 0 0\n1122 false false true false true\n33543 false true false false false\ntrue 5 7"),
    ];

    /// <summary>The programs whose zig answer is of zig master alone, in the same form: 0.16.0, which CI's oracle pins, gives
    /// <c>getLast</c> of a <c>std.ArrayList(T)</c> as a <c>T</c>, and master as a <c>?T</c>. Checked by hand with
    /// 0.17.0-dev.667.</summary>
    public static readonly (string Name, string Source, int Exit, string Output)[] MasterPrograms =
    [
        ("zero_size_list_get_last", """
            const std = @import("std");
            const Z = struct {};
            pub fn main() !void {
                const a = std.heap.page_allocator;
                var l: std.ArrayList(Z) = .empty;
                defer l.deinit(a);
                try l.append(a, .{});
                const last = l.getLast();
                var v: std.ArrayList(void) = .empty;
                defer v.deinit(a);
                const none = v.getLast();
                try v.append(a, {});
                const got = v.getLast();
                std.debug.print("{} {} {}\n", .{ last != null, none != null, got != null });
            }
            """, 0, "true false true"),
    ];
}
