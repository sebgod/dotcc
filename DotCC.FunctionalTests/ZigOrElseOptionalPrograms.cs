#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace DotCC.FunctionalTests;

/// <summary>Zig programs over the optionals <c>orelse</c> takes besides a plain value or data pointer (GH #480): a chain,
/// whose first <c>orelse</c> is itself an optional, and an optional function pointer. Each returns 42 under zig: run by
/// <see cref="ZigOptionalRunTests"/> and compared with zig by the <c>orelse_optional_*</c> rows of
/// <see cref="ZigOracleTests"/>.</summary>
public static class ZigOrElseOptionalPrograms
{
    /// <summary>The programs as (name, source).</summary>
    public static readonly (string Name, string Source)[] Programs =
    [
        ("orelse_optional_chain", """
            var calls: u8 = 0;
            fn o(x: u8) ?u8 {
                calls += 1;
                if (x == 0) return null;
                return x;
            }
            fn pick(x: u8, y: u8) ?u8 {
                return o(x) orelse o(y);
            }
            pub fn main() u8 {
                const a = o(0) orelse o(3);
                const b: ?u8 = o(4) orelse o(5);
                const c = o(0) orelse o(0);
                const d = pick(0, 6);
                const e = pick(0, 0);
                const n = o(0) orelse null;
                var r: u8 = calls;
                if (a) |v| r += v;
                if (b) |v| r += v;
                if (c == null) r += 1;
                if (d) |v| r += v;
                if (e == null) r += 1;
                if (n == null) r += 1;
                return r + 16;
            }
            """),
        ("orelse_optional_chain_ends", """
            var calls: u8 = 0;
            fn o(x: u8) ?u8 {
                calls += 1;
                if (x == 0) return null;
                return x;
            }
            fn last(x: u8) u8 {
                const v = o(0) orelse o(x) orelse return 9;
                return v;
            }
            pub fn main() u8 {
                const a = o(0) orelse o(0) orelse 4;
                const b = o(0) orelse o(5) orelse unreachable;
                const c = last(6);
                const d = last(0);
                var k: u8 = 0;
                _ = &k;
                const e = o(k) orelse o(o(7) orelse return 1);
                return a + b + c + d + (e orelse 0) + calls;
            }
            """),
        ("orelse_optional_chain_slice", """
            var calls: u8 = 0;
            fn q(x: u8) ?[]const u8 {
                calls += 1;
                if (x == 0) return null;
                if (x == 1) return "ab";
                return "abcde";
            }
            fn last(x: u8) u8 {
                const s = q(0) orelse q(x) orelse return 9;
                return @intCast(s.len);
            }
            pub fn main() u8 {
                const a = q(0) orelse q(1) orelse unreachable;
                const b = q(0) orelse q(0) orelse "abcd";
                const c = q(0) orelse q(2);
                var r: u8 = @intCast(a.len + b.len);
                if (c) |s| r += @intCast(s.len);
                r += last(1) + last(0);
                return r + calls + 10;
            }
            """),
        ("orelse_optional_fn_ptr", """
            var calls: u8 = 0;
            fn g() u8 {
                return 5;
            }
            fn h() u8 {
                return 2;
            }
            fn f(x: u8) ?*const fn () u8 {
                calls += 1;
                if (x == 0) return null;
                return &g;
            }
            fn last(x: u8) u8 {
                const k = f(x) orelse return 9;
                return k();
            }
            pub fn main() u8 {
                const a = f(1) orelse unreachable;
                const b = f(0) orelse &h;
                const c = f(0) orelse f(1) orelse unreachable;
                const r = a() + b() + c() + last(1) + last(0);
                return r + calls + 10;
            }
            """),
        ("orelse_optional_fn_ptr_capture", """
            var calls: u8 = 0;
            fn g() u8 {
                return 5;
            }
            fn f(x: u8) ?*const fn () u8 {
                calls += 1;
                if (x == 0) return null;
                return &g;
            }
            pub fn main() u8 {
                var r: u8 = 0;
                if (f(1)) |k| r += k() else r += 100;
                if (f(0)) |k| r += k() else r += 1;
                const a = if (f(1)) |k| k() else 0;
                const b = if (f(0)) |k| k() else 2;
                var n: u8 = 3;
                while (f(n)) |k| {
                    r += k();
                    n -= 1;
                }
                return r + a + b + calls + 6;
            }
            """),
        ("orelse_optional_chain_const_slice", """
            fn m(b: []u8, x: u8) ?[]u8 {
                return if (x == 0) null else b;
            }
            fn q(x: u8) ?[]const u8 {
                if (x == 0) return null;
                return "wxyz";
            }
            pub fn main() u8 {
                var b = [_]u8{ 1, 2, 3 };
                var k: u8 = 1;
                _ = &k;
                const s = m(&b, 0) orelse q(1);
                const t = m(&b, 0) orelse q(1) orelse unreachable;
                const u = m(&b, 1) orelse q(1);
                const v = q(0) orelse m(&b, 1);
                const w = if (k == 1) m(&b, 1) else q(1);
                var r: u8 = 0;
                if (s) |x| r += @intCast(x.len);
                r += @intCast(t.len);
                if (u) |x| r += @intCast(x.len);
                if (v) |x| r += @intCast(x.len);
                if (w) |x| r += @intCast(x.len);
                return r + 25;
            }
            """),
    ];

    /// <summary><see cref="Programs"/> as theory rows.</summary>
    public static IEnumerable<object[]> All => Programs.Select(p => new object[] { p.Name, p.Source });
}
