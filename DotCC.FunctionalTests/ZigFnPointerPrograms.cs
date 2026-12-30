#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #488: a store into a list of function pointers, and a pointer to a place that holds
/// one; and of GH #487 and #517 (the <c>fn_calls_</c> rows): a call through any expression that is a function pointer; and the <c>fn_notes_</c> rows, what the review of GH #488
/// found beside them: a function given to <c>anytype</c>, held by a <c>const</c>, in a tuple, of the C calling convention.
/// Each names the exit code zig gives it. Run by <see cref="ZigFnPointerRunTests"/>, and compared with zig by
/// <see cref="ZigOracleTests"/>.</summary>
public static class ZigFnPointerPrograms
{
    /// <summary>The two functions every program chooses between, and the pointer type.</summary>
    private const string Head = """
        const F = *const fn () u8;
        fn three() u8 { return 3; }
        fn four() u8 { return 4; }

        """;

    /// <summary>A program whose <c>main</c> starts from a writable array of two <c>&amp;three</c>.</summary>
    /// <param name="body">The statements between the array and the call of its second element.</param>
    /// <param name="decls">Top-level declarations the statements use.</param>
    private static string Array2(string body, string decls = "") =>
        Head + decls + "\npub fn main() u8 {\n    var a = [2]F{ &three, &three };\n    " + body +
        "\n    const h = a[1];\n    return h();\n}\n";

    /// <summary>A program whose <c>main</c> starts from a writable local <c>g</c> holding <c>&amp;three</c>.</summary>
    /// <param name="body">The statements between the local and the call of what it holds.</param>
    /// <param name="decls">Top-level declarations the statements use.</param>
    private static string Single(string body, string decls = "") =>
        Head + decls + "\npub fn main() u8 {\n    var g: F = &three;\n    " + body +
        "\n    const h = g;\n    return h();\n}\n";

    /// <summary>Every program as (name, source, exit).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        ("fn_pointers_issue_slice_store", """
            fn f() u8 { return 3; }
            fn g() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]*const fn () u8{ f, f };
                const s: []*const fn () u8 = &a;
                s[1] = g;
                const h = a[1];
                return h();
            }
            """, 4),
        ("fn_pointers_issue_capture_store", """
            fn f() u8 { return 3; }
            fn g() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]*const fn () u8{ f, f };
                const s: []*const fn () u8 = &a;
                for (s) |*p| p.* = g;
                const h = a[1];
                return h();
            }
            """, 4),
        ("fn_pointers_slice_store", Array2("const s: []F = &a;\n    s[1] = &four;"), 4),
        ("fn_pointers_capture_store", Array2("const s: []F = &a;\n    for (s) |*p| p.* = &four;"), 4),
        ("fn_pointers_array_capture_store", Array2("for (&a) |*p| p.* = &four;"), 4),
        ("fn_pointers_field_slice_store", Array2("const s = S{ .fs = &a };\n    s.fs[1] = &four;", "const S = struct { fs: []F };"), 4),
        ("fn_pointers_many_pointer_store", Array2("const s: [*]F = &a;\n    s[1] = &four;"), 4),
        ("fn_pointers_optional_slice_store", Head + """
            pub fn main() u8 {
                var a = [2]?F{ null, null };
                const s: []?F = &a;
                s[1] = &four;
                const h = a[1].?;
                return h();
            }
            """, 4),
        ("fn_pointers_slice_parameter_store", Array2("set(&a, &four);", "fn set(s: []F, g: F) void { s[1] = g; }"), 4),
        ("fn_pointers_pointer_to_element", Array2("const p = &a[1];\n    p.* = &four;"), 4),
        ("fn_pointers_pointer_to_slice_element", Array2("const s: []F = &a;\n    const p = &s[1];\n    p.* = &four;"), 4),
        ("fn_pointers_pointer_parameter", Single("set(&g, &four);", "fn set(p: *F, g: F) void { p.* = g; }"), 4),
        ("fn_pointers_pointer_to_pointer_type", Single("const p: **const fn () u8 = &g;\n    p.* = &four;"), 4),
        ("fn_pointers_pointer_to_local", Single("const p = &g;\n    p.* = &four;"), 4),
        ("fn_pointers_pointer_to_field", Head + """
            const S = struct { f: F };
            pub fn main() u8 {
                var s = S{ .f = &three };
                const p = &s.f;
                p.* = &four;
                const h = s.f;
                return h();
            }
            """, 4),
        ("fn_pointers_pointer_to_global", Head + """
            var g: F = &three;
            pub fn main() u8 {
                const p: *F = &g;
                p.* = &four;
                const h = g;
                return h();
            }
            """, 4),
        ("fn_pointers_read_through_const_pointer", Head + """
            fn get(p: *const F) u8 {
                const h = p.*;
                return h();
            }
            pub fn main() u8 {
                const g: F = &four;
                return get(&g);
            }
            """, 4),
        ("fn_pointers_alias_of_function_type", Head + """
            const Fn = fn () u8;
            pub fn main() u8 {
                var a = [2]*const Fn{ &three, &three };
                const s: []*const Fn = &a;
                s[1] = &four;
                const h = a[1];
                return h();
            }
            """, 4),
        ("fn_pointers_type_of_a_function", Head + """
            fn run(g: *const @TypeOf(three)) u8 { return g(); }
            pub fn main() u8 {
                var g: *const @TypeOf(three) = &three;
                g = &four;
                return run(g);
            }
            """, 4),
        ("fn_pointers_address_of_a_function", Head + """
            const alias = four;
            fn run(g: F) u8 { return g(); }
            pub fn main() u8 {
                const local = three;
                return run(&(four)) * 10 - run(&alias) * 8 - run(&local) * 1 - 1;
            }
            """, 4),

        // Calls through an expression (GH #487, #517).
        ("fn_calls_issue_element", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 { const a = [2]F{ &three, &four }; return a[1](); }
            """, 4),
        ("fn_calls_issue_field_element", """
            fn f() u8 { return 3; }
            const S = struct { g: [2]*const fn () u8 };
            pub fn main() u8 { const s = S{ .g = .{ f, f } }; const h = s.g[0]; return h() + s.g[1](); }
            """, 6),
        ("fn_calls_issue_optional_field", """
            const S = struct {
                n: u8,
                done: ?*const fn (*S) void = null,
                fn run(self: *S) void {
                    if (self.done) |d| d(self);
                    self.done.?(self);
                }
            };
            fn add(s: *S) void {
                s.n += 2;
            }
            pub fn main() u8 {
                var s = S{ .n = 1, .done = &add };
                s.run();
                return s.n;
            }
            """, 5),
        ("fn_calls_unwrap_result", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return f(k).?();
            }
            """, 3),
        ("fn_calls_orelse_result", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (f(k) orelse unreachable)();
            }
            """, 3),
        ("fn_calls_call_of_call", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return get(k)();
            }
            """, 4),
        ("fn_calls_through_pointer", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const g: F = get(k);
                const pf = &g;
                return pf.*();
            }
            """, 4),
        ("fn_calls_if_callee", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (if (k == 1) &three else &four)();
            }
            """, 3),
        ("fn_calls_switch_callee", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (switch (k) {
                    1 => &three,
                    else => &four,
                })();
            }
            """, 3),
        ("fn_calls_block_callee", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return blk: {
                    break :blk get(k);
                }();
            }
            """, 4),
        ("fn_calls_as_callee", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return @as(F, get(k))();
            }
            """, 4),
        ("fn_calls_parenthesized_name", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (three)();
            }
            """, 3),
        ("fn_calls_parenthesized_address", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (&three)();
            }
            """, 3),
        ("fn_calls_parenthesized_field", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            const S = struct { g: F };
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const s = S{ .g = &four };
                return (s.g)();
            }
            """, 4),
        ("fn_calls_optional_field_unwrap", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            const S = struct { o: ?F };
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                const s = S{ .o = &four };
                return s.o.?();
            }
            """, 4),
        ("fn_calls_namespaced_address", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            fn f(n: u8) ?F { return if (n == 0) null else &three; }
            fn get(n: u8) F { return if (n == 0) &three else &four; }
            const N = struct { fn g() u8 { return 4; } };
            pub fn main() u8 {
                var k: u8 = 1;
                _ = &k;
                return (&N.g)();
            }
            """, 4),
        ("fn_calls_slice_element", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]F{ &three, &four };
                const s: []F = &a;
                return s[1]();
            }
            """, 4),
        ("fn_calls_pointer_to_array_element", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]F{ &three, &four };
                const p: *[2]F = &a;
                return p[1]();
            }
            """, 4),
        ("fn_calls_global_table", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            const table = [2]F{ &three, &four };
            pub fn main() u8 {
                var a = [2]F{ &three, &four };
                _ = &a;
                return table[1]();
            }
            """, 4),
        ("fn_calls_global_var_table", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            var table = [2]F{ &three, &three };
            pub fn main() u8 {
                var a = [2]F{ &three, &four };
                _ = &a;
                table[0] = &four;
                return table[0]();
            }
            """, 4),
        ("fn_calls_element_arguments", """
            const B = *const fn (u8, u8) u8;
            fn add(x: u8, y: u8) u8 { return x + y; }
            fn sub(x: u8, y: u8) u8 { return x - y; }
            pub fn main() u8 {
                var a = [2]B{ &add, &sub };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return a[0](k, 4) + a[k](9, k);
            }
            """, 13),
        ("fn_calls_void_statement", """
            const V = *const fn (*u8) void;
            fn inc(q: *u8) void { q.* += 1; }
            fn dec(q: *u8) void { q.* -= 1; }
            pub fn main() u8 {
                const a = [2]V{ &inc, &dec };
                var k: u8 = 1;
                a[0](&k);
                a[0](&k);
                a[1](&k);
                return k;
            }
            """, 2),
        ("fn_calls_error_union", """
            const E = *const fn (u8) anyerror!u8;
            fn e(n: u8) anyerror!u8 {
                if (n == 0) return error.E;
                return n;
            }
            pub fn main() u8 {
                const a = [2]E{ &e, &e };
                var k: u8 = 1;
                _ = &k;
                return (a[0](0) catch 5) + (a[k](k) catch 9);
            }
            """, 6),
        ("fn_calls_enum_literal_argument", """
            const C = enum { a, b };
            fn pick(c: C) u8 { return if (c == .b) 7 else 1; }
            pub fn main() u8 {
                const a = [1]*const fn (C) u8{&pick};
                return a[0](.b);
            }
            """, 7),
        ("fn_calls_capture_call", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]F{ &three, &four };
                var n: u8 = 0;
                for (&a) |*q| n += q.*();
                return n;
            }
            """, 7),
        ("fn_calls_optional_slice_element", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 {
                var a = [2]?F{ null, &four };
                const s: []?F = &a;
                return s[1].?();
            }
            """, 4),
        ("fn_calls_tuple_element", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            pub fn main() u8 {
                var x: F = &three;
                var y: F = &four;
                _ = &x;
                _ = &y;
                const t = .{ x, y };
                return t[1]();
            }
            """, 4),
        ("fn_calls_chain", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            const H = *const fn () F;
            fn pick() F { return &four; }
            fn outer() H { return &pick; }
            pub fn main() u8 { return outer()()(); }
            """, 4),
        ("fn_calls_callee_once", """
            const F = *const fn () u8;
            fn three() u8 { return 3; }
            fn four() u8 { return 4; }
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            pub fn main() u8 {
                const a = [2]F{ &three, &four };
                const r = a[next()]();
                return r * 10 + cnt;
            }
            """, 41),
        ("fn_calls_callee_then_argument", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return a[next()](next());
            }
            pub fn main() u8 { return run() catch 255; }
            """, 102),
        ("fn_calls_callee_then_try", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                const r = a[next()](try bump());
                return r + cnt;
            }
            pub fn main() u8 { return run() catch 255; }
            """, 122),
        ("fn_calls_callee_then_block", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return a[k](blk: {
                    k = 0;
                    break :blk k;
                });
            }
            pub fn main() u8 { return run() catch 255; }
            """, 100),
        ("fn_calls_element_before_block_store", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                a[0] = &hundred;
                return a[0](blk: {
                    a[0] = &plain;
                    break :blk 5;
                });
            }
            pub fn main() u8 { return run() catch 255; }
            """, 105),
        ("fn_calls_name_before_block_store", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                var g: G = &hundred;
                _ = &g;
                return g(blk: {
                    g = &plain;
                    break :blk 5;
                });
            }
            pub fn main() u8 { return run() catch 255; }
            """, 105),
        ("fn_calls_field_before_block_store", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            const S = struct { g: G };
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                var s = S{ .g = &hundred };
                _ = &s;
                return s.g(blk: {
                    s.g = &plain;
                    break :blk 5;
                });
            }
            pub fn main() u8 { return run() catch 255; }
            """, 105),
        ("fn_calls_element_before_argument_call", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            var j: u8 = 1;
            fn flip() u8 { j = 0; return 7; }
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return a[j](flip());
            }
            pub fn main() u8 { return run() catch 255; }
            """, 107),
        ("fn_calls_name_before_argument_call", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            var h: G = &hundred;
            fn swap() u8 { h = &plain; return 7; }
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return h(swap());
            }
            pub fn main() u8 { return run() catch 255; }
            """, 107),
        ("fn_calls_callee_call_then_try", """
            var cnt: u8 = 0;
            fn next() u8 { cnt += 1; return cnt; }
            fn bump() anyerror!u8 { cnt += 10; return cnt; }
            fn plain(n: u8) u8 { return n; }
            fn hundred(n: u8) u8 { return n + 100; }
            const G = *const fn (u8) u8;
            fn pick() G { cnt += 1; return if (cnt == 1) &hundred else &plain; }
            fn run() anyerror!u8 {
                var a = [2]G{ &plain, &hundred };
                var k: u8 = 1;
                _ = &a;
                _ = &k;
                return pick()(try bump()) + cnt;
            }
            pub fn main() u8 { return run() catch 255; }
            """, 122),
        ("fn_calls_typed_results", """
            fn a32() i32 { return 40; }
            fn a64() i64 { return 50; }
            fn af() f64 { return 2.5; }
            fn take(x: i32, y: i64, z: f64) u8 { return @intCast(x + @as(i32, @intCast(y)) + @as(i32, @intFromFloat(z))); }
            pub fn main() u8 {
                const x = [1]*const fn () i32{&a32};
                const y = [1]*const fn () i64{&a64};
                const z = [1]*const fn () f64{&af};
                const p: i64 = x[0]() + 1;
                const q = y[0]() * 2;
                const r = z[0]() * 2.0;
                return take(x[0](), y[0](), z[0]()) + @as(u8, @intCast(p + q - 140)) + @as(u8, @intFromFloat(r));
            }
            """, 98),
        ("fn_notes_anytype_param_address", Head + """
            fn run(f: anytype) u8 { const p: F = &f; return p(); }
            pub fn main() u8 { return run(four); }

            """, 4),
        ("fn_notes_comptime_anytype_param_address", Head + """
            fn run(comptime f: anytype) u8 { const p: F = &f; return p(); }
            pub fn main() u8 { return run(four); }

            """, 4),
        ("fn_notes_anytype_param_address_into_field", Head + """
            const S = struct { f: F };
            fn run(f: anytype) u8 { const s = S{ .f = &f }; return s.f(); }
            pub fn main() u8 { return run(four); }

            """, 4),
        ("fn_notes_anytype_param_address_passed_on", Head + """
            fn inner(g: F) u8 { return g(); }
            fn run(f: anytype) u8 { return inner(&f); }
            pub fn main() u8 { return run(four); }

            """, 4),
        ("fn_notes_anytype_param_is_a_function", Head + """
            fn kind(f: anytype) u8 { return if (@typeInfo(@TypeOf(f)) == .@"fn") 1 else 2; }
            pub fn main() u8 { return kind(four) * 10 + kind(&four); }

            """, 12),
        ("fn_notes_anytype_function_and_pointer_instances", Head + """
            fn run(f: anytype) u8 { return f(); }
            pub fn main() u8 { return run(four) * 10 + run(&three); }

            """, 43),
        ("fn_notes_switch_const_address", Head + """
            const which = 1;
            const f = switch (which) { 1 => three, else => four };
            pub fn main() u8 { const p: F = &f; return p(); }

            """, 3),
        ("fn_notes_deref_const_address", Head + """
            pub fn main() u8 { const f = (&four).*; const p: F = &f; return p(); }

            """, 4),
        ("fn_notes_local_switch_const_address", Head + """
            const which = 1;
            pub fn main() u8 { const f = switch (which) { 1 => three, else => four }; const p: F = &f; return p(); }

            """, 3),
        ("fn_notes_global_deref_const_address", Head + """
            const f = (&four).*;
            pub fn main() u8 { const p: F = &f; return p() + f(); }

            """, 8),
        ("fn_notes_generic_over_function_type_and_pointer", Head + """
            fn Box(comptime T: type) type { return struct { p: *const T }; }
            pub fn main() u8 { var g: F = &three; _ = &g; const a = Box(F){ .p = &g }; const b = Box(fn () u8){ .p = &four }; return a.p.*() * 10 + b.p(); }

            """, 34),
        ("fn_notes_generic_over_pointer_and_function_type", Head + """
            fn Box(comptime T: type) type { return struct { p: *const T }; }
            pub fn main() u8 { const b = Box(fn () u8){ .p = &four }; var g: F = &three; _ = &g; const a = Box(F){ .p = &g }; return a.p.*() * 10 + b.p(); }

            """, 34),
        ("fn_notes_tuple_to_anytype", Head + """
            fn run(t: anytype) u8 { return t[0]() * 10 + t[1](); }
            pub fn main() u8 { return run(.{ &three, &four }); }

            """, 34),
        ("fn_notes_tuple_of_names_to_anytype", Head + """
            fn run(t: anytype) u8 { return t[0]() * 10 + t[1](); }
            pub fn main() u8 { return run(.{ three, four }); }

            """, 34),
        ("fn_notes_tuple_local", Head + """
            pub fn main() u8 { const t = .{ &three, &four }; return t[0]() * 10 + t[1](); }

            """, 34),
        ("fn_notes_struct_literal_to_anytype", Head + """
            fn run(t: anytype) u8 { return t.a() * 10 + t.b(); }
            pub fn main() u8 { return run(.{ .a = &three, .b = &four }); }

            """, 34),
        ("fn_notes_tuple_of_value_and_address", Head + """
            fn run(t: anytype) u8 { return t[0]() * 10 + t[1](); }
            pub fn main() u8 { var g: F = &three; _ = &g; return run(.{ g, &four }); }

            """, 34),
        ("fn_notes_c_convention_variable", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            pub fn main() u8 { var g: CF = &c3; _ = &g; return g(); }

            """, 3),
        ("fn_notes_c_convention_element", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            pub fn main() u8 { var a = [2]CF{ &c3, &c4 }; _ = &a; return a[1](); }

            """, 4),
        ("fn_notes_c_convention_through_pointer", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            pub fn main() u8 { var g: CF = &c3; const p = &g; p.* = &c4; return p.*(); }

            """, 4),
        ("fn_notes_c_convention_field", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            const S = struct { f: CF };
            pub fn main() u8 { var s = S{ .f = &c3 }; _ = &s; return s.f(); }

            """, 3),
        ("fn_notes_c_convention_const_alias", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            pub fn main() u8 { const h = c4; const p: CF = &h; return p() * 10 + h(); }

            """, 44),
        ("fn_notes_c_convention_param_return_global", Head + """
            fn c3() callconv(.c) u8 { return 3; }
            fn c4() callconv(.c) u8 { return 4; }
            const CF = *const fn () callconv(.c) u8;
            fn take(f: CF) u8 { return f(); }
            fn pick(n: u8) CF { return if (n == 0) &c3 else &c4; }
            var g: CF = &c3;
            pub fn main() u8 { _ = &g; return take(&c4) * 10 + pick(0)() + g(); }

            """, 46),
        ("fn_notes_field_builtin_container", Head + """
            const S = struct { fn f() u8 { return 4; } };
            pub fn main() u8 { return @field(S, "f")(); }

            """, 4),
        ("fn_notes_tuple_element_by_name", Head + """
            pub fn main() u8 { const t = .{ &three, &four }; return t.@"0"() * 10 + t.@"1"(); }

            """, 34),
        ("fn_notes_field_builtin_value", Head + """
            const U = union { f: F, n: u8 };
            pub fn main() u8 { var u = U{ .f = &four }; _ = &u; return u.f(); }

            """, 4),
        ("fn_notes_union_field_call", Head + """
            const U = union(enum) { f: F, n: u8 };
            pub fn main() u8 { var u = U{ .f = &four }; _ = &u; return u.f(); }

            """, 4),
        ("fn_notes_callee_five", Head + """
            const S = struct { g: F };
            pub fn main() u8 { const s = S{ .g = &four }; return @field(s, "g")(); }

            """, 4),
        ("fn_notes_field_builtin_container_call", Head + """
            const S = struct { n: u8, fn f(s: S) u8 { return s.n; } };
            pub fn main() u8 { const s = S{ .n = 4 }; return @field(S, "f")(s); }

            """, 4),
        ("fn_notes_global_table", Head + """
            const t = [_]F{ three, &four };
            pub fn main() u8 { return t[0]() * 10 + t[1](); }

            """, 34),
        ("fn_notes_c_convention_export_method_anytype", """
            const CF = *const fn () callconv(.c) u8;
            fn c3() callconv(.c) u8 { return 3; }
            export fn c4() u8 { return 4; }
            const S = struct { fn c5() callconv(.c) u8 { return 5; } };
            var g: CF = &c3;
            fn twice(f: anytype) u8 { return f() * 2; }
            pub fn main() u8 { _ = &g; const a = [_]CF{ &c4, &S.c5 }; return g() + a[0]() + a[1]() + c3() + twice(&c4) + @as(u8, @intFromBool(g == &c3)); }
            """, 24),
        ("fn_notes_c_convention_bool", """
            const Test = *const fn (u8) callconv(.c) bool;
            const Flip = *const fn (bool) callconv(.c) bool;
            export fn is_big(n: u8) bool { return n > 3; }
            fn flip(b: bool) callconv(.c) bool { return !b; }
            pub fn main() u8 {
                var t: Test = &is_big;
                var f: Flip = &flip;
                _ = &t;
                _ = &f;
                return @as(u8, @intFromBool(t(4))) * 10 + @as(u8, @intFromBool(f(t(2))));
            }
            """, 11),
        ("fn_notes_switch_with_unreachable_prong", Head + """
            pub fn main() u8 {
                const n: u8 = 1;
                const f = switch (n) { 1 => three, 2 => four, else => unreachable };
                const p: F = &f;
                return p() * 10 + f();
            }

            """, 33),
        ("fn_notes_if_with_unreachable_branch", Head + """
            pub fn main() u8 {
                var n: u8 = 1;
                _ = &n;
                const f = if (n == 1) four else unreachable;
                const p: F = &f;
                return p() * 10 + f();
            }

            """, 44),
        ("fn_calls_statement_argument_after_side_effect", """
            const G = *const fn (u8) u8;
            fn plain(n: u8) u8 { return n; }
            fn next() u8 { return 1; }
            fn run() u8 { const a = [1]G{&plain}; return next() + a[0](blk: { var k: u8 = 1; k += 1; break :blk k; }); }
            pub fn main() u8 { return run(); }
            """, 3),
    ];
}
