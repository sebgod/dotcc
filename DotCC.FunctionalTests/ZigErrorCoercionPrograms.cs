#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #433: an error value, or a plain value, that meets an error-union place, a
/// <c>return</c> included. Each names the exit code zig gives it. Run by <see cref="ZigErrorCoercionRunTests"/>, and
/// <see cref="Programs"/> is compared with zig by <see cref="ZigOracleTests"/>.</summary>
public static class ZigErrorCoercionPrograms
{
    private const string Set = "const E = error{ A, B };\n";

    /// <summary>What a <c>?E!?u8</c> holds: 4 none, 2 and 3 the errors, 1 a success that is <c>null</c>, else the value.</summary>
    private const string Seen = Set + "fn seen(r: ?E!?u8) u8 { const u = r orelse return 4; const p = u catch |e| return if (e == error.A) 2 else 3; return p orelse 1; }\n";

    /// <summary>What a <c>?E!u8</c> holds: 4 none, 2 and 3 the errors, else the value.</summary>
    private const string SeenPlain = Set + "fn seen(r: ?E!u8) u8 { const u = r orelse return 4; return u catch |e| if (e == error.A) 2 else 3; }\n";

    /// <summary>The programs, as (name, source, exit).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        // The issue's first comment.
        ("error_coercion_local_member", Set + "pub fn main() u8 { const r: E!u8 = E.A; return r catch 4; }", 4),
        ("error_coercion_store", Set + "pub fn main() u8 { var r: E!u8 = 5; _ = &r; r = error.B; return r catch 4; }", 4),
        ("error_coercion_struct_field", Set + "const S = struct { r: E!u8 };\npub fn main() u8 { const s = S{ .r = error.A }; return s.r catch 4; }", 4),
        ("error_coercion_array_element", Set + "pub fn main() u8 { const a = [2]E!u8{ 1, error.A }; return (a[0] catch 9) * 10 + (a[1] catch 4); }", 14),
        ("error_coercion_argument", Set + "fn f(x: E!u8) u8 { return x catch 4; }\npub fn main() u8 { return f(error.A) * 10 + f(3); }", 43),
        ("error_coercion_anyerror_void", "pub fn main() u8 { const r: anyerror!void = error.B; r catch return 4; return 0; }", 4),
        ("error_coercion_if_arm", Set + "pub fn main() u8 { var c = true; _ = &c; const r: E!u8 = if (c) error.A else 5; return r catch 4; }", 4),
        ("error_coercion_global", Set + "const g: E!u8 = error.A;\npub fn main() u8 { return g catch 4; }", 4),
        ("error_coercion_switch_arm", Set + "pub fn main() u8 { var k: u8 = 1; _ = &k; const r: E!u8 = switch (k) { 0 => 5, 1 => error.B, else => 7 }; return r catch |e| if (e == error.B) 4 else 3; }", 4),
        ("error_coercion_error_variable", Set + "pub fn main() u8 { const e: E = error.A; const r: E!u8 = e; return r catch 4; }", 4),

        // Forms that take their type from the place lower at the payload.
        ("error_coercion_struct_literal", Set + "const S = struct { v: u8 };\npub fn main() u8 { const r: E!S = .{ .v = 3 }; return (r catch S{ .v = 9 }).v; }", 3),
        ("error_coercion_enum_literal", Set + "const K = enum(u8) { a, b };\npub fn main() u8 { const r: E!K = .b; return @intFromEnum(r catch K.a) + 3; }", 4),
        ("error_coercion_cast_builtin", Set + "pub fn main() u8 { var w: u16 = 4; _ = &w; const r: E!u8 = @intCast(w); return r catch 9; }", 4),
        ("error_coercion_decl_literal_call", Set + "const S = struct { v: u8, fn init(v: u8) S { return .{ .v = v }; } };\npub fn main() u8 { const r: E!S = .init(4); return (r catch S{ .v = 9 }).v; }", 4),
        ("error_coercion_parenthesized", Set + "pub fn main() u8 { const r: E!u8 = (error.A); return r catch 4; }", 4),
        ("error_coercion_undefined_then_store", Set + "pub fn main() u8 { var r: E!u8 = undefined; _ = &r; r = error.A; return r catch 4; }", 4),

        // Arms.
        ("error_coercion_unreachable_arm", Set + "pub fn main() u8 { var c = true; _ = &c; const r: E!u8 = if (c) error.A else unreachable; return r catch 4; }", 4),
        ("error_coercion_call_arm", Set + "fn g() E!u8 { return 4; }\npub fn main() u8 { var c = true; _ = &c; const r: E!u8 = if (c) g() else error.A; return r catch 9; }", 4),
        ("error_coercion_void_arm", Set + "pub fn main() u8 { var c = true; _ = &c; const r: E!void = if (c) error.A else {}; r catch return 4; return 0; }", 4),
        ("error_coercion_pointer_arm", Set + "pub fn main() u8 { var x: u8 = 4; var c = true; _ = &c; const r: E!*u8 = if (c) &x else error.A; const p = r catch return 9; return p.*; }", 4),
        ("error_coercion_array_arm", Set + "pub fn main() u8 { var c = true; _ = &c; const r: E![2]u8 = if (c) .{ 3, 4 } else error.A; const a = r catch return 9; return a[0] + a[1] - 3; }", 4),
        ("error_coercion_capture_if_arm", Set + "pub fn main() u8 { var o: ?u8 = 1; _ = &o; const r: E!u8 = if (o) |_| error.A else 5; return r catch 4; }", 4),
        ("error_coercion_labeled_block_arm", Set + "pub fn main() u8 { var c = true; _ = &c; const r: E!u8 = blk: { if (c) break :blk error.A; break :blk 5; }; return r catch 4; }", 4),
        ("error_coercion_value_loop_arm", Set + "pub fn main() u8 { var i: u8 = 0; const r: E!u8 = while (i < 3) : (i += 1) { if (i == 1) break error.A; } else 5; return r catch 4; }", 4),
        ("error_coercion_orelse_arm", Set + "pub fn main() u8 { var o: ?u8 = null; _ = &o; const r: E!u8 = o orelse error.A; return r catch 4; }", 4),
        ("error_coercion_catch_arm", Set + "fn g() E!u8 { return error.A; }\npub fn main() u8 { const r: E!u8 = g() catch |e| switch (e) { error.A => error.B, error.B => 5 }; return r catch |e| if (e == error.B) 4 else 9; }", 4),
        ("error_coercion_optional_of_union", Set + "pub fn main() u8 { const r: ?E!u8 = error.A; if (r) |u| return u catch 4; return 9; }", 4),
        ("error_coercion_union_of_optional", Set + "pub fn main() u8 { const r: E!?u8 = error.A; const o = r catch return 4; return o orelse 9; }", 4),

        // Fallbacks that yield an error make the whole expression a union.
        ("error_coercion_orelse_set_member", Set + "pub fn main() u8 { var o: ?u8 = null; _ = &o; const r = o orelse E.A; return r catch 4; }", 4),
        ("error_coercion_orelse_variable", Set + "pub fn main() u8 { var o: ?u8 = null; _ = &o; const e: E = error.A; const r = o orelse e; return r catch 4; }", 4),
        ("error_coercion_orelse_block", Set + "pub fn main() u8 { var o: ?u8 = null; _ = &o; const r = o orelse blk: { break :blk error.A; }; return r catch 4; }", 4),
        ("error_coercion_orelse_present", Set + "pub fn main() u8 { var o: ?u8 = 4; _ = &o; const r = o orelse E.A; return r catch 9; }", 4),
        ("error_coercion_catch_capture", Set + "fn g() E!u8 { return error.A; }\npub fn main() u8 { const r = g() catch |e| e; return r catch 4; }", 4),
        ("error_coercion_catch_error", Set + "fn g() E!u8 { return error.A; }\npub fn main() u8 { const r = g() catch error.B; return r catch |e| if (e == error.B) 4 else 9; }", 4),
        ("error_coercion_catch_switch", Set + "fn g() E!u8 { return error.A; }\npub fn main() u8 { const r = g() catch |e| switch (e) { error.A => error.B, error.B => 5 }; return r catch |e| if (e == error.B) 4 else 9; }", 4),
        ("error_coercion_catch_runs_once", Set + "var n: u8 = 0;\nfn g() E!u8 { n += 1; return 4; }\npub fn main() u8 { const r = g() catch error.B; return (r catch 9) + n - 1; }", 4),

        // Every other typed place.
        ("error_coercion_field_store", Set + "const S = struct { r: E!u8 };\npub fn main() u8 { var s = S{ .r = 1 }; _ = &s; s.r = error.A; return s.r catch 4; }", 4),
        ("error_coercion_element_store", Set + "pub fn main() u8 { var a = [2]E!u8{ 1, 2 }; _ = &a; a[1] = error.A; return a[1] catch 4; }", 4),
        ("error_coercion_pointer_store", Set + "pub fn main() u8 { var r: E!u8 = 1; const p = &r; p.* = error.A; return r catch 4; }", 4),
        ("error_coercion_field_default", Set + "const S = struct { r: E!u8 = error.A };\npub fn main() u8 { const s = S{}; return s.r catch 4; }", 4),
        ("error_coercion_union_variant", Set + "const U = union(enum) { r: E!u8, n: u8 };\npub fn main() u8 { const u = U{ .r = error.A }; return switch (u) { .r => |r| r catch 4, .n => 9 }; }", 4),
        ("error_coercion_method_argument", Set + "const S = struct { fn f(_: S, x: E!u8) u8 { return x catch 4; } };\npub fn main() u8 { const s = S{}; return s.f(error.A); }", 4),
        ("error_coercion_function_pointer_argument", Set + "fn f(x: E!u8) u8 { return x catch 4; }\npub fn main() u8 { const p: *const fn (E!u8) u8 = &f; return p(error.A); }", 4),
        ("error_coercion_as", Set + "pub fn main() u8 { const r = @as(E!u8, error.A); return r catch 4; }", 4),
        ("error_coercion_comptime", Set + "pub fn main() u8 { const r: E!u8 = comptime error.A; return r catch 4; }", 4),
        ("error_coercion_var_global_store", Set + "var g: E!u8 = 5;\npub fn main() u8 { g = error.A; return g catch 4; }", 4),
        ("error_coercion_type_returning_field", Set + "fn Box(comptime T: type) type { return struct { r: E!T }; }\npub fn main() u8 { const b = Box(u8){ .r = error.A }; return b.r catch 4; }", 4),
        ("error_coercion_list_append", """
            const std = @import("std");
            const E = error{ A, B };
            pub fn main() !u8 {
                const a = std.heap.page_allocator;
                var l: std.ArrayList(E!u8) = .empty;
                defer l.deinit(a);
                try l.append(a, error.A);
                return l.items[0] catch 4;
            }
            """, 4),

        // A returned value takes the union too (GH #433, the second leg): arms of a payload that needs its type.
        ("error_coercion_return_if_string", """
            fn e(n: u8) ![]const u8 {
                return if (n == 0) error.Zero else "abc";
            }
            pub fn main() !u8 {
                const v = try e(1);
                if (e(0)) |_| return 9 else |_| {}
                return @intCast(v.len);
            }
            """, 3),
        ("error_coercion_return_if_string_reversed", """
            fn e(n: u8) ![]const u8 {
                return if (n != 0) "abc" else error.Zero;
            }
            pub fn main() !u8 {
                const v = try e(1);
                if (e(0)) |_| return 9 else |_| {}
                return @intCast(v.len);
            }
            """, 3),
        ("error_coercion_return_if_const_slice", """
            const t: []const u8 = "abc";
            fn e(n: u8) ![]const u8 {
                return if (n == 0) error.Zero else t;
            }
            pub fn main() !u8 {
                const v = try e(1);
                if (e(0)) |_| return 9 else |_| {}
                return @intCast(v.len);
            }
            """, 3),
        ("error_coercion_return_switch_string", """
            fn e(n: u8) ![]const u8 {
                return switch (n) {
                    0 => error.Zero,
                    1 => "abc",
                    else => "vwxyz",
                };
            }
            pub fn main() !u8 {
                const v = try e(1);
                if (e(0)) |_| return 9 else |_| {}
                return @intCast(v.len);
            }
            """, 3),
        ("error_coercion_return_if_struct_literal", """
            const S = struct { v: u8 };
            fn e(n: u8) !S {
                return if (n == 0) error.Zero else .{ .v = 3 };
            }
            pub fn main() !u8 {
                const v = try e(1);
                if (e(0)) |_| return 9 else |_| {}
                return v.v;
            }
            """, 3),
        ("error_coercion_return_sentinel_string", """
            fn f(c: bool) ![:0]const u8 { return if (c) "str" else error.X; }
            pub fn main() !u8 { return @intCast((try f(true)).len); }
            """, 3),
        ("error_coercion_return_enum_literal_arm", Set + """
            const K = enum(u8) { a, b };
            fn f(c: bool) E!K { return if (c) error.A else .b; }
            pub fn main() u8 { const x = f(false) catch K.a; const y = f(true) catch K.a; return @intFromEnum(x) * 10 + @intFromEnum(y); }
            """, 10),
        ("error_coercion_return_union_literal_arm", Set + """
            const U = union(enum) { a: u8, b: u8 };
            fn f(c: bool) E!U { return if (c) error.A else .{ .a = 3 }; }
            pub fn main() u8 { const u = f(false) catch return 9; if (f(true)) |_| return 8 else |_| {} return switch (u) { .a => |v| v, .b => 7 }; }
            """, 3),
        ("error_coercion_return_cast_builtin_arm", Set + """
            fn f(c: bool, w: u16) E!u8 { return if (c) error.A else @intCast(w); }
            pub fn main() u8 { return (f(false, 4) catch 9) * 10 + (f(true, 4) catch 3); }
            """, 43),
        ("error_coercion_return_null_arm", Set + """
            fn f(c: bool) E!?u8 { return if (c) error.A else null; }
            pub fn main() u8 { const o = f(false) catch return 9; if (f(true)) |_| return 8 else |_| {} return o orelse 4; }
            """, 4),
        ("error_coercion_return_call_beside_string_arm", Set + """
            fn g() E![]const u8 { return "abc"; }
            fn f(c: bool) E![]const u8 { return if (c) g() else "vw"; }
            pub fn main() u8 { const a = f(true) catch return 9; const b = f(false) catch return 9; return @intCast(a.len * 10 + b.len); }
            """, 32),
        ("error_coercion_return_switch_in_if_arm", Set + """
            fn f(c: bool, k: u8) E!u8 { return if (c) switch (k) { 0 => error.A, else => 5 } else 7; }
            pub fn main() u8 { return (f(true, 0) catch 3) * 40 + (f(true, 1) catch 9) * 10 + (f(false, 0) catch 9); }
            """, 177),
        ("error_coercion_return_parenthesized_if", Set + """
            fn f(c: bool) E![]const u8 { return (if (c) "abc" else error.A); }
            pub fn main() u8 { const a = f(true) catch return 9; if (f(false)) |_| return 8 else |_| {} return @intCast(a.len); }
            """, 3),

        ("error_coercion_return_void_block_arm", Set + "fn g() void {}\nfn f(c: bool) E!void { return if (c) blk: { g(); break :blk {}; } else error.A; }\npub fn main() u8 { var r: u8 = 0; f(false) catch { r = 4; }; f(true) catch return 9; return r; }", 4),
        ("error_coercion_return_address_of_literal_arm", Set + "fn f(c: bool) E![]const u8 { return if (c) &[0]u8{} else error.A; }\npub fn main() u8 { const a = f(true) catch return 9; if (f(false)) |_| return 8 else |_| {} return @intCast(a.len + 4); }", 4),

        ("error_coercion_return_void_call_beside_error_arm", Set + "var t: u8 = 0;\nfn bump() void { t += 4; }\nfn f(k: u8) E!void { return switch (k) { 0 => error.A, else => bump() }; }\npub fn main() u8 { var r: u8 = 0; f(0) catch { r = 3; }; f(1) catch return 9; return r * 10 + t; }", 34),
        ("error_coercion_return_void_call_in_errdefer_fn", Set + "var t: u8 = 0;\nfn bump() void { t += 4; }\nfn f(c: bool) E!void { errdefer t += 1; return if (c) error.A else bump(); }\npub fn main() u8 { var r: u8 = 0; f(true) catch { r = 3; }; f(false) catch return 9; return r * 10 + t; }", 35),

        // Returned values that gave an error's code as a success, or did not compile.
        ("error_coercion_return_capture_if", Set + """
            fn f(o: ?u8) E!u8 { return if (o) |v| v else error.A; }
            pub fn main() u8 { return (f(5) catch 9) * 10 + (f(null) catch 3); }
            """, 53),
        ("error_coercion_return_catch_error", Set + """
            fn g() E!u8 { return error.A; }
            fn f() E!u8 { return g() catch error.B; }
            pub fn main() u8 { return f() catch |e| if (e == error.B) 4 else 9; }
            """, 4),
        ("error_coercion_return_orelse_member", Set + """
            fn f(o: ?u8) E!u8 { return o orelse E.B; }
            pub fn main() u8 { const a = f(5) catch 9; const b = f(null) catch |e| if (e == error.B) @as(u8, 4) else 9; return a * 10 + b; }
            """, 54),
        ("error_coercion_return_catch_switch", Set + """
            fn g() E!u8 { return error.A; }
            fn f() E!u8 { return g() catch |e| switch (e) { error.A => error.B, error.B => 5 }; }
            pub fn main() u8 { return f() catch |e| if (e == error.B) 4 else 9; }
            """, 4),
        ("error_coercion_return_catch_capture", Set + """
            fn g() E!u8 { return error.A; }
            fn f() E!u8 { return g() catch |e| e; }
            pub fn main() u8 { return f() catch |e| if (e == error.A) 4 else 9; }
            """, 4),
        ("error_coercion_return_orelse_variable", Set + """
            fn f(o: ?u8, e: E) E!u8 { return o orelse e; }
            pub fn main() u8 { return (f(5, error.A) catch 9) * 10 + (f(null, error.A) catch 4); }
            """, 54),
        ("error_coercion_return_labeled_block", Set + """
            fn f(c: bool) E!u8 { return blk: { if (c) break :blk error.A; break :blk 5; }; }
            pub fn main() u8 { return (f(true) catch 3) * 10 + (f(false) catch 9); }
            """, 35),
        ("error_coercion_return_switch_block_prong", Set + """
            fn f(k: u8) E!u8 { return switch (k) { 0 => blk: { break :blk 5; }, else => error.A }; }
            pub fn main() u8 { return (f(1) catch 3) * 10 + (f(0) catch 9); }
            """, 35),

        // errdefer runs whenever the returned value turns out to be an error.
        ("error_coercion_errdefer_if", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; return if (c) error.A else 5; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_switch", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; const k: u8 = if (c) 0 else 1; return switch (k) { 0 => error.A, else => 5 }; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_orelse", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; const o: ?u8 = if (c) null else 5; return o orelse error.A; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_capture_if", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; const o: ?u8 = if (c) null else 5; return if (o) |v| v else error.A; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_catch", Set + """
            var n: u8 = 0;
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u8 { errdefer n += 1; return g(c) catch error.B; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_catch_return", Set + """
            var n: u8 = 0;
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u8 { errdefer n += 1; const v = g(c) catch |e| return e; return v; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_labeled_block", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; return blk: { if (c) break :blk error.A; break :blk 5; }; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_variable", Set + """
            var n: u8 = 0;
            fn f(c: bool) E!u8 { errdefer n += 1; var r: E!u8 = 5; _ = &r; if (c) r = error.A; return r; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return a * 20 + b * 10 + n; }
            """, 111),
        ("error_coercion_errdefer_call", Set + """
            var n: u8 = 0;
            fn g() E!u8 { return error.A; }
            fn f() E!u8 { errdefer n += 1; return g(); }
            pub fn main() u8 { const a = f() catch 3; return a * 10 + n; }
            """, 31),
        ("error_coercion_errdefer_call_success", Set + """
            var n: u8 = 0;
            fn g() E!u8 { return 4; }
            fn f() E!u8 { errdefer n += 1; return g(); }
            pub fn main() u8 { const a = f() catch 3; return a * 10 + n; }
            """, 40),
        ("error_coercion_errdefer_call_once", Set + """
            var n: u8 = 0;
            fn g() E!u8 { n += 1; return 4; }
            fn f() E!u8 { errdefer n += 10; return g(); }
            pub fn main() u8 { const a = f() catch 3; return a * 10 + n; }
            """, 41),
        ("error_coercion_errdefer_void_call", Set + """
            var n: u8 = 0;
            fn g() E!void { return error.A; }
            fn f() E!void { errdefer n += 1; return g(); }
            pub fn main() u8 { var a: u8 = 0; f() catch { a = 3; }; return a * 10 + n; }
            """, 31),
        ("error_coercion_errdefer_pointer_payload", Set + """
            var n: u8 = 0;
            var x: u8 = 4;
            fn f(c: bool) E!*u8 { errdefer n += 1; return if (c) error.A else &x; }
            pub fn main() u8 { var a: u8 = 0; if (f(true)) |_| return 9 else |_| { a = 1; } const p = f(false) catch return 8; return a * 100 + p.* * 10 + n; }
            """, 141),

        // A slice or an array returned from an arm still escapes (no stack promotion).
        ("error_coercion_return_heap_slice_arm", """
            const std = @import("std");
            const E = error{ A, B };
            var n: u8 = 0;
            fn f(c: bool) E![]u8 {
                const a = std.heap.page_allocator;
                const s = a.alloc(u8, 3) catch return error.B;
                s[0] = 4;
                if (!c) {
                    a.free(s);
                    return error.A;
                }
                return if (c) s else error.A;
            }
            fn clobber() u8 {
                var junk: [64]u8 = undefined;
                for (&junk, 0..) |*p, i| p.* = @intCast(i);
                return junk[1];
            }
            pub fn main() u8 {
                const s = f(true) catch return 9;
                const k = clobber();
                return s[0] * 10 + k;
            }
            """, 41),
        ("error_coercion_errdefer_heap_slice", """
            const std = @import("std");
            const E = error{ A, B };
            var n: u8 = 0;
            fn f(c: bool) E![]u8 {
                const a = std.heap.page_allocator;
                const s = a.alloc(u8, 3) catch return error.B;
                errdefer n += 1;
                s[0] = 4;
                if (!c) {
                    a.free(s);
                    return error.A;
                }
                return if (c) s else error.A;
            }
            fn clobber() u8 {
                var junk: [64]u8 = undefined;
                for (&junk, 0..) |*p, i| p.* = @intCast(i);
                return junk[1];
            }
            pub fn main() u8 {
                const s = f(true) catch return 9;
                const k = clobber();
                return s[0] * 10 + k;
            }
            """, 41),
        ("error_coercion_return_array_arm", Set + """
            fn f(c: bool) E![2]u8 { var a = [2]u8{ 3, 4 }; _ = &a; return if (c) a else error.A; }
            pub fn main() u8 { const v = f(true) catch return 9; if (f(false)) |_| return 8 else |_| {} return v[0] * 10 + v[1]; }
            """, 34),
        ("error_coercion_errdefer_array", Set + """
            var n: u8 = 0;
            fn g() E![2]u8 { return .{ 3, 4 }; }
            fn f() E![2]u8 { errdefer n += 1; return g(); }
            pub fn main() u8 { const v = f() catch return 9; return v[0] * 10 + v[1] + n; }
            """, 34),

        // An `orelse` or `catch` whose operand has another payload than the place, or whose arm is a call or a void block: the
        // arm is at the declared union, and the operand's payload is coerced to its payload.
        ("error_coercion_orelse_block_wider_local", Set + """
            pub fn main() u8 { var o: ?u8 = null; _ = &o; const r: E!u16 = o orelse blk: { break :blk error.A; }; _ = r catch return 4; return 1; }
            """, 4),
        ("error_coercion_orelse_block_wider_local_present", Set + """
            pub fn main() u8 { var o: ?u8 = 5; _ = &o; const r: E!u16 = o orelse blk: { break :blk error.A; }; return @intCast(r catch return 4); }
            """, 5),
        ("error_coercion_return_orelse_block_wider", Set + """
            fn f(o: ?u8) E!u32 { return o orelse blk: { break :blk error.A; }; }
            pub fn main() u8 { const a = f(5) catch 9; const b = f(null) catch 4; return @intCast(a * 10 + b); }
            """, 54),
        ("error_coercion_return_orelse_block_optional", Set + """
            fn f(o: ?u8) E!?u8 { return o orelse blk: { break :blk error.A; }; }
            pub fn main() u8 { const a = f(5) catch return 9; const b = f(null) catch return (a orelse 9) * 10 + 4; return b orelse 8; }
            """, 54),
        ("error_coercion_return_catch_block_wider", Set + """
            fn g() E!u8 { return error.A; }
            fn f() E!u32 { return g() catch |e| blk: { if (e == error.A) break :blk error.B; break :blk 7; }; }
            pub fn main() u8 { return @intCast(f() catch |e| if (e == error.B) @as(u32, 4) else 9); }
            """, 4),
        ("error_coercion_errdefer_orelse_block_wider", Set + """
            var n: u32 = 0;
            fn f(o: ?u8) E!u32 { errdefer n += 1; return o orelse blk: { break :blk error.A; }; }
            pub fn main() u8 { const a = f(null) catch 3; const b = f(5) catch 9; return @intCast(a * 20 + b * 10 + n); }
            """, 111),
        ("error_coercion_return_orelse_error_wider", Set + """
            fn f(o: ?u8) E!u32 { return o orelse error.A; }
            pub fn main() u8 { const a = f(5) catch 9; const b = f(null) catch 4; return @intCast(a * 10 + b); }
            """, 54),
        ("error_coercion_return_orelse_member_wider", Set + """
            fn f(o: ?u8) E!u32 { return o orelse E.A; }
            pub fn main() u8 { const a = f(5) catch 9; const b = f(null) catch 4; return @intCast(a * 10 + b); }
            """, 54),
        ("error_coercion_return_orelse_error_optional", Set + """
            fn f(o: ?u8) E!?u8 { return o orelse error.A; }
            pub fn main() u8 { const a = f(5) catch return 9; const b = f(null) catch return (a orelse 9) * 10 + 4; return b orelse 8; }
            """, 54),
        ("error_coercion_return_orelse_null_optional", Set + """
            fn f(o: ?u8) E!?u8 { return o orelse null; }
            pub fn main() u8 { const a = f(5) catch return 9; const b = f(null) catch return 8; return (a orelse 9) * 10 + (b orelse 4); }
            """, 54),
        ("error_coercion_return_orelse_optional_call", Set + """
            fn h(c: bool) ?u8 { return if (c) 7 else null; }
            fn f(o: ?u8, c: bool) E!?u8 { return o orelse h(c); }
            pub fn main() u8 { const a = f(5, true) catch return 9; const b = f(null, true) catch return 8; const d = f(null, false) catch return 7; return (a orelse 9) * 10 + (b orelse 9) + (d orelse 4); }
            """, 61),
        ("error_coercion_return_catch_error_wider", Set + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u32 { return g(c) catch error.B; }
            pub fn main() u8 { const a = f(false) catch 9; const b = f(true) catch |e| if (e == error.B) @as(u32, 4) else 8; return @intCast(a * 10 + b); }
            """, 54),
        ("error_coercion_return_catch_value_wider", Set + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u32 { return g(c) catch 300; }
            pub fn main() u8 { return @intCast((f(false) catch 9) * 10 + (f(true) catch 9) / 100); }
            """, 53),
        ("error_coercion_return_orelse_value_wider", Set + """
            fn f(o: ?u8) E!u32 { return o orelse 300; }
            pub fn main() u8 { return @intCast((f(5) catch 9) * 10 + (f(null) catch 9) / 100); }
            """, 53),
        ("error_coercion_catch_switch_wider_failure", Set + """
            fn g() E!u8 { return error.A; }
            pub fn main() u8 { const r: E!u16 = g() catch |e| switch (e) { error.A => error.B, error.B => 5 }; return @intCast(r catch |e| if (e == error.B) @as(u16, 4) else 9); }
            """, 4),
        ("error_coercion_catch_switch_wider_success", Set + """
            fn g() E!u8 { return 6; }
            pub fn main() u8 { const r: E!u16 = g() catch |e| switch (e) { error.A => error.B, error.B => 5 }; return @intCast(r catch 9); }
            """, 6),
        ("error_coercion_catch_capture_wider", Set + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u32 { return g(c) catch |e| if (e == error.A) error.B else 7; }
            pub fn main() u8 { const a = f(false) catch 9; const b = f(true) catch |e| if (e == error.B) @as(u32, 4) else 8; return @intCast(a * 10 + b); }
            """, 54),
        ("error_coercion_store_orelse_wider", Set + """
            pub fn main() u8 { var o: ?u8 = null; _ = &o; var r: E!u16 = 1; _ = &r; r = o orelse error.A; return @intCast(r catch 4); }
            """, 4),
        ("error_coercion_argument_catch_wider", Set + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn k(x: E!u32) u32 { return x catch 4; }
            pub fn main() u8 { const a = k(g(true) catch error.B); const b = k(g(false) catch error.B); return @intCast(a + b * 10); }
            """, 54),
        ("error_coercion_field_orelse_block_wider", Set + """
            const S = struct { n: u8, r: E!u32 };
            pub fn main() u8 { var o: ?u8 = null; _ = &o; const s = S{ .n = 3, .r = o orelse blk: { break :blk error.A; } }; return @intCast((s.r catch 4) * 10 + s.n); }
            """, 43),
        ("error_coercion_return_orelse_slice_call", Set + """
            fn h(c: bool) E![]const u8 { return if (c) error.A else "vw"; }
            fn f(o: ?[]const u8, c: bool) E![]const u8 { return o orelse h(c); }
            pub fn main() u8 { const a = f("abc", true) catch return 9; const b = f(null, false) catch return 8; _ = f(null, true) catch return @intCast(a.len * 10 + b.len); return 7; }
            """, 32),
        ("error_coercion_return_catch_slice_error_call", Set + """
            fn mk() E { return error.B; }
            fn g(c: bool) E![]const u8 { return if (c) error.A else "abc"; }
            fn f(c: bool) E![]const u8 { return g(c) catch mk(); }
            pub fn main() u8 { const a = f(false) catch return 9; _ = f(true) catch |e| return @intCast(a.len * 10 + @as(usize, if (e == error.B) 4 else 8)); return 7; }
            """, 34),
        ("error_coercion_return_catch_slice_literal", Set + """
            fn g(c: bool) E![]const u8 { return if (c) error.A else "abc"; }
            fn f(c: bool) E![]const u8 { return g(c) catch "vw"; }
            pub fn main() u8 { const a = f(false) catch return 9; const b = f(true) catch return 8; return @intCast(a.len * 10 + b.len); }
            """, 32),
        ("error_coercion_return_catch_void_switch", Set + """
            var n: u8 = 4;
            fn h(k: u8) E!void { return switch (k) { 0 => error.A, 1 => error.B, else => {} }; }
            fn f(k: u8) E!void { return h(k) catch |e| switch (e) { error.B => error.A, error.A => {} }; }
            pub fn main() u8 { f(0) catch return 9; f(2) catch return 8; f(1) catch |e| return if (e == error.A) n else 7; return 6; }
            """, 4),
        ("error_coercion_return_catch_void_block", Set + """
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) E!void { return h(c) catch {}; }
            pub fn main() u8 { f(true) catch return 9; f(false) catch return 8; return 4; }
            """, 4),
        ("error_coercion_return_catch_void_block_runs", Set + """
            var n: u8 = 0;
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) E!void { return h(c) catch { n += 4; }; }
            pub fn main() u8 { f(true) catch return 9; f(false) catch return 8; return n; }
            """, 4),
        ("error_coercion_return_catch_void_error", Set + """
            var n: u8 = 4;
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) E!void { return h(c) catch error.B; }
            pub fn main() u8 { var r: u8 = 0; f(true) catch |e| { r = if (e == error.B) 3 else 5; }; f(false) catch return 9; return r * 10 + n; }
            """, 34),
        ("error_coercion_return_catch_void_labeled_block", Set + """
            var n: u8 = 0;
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) E!void { return h(c) catch blk: { n += 4; break :blk error.B; }; }
            pub fn main() u8 { var r: u8 = 0; f(true) catch |e| { r = if (e == error.B) 3 else 5; }; f(false) catch return 9; return r * 10 + n; }
            """, 34),
        ("error_coercion_errdefer_catch_void_switch", Set + """
            var n: u8 = 0;
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) E!void { errdefer n += 1; return h(c) catch |e| switch (e) { error.A => error.B, error.B => {} }; }
            pub fn main() u8 { var r: u8 = 0; f(true) catch |e| { r = if (e == error.B) 3 else 5; }; f(false) catch return 9; return r * 10 + n; }
            """, 31),
        ("error_coercion_errdefer_catch_wider", Set + """
            var n: u32 = 0;
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) E!u32 { errdefer n += 1; return g(c) catch error.B; }
            pub fn main() u8 { const a = f(true) catch 3; const b = f(false) catch 9; return @intCast(a * 20 + b * 10 + n); }
            """, 111),
        ("error_coercion_return_orelse_pointer_error", Set + """
            var x: u8 = 5;
            fn f(o: ?*u8) E!*u8 { return o orelse E.A; }
            pub fn main() u8 { const a = f(&x) catch return 9; _ = f(null) catch return a.* * 10 + 4; return 8; }
            """, 54),
        ("error_coercion_return_orelse_pointer_call", Set + """
            var x: u8 = 5;
            var y: u8 = 4;
            fn h() E!*u8 { return &y; }
            fn f(o: ?*u8) E!*u8 { return o orelse h(); }
            pub fn main() u8 { const a = f(&x) catch return 9; const b = f(null) catch return 8; return a.* * 10 + b.*; }
            """, 54),
        ("error_coercion_return_orelse_array_call", Set + """
            fn h() E![2]u8 { return .{ 1, 2 }; }
            fn f(o: ?[2]u8) E![2]u8 { return o orelse h(); }
            pub fn main() u8 { const a = f(.{ 3, 4 }) catch return 9; const b = f(null) catch return 8; return a[0] * 10 + b[1]; }
            """, 32),
        ("error_coercion_return_orelse_runs_lazily", Set + """
            var n: u8 = 0;
            fn h() E!u8 { n += 1; return error.A; }
            fn f(o: ?u8) E!u8 { return o orelse h(); }
            pub fn main() u8 { const a = f(5) catch 9; const b = f(null) catch 3; return a * 10 + b + n; }
            """, 54),
        ("error_coercion_return_orelse_unreachable", Set + """
            fn f(o: ?u8) E!u32 { return o orelse unreachable; }
            pub fn main() u8 { return @intCast(f(4) catch 9); }
            """, 4),

        // An integer operand payload at a float union, which takes every integer it holds exactly.
        ("error_coercion_float_orelse_error", Set + """
            fn f(o: ?u8) E!f64 { return o orelse error.A; }
            pub fn main() u8 { const a = f(7) catch 1.5; const b = f(null) catch 2.5; return @intFromFloat(a * 10 + b * 2); }
            """, 75),
        ("error_coercion_float_orelse_error_widths", Set + """
            fn a(o: ?u16) E!f32 { return o orelse error.A; }
            fn b(o: ?i32) E!f64 { return o orelse error.A; }
            fn c(o: ?u32) E!f64 { return o orelse error.A; }
            fn d(o: ?i25) E!f32 { return o orelse error.A; }
            fn e(o: ?u64) E!f128 { return o orelse error.A; }
            fn f(o: ?u100) E!f128 { return o orelse error.A; }
            pub fn main() u8 {
                var n: u8 = 0;
                if ((a(65535) catch 0) == 65535) n += 1;
                if ((b(-2147483647) catch 0) == -2147483647) n += 2;
                if ((c(4294967295) catch 0) == 4294967295) n += 4;
                if ((d(-16777215) catch 0) == -16777215) n += 8;
                if ((e(18446744073709551615) catch 0) == 18446744073709551615.0) n += 16;
                if ((f(1180591620717411303425) catch 0) == 1180591620717411303425.0) n += 32;
                if (a(null)) |_| {} else |_| n += 64;
                if (f(null)) |_| {} else |_| n += 128;
                return n;
            }
            """, 255),
        ("error_coercion_float_orelse_return", Set + """
            fn f(o: ?u8) u8 { const r: E!f64 = o orelse return 1; const v = r catch return 2; return @intFromFloat(v * 2); }
            pub fn main() u8 { return f(null) * 10 + f(4); }
            """, 18),
        ("error_coercion_float_orelse_break", Set + """
            pub fn main() u8 {
                var n: u8 = 0;
                const all = [_]?u8{ 3, 4, null, 5 };
                for (all) |o| {
                    const r: E!f32 = o orelse break;
                    const v = r catch 9;
                    n += @intFromFloat(v * 2);
                }
                return n;
            }
            """, 14),
        ("error_coercion_float_catch", Set + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn a(c: bool) E!f32 { const r: E!f32 = g(c) catch 1.5; return r; }
            fn b(c: bool) E!f64 { return g(c) catch error.B; }
            fn d(c: bool) E!f64 { const r: E!f64 = g(c) catch return error.B; return r; }
            pub fn main() u8 {
                const x = (a(true) catch 9) * 10 + (a(false) catch 9);
                const y = (b(true) catch 2.5) * 2 + (b(false) catch 9);
                const z = (d(true) catch 3.5) * 2 + (d(false) catch 9);
                return @intFromFloat(x * 5 + y + z);
            }
            """, 122),
        ("error_coercion_float_in_an_optional", Set + """
            fn a(o: ?u8) ?E!f64 { return o orelse error.A; }
            fn b(o: ?u8) E!?f64 { return o orelse error.A; }
            fn seen(r: ?E!f64) f64 { const u = r orelse return 1; return u catch 2; }
            pub fn main() u8 {
                const p = b(6) catch return 9;
                const q: ?f64 = b(null) catch 7.5;
                return @intFromFloat(seen(a(null)) * 40 + seen(a(5)) + (p orelse 9) + (q orelse 9) * 2);
            }
            """, 106),
        ("error_coercion_float_plain_value", Set + """
            fn f(x: u64) E!f128 { return x; }
            fn g(x: u16) E!f32 { const r: E!f32 = x; return r; }
            pub fn main() u8 {
                const a = f(18446744073709551615) catch return 1;
                const b = g(9) catch return 2;
                return if (a == 18446744073709551615.0) @intFromFloat(b) else 3;
            }
            """, 9),

        // A constant that is a `null` of an optional type is that optional, so it is a success that holds `null`.
        ("error_coercion_optional_union_container_null", Seen + """
            const S = struct {
                const none: ?u8 = null;
                const five: ?u8 = 5;
                const nothing = null;
                fn get() ?E!?u8 { return none; }
            };
            pub fn main() u8 {
                const a: ?E!?u8 = S.none;
                const b: ?E!?u8 = S.five;
                const c: ?E!?u8 = S.nothing;
                const d = S.none orelse 7;
                return seen(a) * 40 + seen(b) * 10 + seen(c) * 3 + seen(S.get()) + d;
            }
            """, 110),

        // An `orelse` or `catch` at an optional of a union: a `null` fallback is none, never a success that holds `null`.
        ("error_coercion_optional_union_orelse_null", Seen + """
            fn f(o: ?u8) u8 { const r: ?E!?u8 = o orelse null; return seen(r); }
            pub fn main() u8 { return f(null) * 10 + f(5); }
            """, 45),
        ("error_coercion_optional_union_catch_null", Seen + """
            fn g(k: u8) E!?u8 { return switch (k) { 0 => error.A, 1 => null, else => 5 }; }
            fn f(k: u8) u8 { const r: ?E!?u8 = g(k) catch null; return seen(r); }
            pub fn main() u8 { return f(0) * 40 + f(1) * 10 + f(2); }
            """, 175),
        ("error_coercion_optional_union_catch_null_other_payload", Seen + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) u8 { const r: ?E!?u8 = g(c) catch null; return seen(r); }
            pub fn main() u8 { return f(true) * 10 + f(false); }
            """, 45),
        ("error_coercion_optional_union_return_orelse_null", Seen + """
            fn f(o: ?u8) ?E!?u8 { return o orelse null; }
            pub fn main() u8 { return seen(f(null)) * 10 + seen(f(5)); }
            """, 45),
        ("error_coercion_optional_union_return_catch_null", Seen + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn f(c: bool) ?E!?u8 { return g(c) catch null; }
            pub fn main() u8 { return seen(f(true)) * 10 + seen(f(false)); }
            """, 45),
        ("error_coercion_optional_union_block_arm", Seen + """
            fn f(o: ?u8, c: bool) u8 { const r: ?E!?u8 = o orelse blk: { if (c) break :blk error.B; break :blk null; }; return seen(r); }
            pub fn main() u8 { return f(null, false) * 40 + f(null, true) * 10 + f(5, true); }
            """, 195),
        ("error_coercion_optional_union_switch_arm", Seen + """
            fn g(k: u8) E!?u8 { return switch (k) { 0 => error.A, 1 => error.B, else => 5 }; }
            fn f(k: u8) u8 { const r: ?E!?u8 = g(k) catch |e| switch (e) { error.A => null, error.B => 7 }; return seen(r); }
            pub fn main() u8 { return f(0) * 40 + f(1) * 5 + f(2); }
            """, 200),
        ("error_coercion_optional_union_if_arm", Seen + """
            fn g(k: u8) E!u8 { return switch (k) { 0 => error.A, 1 => error.B, else => 5 }; }
            fn f(k: u8) u8 { const r: ?E!?u8 = g(k) catch |e| if (e == error.A) null else e; return seen(r); }
            pub fn main() u8 { return f(0) * 40 + f(1) * 10 + f(2); }
            """, 195),
        ("error_coercion_optional_union_field", Seen + """
            const T = struct { r: ?E!?u8 };
            fn f(o: ?u8) u8 { const t = T{ .r = o orelse null }; return seen(t.r); }
            pub fn main() u8 { return f(null) * 10 + f(5); }
            """, 45),
        ("error_coercion_optional_union_store_and_argument", Seen + """
            fn f(o: ?u8) u8 { var r: ?E!?u8 = error.A; _ = &r; r = o orelse null; return seen(r); }
            pub fn main() u8 { var o: ?u8 = null; _ = &o; return f(null) * 40 + f(5) * 10 + seen(o orelse null); }
            """, 214),
        ("error_coercion_optional_union_optional_value", Seen + """
            fn f(o: ?u8) u8 { const r: ?E!?u8 = o; return seen(r); }
            pub fn main() u8 { return f(null) * 10 + f(5); }
            """, 15),
        ("error_coercion_optional_union_plain_payload", SeenPlain + """
            fn g(c: bool) E!u8 { return if (c) error.A else 5; }
            fn a(o: ?u8) ?E!u8 { return o orelse null; }
            fn b(c: bool) ?E!u8 { return g(c) catch null; }
            fn d(o: ?u8) ?E!u8 { return o orelse error.B; }
            pub fn main() u8 { return seen(a(null)) * 40 + seen(b(true)) * 10 + seen(d(null)) * 5 + seen(a(5)) + seen(b(false)) + seen(d(5)) - 10; }
            """, 220),
        ("error_coercion_optional_union_void_payload", Set + """
            fn seen(r: ?E!void) u8 { const u = r orelse return 4; u catch return 2; return 5; }
            fn h(c: bool) E!void { if (c) return error.A; }
            fn f(c: bool) u8 { const r: ?E!void = h(c) catch null; return seen(r); }
            fn g(c: bool) u8 { const r: ?E!void = h(c) catch {}; return seen(r); }
            pub fn main() u8 { return f(true) * 40 + f(false) * 10 + g(true); }
            """, 215),
        ("error_coercion_optional_union_return_void", Set + """
            fn seen(r: ?E!void) u8 { const u = r orelse return 4; u catch return 2; return 5; }
            fn f(n: u8) ?E!void {
                if (n == 0) return null;
                if (n == 1) return error.A;
                if (n == 2) return {};
                return;
            }
            pub fn main() u8 { return seen(f(0)) * 40 + seen(f(1)) * 10 + seen(f(2)) + seen(f(3)); }
            """, 190),
    ];
}
