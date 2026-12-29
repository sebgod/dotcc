#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>Zig programs over error sets that have their members (GH #485, #139): merged sets and what meets them. Each
/// names the exit code zig gives it. Run by <see cref="ZigErrorSetRunTests"/>, and <see cref="Programs"/> is compared with
/// zig by <see cref="ZigOracleTests"/>.</summary>
public static class ZigErrorSetPrograms
{
    private const string Sets = "const A = error{X};\nconst B = error{Y};\n";

    private const string Merged = Sets + "const E = A || B;\n";

    private const string Pair = "const E = error{ X, Y };\nconst A = error{X};\n";

    private const string Wide = "const E = error{ X, Y, Z };\nconst S = error{ Y, Z };\n"
        + "fn g(k: u8) E!u8 { if (k == 0) return error.X; if (k == 1) return error.Y; return k; }\n";

    /// <summary>The programs, as (name, source, exit).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        // The issue's comment.
        ("error_set_merged_switch", Merged + "fn g(k: u8) E!u8 { if (k == 0) return error.X; if (k == 1) return error.Y; return k; }\n"
            + "fn h(k: u8) u8 { return g(k) catch |e| switch (e) { error.X => 10, error.Y => 20 }; }\n"
            + "pub fn main() u8 { return h(0) + h(1) + h(2); }", 32),
        ("error_set_merged_with_anyerror", "const A = error{X};\nconst E = A || anyerror;\nfn g() E!void { return error.Q; }\n"
            + "pub fn main() u8 { g() catch |e| return if (e == error.Q) 1 else 2; return 0; }", 1),
        ("error_set_compare_outside", "const E = error{ X, Y };\npub fn main() u8 { var e: E = error.X; _ = &e; return if (e == error.Z) 1 else 3; }", 3),

        ("error_set_operands_declared_later", "const E = A || B;\nfn g() E!void { return error.Y; }\n" + Sets
            + "pub fn main() u8 { g() catch |e| return if (e == E.Y) 4 else 2; return 0; }", 4),
        ("error_set_written_in_place", "fn g() (error{X} || error{Y})!void { return error.Y; }\n"
            + "pub fn main() u8 { g() catch |e| return if (e == error.Y) 4 else 2; return 0; }", 4),
        ("error_set_in_a_container", Sets + "const S = struct { const E = A || B; fn g() E!void { return S.E.X; } };\n"
            + "pub fn main() u8 { S.g() catch |e| return if (e == S.E.X) 4 else 2; return 0; }", 4),
        ("error_set_errors_meet", "pub fn main() u8 { var c = true; _ = &c; const e = if (c) error.X else error.Y; return if (e == error.X) 4 else 2; }", 4),
        ("error_set_error_among_unions", Merged + "fn g() E!u8 { return error.X; }\n"
            + "pub fn main() u8 { var c = false; _ = &c; const r = if (c) g() else error.Y; return r catch |e| if (e == error.Y) 4 else 2; }", 4),
        ("error_set_captured_and_returned", Merged + "fn g() E!u8 { return error.Y; }\nfn h() E!u8 { return g() catch |e| return e; }\n"
            + "pub fn main() u8 { return h() catch |e| if (e == error.Y) 4 else 2; }", 4),
        ("error_set_two_generic_instances", "fn code(e: anytype) u8 { return if (e == error.X) 1 else 3; }\n"
            + "pub fn main() u8 { return code(error.X) + code(error.Y); }", 4),
        ("error_set_type_parameter", Merged + "fn pick(comptime S: type, e: S) u8 { return if (e == error.X) 1 else 3; }\n"
            + "pub fn main() u8 { return pick(E, error.X) + pick(B, error.Y); }", 4),

        // Types that differ in a set alone, or in where a set ends, are not one instance.
        ("error_set_end_in_instance_name", "fn k(comptime T: type) u8 { if (T == error{A}!*u8) return 1; return 2; }\n"
            + "pub fn main() u8 { return k(error{ A, p }!u8) * 10 + k(error{A}!*u8); }", 21),
        ("error_set_payload_in_instance_name", "const Stat = struct { a: u8 };\nconst File_Stat = struct { a: u8, b: u32 };\n"
            + "fn first(comptime T: type, x: T) u8 { const v = x catch return 9; return v.a; }\n"
            + "pub fn main() u8 { return first(error{ A, File }!Stat, Stat{ .a = 3 }) * 10 + first(error{A}!File_Stat, File_Stat{ .a = 4, .b = 5 }); }", 34),
        ("error_set_slices_as_anytype", "fn len(s: anytype) u8 { return @intCast(s.len); }\n"
            + "pub fn main() u8 { const a = [_]error{X}{error.X}; const b = [_]error{Y}{ error.Y, error.Y }; const s: []const error{X} = &a; const t: []const error{Y} = &b; return len(s) * 10 + len(t); }", 12),
        ("error_set_slice_type_argument", "fn k(comptime T: type) u8 { if (T == []const error{A}) return 1; return 2; }\n"
            + "pub fn main() u8 { return k([]const error{B}) * 10 + k([]const error{A}); }", 21),
        ("error_set_array_type_argument", "fn k(comptime T: type) u8 { if (T == [2]error{A}) return 1; return 2; }\n"
            + "pub fn main() u8 { return k([2]error{B}) * 10 + k([2]error{A}); }", 21),
        ("error_set_functions_as_anytype", "fn f() error{X}!u8 { return 3; }\nfn g() error{Y}!u8 { return 4; }\nfn call(h: anytype) u8 { return h() catch 1; }\n"
            + "pub fn main() u8 { return call(&f) * 10 + call(&g); }", 34),
        ("error_set_in_a_type_function", "fn Box(comptime T: type) type { return struct { v: T }; }\n"
            + "pub fn main() u8 { const a = [_]error{X}{error.X}; const b = [_]error{Y}{ error.Y, error.Y }; const s = Box([]const error{X}){ .v = &a }; const t = Box([]const error{Y}){ .v = &b }; return @intCast(s.v.len * 10 + t.v.len); }", 12),
        // A switch without prongs, and prongs that name their error through a constant.
        ("error_set_empty_switch", "fn g() error{}!u8 { return 7; }\npub fn main() u8 { const v = if (g()) |x| x else |e| switch (e) {}; return v + (g() catch |e| switch (e) {}); }", 14),
        ("error_set_constant_prong", Pair + "const ex = error.X;\nconst wide: E = error.Y;\nfn h(e: E) u8 { return switch (e) { ex => 1, error.Y => 2 }; }\n"
            + "fn w(e: E) u8 { return switch (e) { error.X => 3, wide => 4 }; }\npub fn main() u8 { return h(error.X) * 10 + w(error.Y); }", 14),
        ("error_set_local_constant_prong", Pair + "const N = struct { const y: E = error.Y; };\n"
            + "fn h(e: E) u8 { const ex: E = error.X; switch (e) { ex => return 2, N.y => return 5 } }\n"
            + "pub fn main() u8 { return h(error.X) * 10 + h(error.Y); }", 25),

        // Beside each program of the issue that zig refuses, one that it takes.
        ("error_set_union_declared", Pair + "pub fn main() u8 { const e: E!u8 = error.Y; return e catch 3; }", 3),
        ("error_set_argument", Pair + "fn f(e: E) u8 { return if (e == error.Y) 5 else 1; }\npub fn main() u8 { return f(error.Y); }", 5),
        ("error_set_catch_switch", Pair + "fn g(k: u8) E!u8 { if (k == 1) return error.Y; return k; }\n"
            + "pub fn main() u8 { return g(1) catch |e| switch (e) { error.X => 10, error.Y => 20 }; }", 20),
        ("error_set_returned_call", Pair + "fn g() A!void { return error.X; }\nfn h() E!void { return g(); }\npub fn main() u8 { h() catch return 4; return 0; }", 4),
        ("error_set_tried_call", Pair + "fn g() A!void { return error.X; }\nfn h() E!void { try g(); }\npub fn main() u8 { h() catch return 4; return 0; }", 4),
        ("error_set_stored", Pair + "pub fn main() u8 { var e: E = error.X; e = error.Y; return if (e == error.Y) 6 else 1; }", 6),
        ("error_set_switch_else", Pair + "pub fn main() u8 { var e: E = error.Y; _ = &e; return switch (e) { error.X => 10, else => 12 }; }", 12),
        ("error_set_field", Pair + "const S = struct { e: E };\npub fn main() u8 { const s = S{ .e = error.Y }; return if (s.e == error.Y) 8 else 1; }", 8),
        ("error_set_into_anyerror", Pair + "pub fn main() u8 { const e: E = error.X; const f: anyerror = e; return if (f == error.X) 9 else 1; }", 9),
        // Captures.
        ("error_set_else_capture_fits", Wide + "fn h(k: u8) S!u8 { return g(k) catch |e| switch (e) { error.X => 10, else => |o| return o }; }\n"
            + "pub fn main() u8 { return (h(0) catch 1) + (h(1) catch 2) + (h(2) catch 3); }", 14),
        ("error_set_prong_capture_fits", Wide + "fn h(k: u8) S!u8 { return g(k) catch |e| switch (e) { error.X => 10, error.Y, error.Z => |o| return o }; }\n"
            + "pub fn main() u8 { return (h(0) catch 1) + (h(1) catch 2) + (h(2) catch 3); }", 14),
        ("error_set_if_capture", Pair + "fn g() A!u8 { return error.X; }\nfn h() E!u8 { if (g()) |v| { return v; } else |e| return e; }\n"
            + "pub fn main() u8 { return h() catch |e| if (e == error.X) 4 else 2; }", 4),
        ("error_set_loop_capture", "const A = error{ X, Y };\nfn g(k: u8) A!u8 { if (k == 0) return error.X; return k; }\n"
            + "fn h() A!u8 { var k: u8 = 3; while (g(k)) |_| { k -= 1; } else |e| return e; return 0; }\n"
            + "pub fn main() u8 { return h() catch 9; }", 9),
        // The values that a place gets.
        ("error_set_orelse", "pub fn main() u8 { var o: ?error{X} = null; _ = &o; const e = o orelse error.Y; const f: error{ X, Y } = e; return if (f == error.Y) 1 else 0; }", 1),
        ("error_set_block_value", Pair + "pub fn main() u8 { var c = true; _ = &c; const e: E = blk: { if (c) break :blk error.Y; break :blk error.X; }; return if (e == error.Y) 4 else 2; }", 4),
        ("error_set_switch_value", Pair + "pub fn main() u8 { var k: u8 = 1; _ = &k; const e: E = switch (k) { 0 => error.X, else => error.Y }; return if (e == error.Y) 4 else 2; }", 4),
        ("error_set_catch_value", Pair + "fn g() E!u8 { return error.Y; }\npub fn main() u8 { var f: E = error.X; const v = g() catch |e| blk: { f = e; break :blk 3; }; return if (f == error.Y) v else 0; }", 3),
        // Smaller sets in bigger places.
        ("error_set_optional_subset", Pair + "pub fn main() u8 { var a: ?A = error.X; _ = &a; const s: ?E = a; return if (s.? == error.X) 1 else 0; }", 1),
        ("error_set_array_subset", Pair + "pub fn main() u8 { var a = [_]A{error.X}; _ = &a; const s: [1]E = a; return if (s[0] == error.X) 1 else 0; }", 1),
        ("error_set_slice_subset", Pair + "pub fn main() u8 { var a = [_]A{error.X}; const s: []const E = &a; return if (s[0] == error.X) 1 else 0; }", 1),
        ("error_set_union_subset", Pair + "fn g() A!u8 { return 7; }\npub fn main() u8 { const u: E!u8 = g(); return u catch 1; }", 7),
        ("error_set_fn_pointer_subset", Pair + "fn g() A!u8 { return 7; }\npub fn main() u8 { const p: *const fn () E!u8 = &g; return p() catch 1; }", 7),
        ("error_set_method", Pair + "const S = struct { e: E, fn pick(self: S, a: A) E { _ = self; return a; } };\n"
            + "pub fn main() u8 { const s = S{ .e = error.Y }; return if (s.pick(error.X) == error.X) 4 else 2; }", 4),
        ("error_set_member_through_a_set", Pair + "fn f() E!void { return A.X; }\npub fn main() u8 { f() catch |e| return if (e == E.X) 4 else 2; return 0; }", 4),
        ("error_set_comptime_call", Pair + "fn pick(comptime k: u8) E { return if (k == 0) error.X else error.Y; }\n"
            + "pub fn main() u8 { return if (pick(1) == error.Y) 4 else 2; }", 4),
        ("error_set_compare_reversed", Pair + "pub fn main() u8 { var e: E = error.X; _ = &e; return if (error.Z == e) 1 else 3; }", 3),
    ];
}
