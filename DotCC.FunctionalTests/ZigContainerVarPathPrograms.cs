#nullable enable

namespace DotCC.FunctionalTests;

/// <summary>The zig programs of GH #453: a container's <c>var</c> is found through any path that names its container.
/// Each names the exit code zig gives it. Run by <see cref="ZigContainerVarPathRunTests"/> and compared with zig by
/// <see cref="ZigOracleTests"/>.</summary>
public static class ZigContainerVarPathPrograms
{
    /// <summary>The programs, as (name, source, exit).</summary>
    public static readonly (string Name, string Source, int Exit)[] Programs =
    [
        ("container_var_path_compound_store", """
            const C = struct { const Inner = struct { var s: u32 = 4; }; };
            pub fn main() u8 { C.Inner.s += 1; return @intCast(C.Inner.s); }
            """, 5),
        ("container_var_path_address", """
            const C = struct { const Inner = struct { var s: u32 = 4; }; };
            pub fn main() u8 { const p = &C.Inner.s; p.* += 1; C.Inner.s *= 2; return @intCast(p.*); }
            """, 10),
        ("container_var_path_three_levels", """
            const C = struct { const D = struct { const E = struct { var s: u8 = 4; const k: u8 = 3; }; }; };
            pub fn main() u8 { C.D.E.s = C.D.E.k + 1; return C.D.E.s; }
            """, 4),
        ("container_var_path_alias", """
            const C = struct { const Inner = struct { var s: u32 = 4; fn bump() void { s += 1; } }; const I = Inner; };
            pub fn main() u8 { C.Inner.bump(); C.I.s += 1; return @intCast(C.Inner.s); }
            """, 6),
        ("container_var_path_element_and_field", """
            const C = struct { const Inner = struct { var a = [3]u8{ 1, 2, 3 }; const P = struct { x: u8 }; var p = P{ .x = 5 }; }; };
            pub fn main() u8 { C.Inner.a[1] = 7; C.Inner.p.x += 1; return C.Inner.a[1] * 10 + C.Inner.p.x; }
            """, 76),
        ("container_var_path_generic_nested", """
            fn G(comptime T: type) type { return struct { const Inner = struct { var s: T = 4; }; }; }
            pub fn main() u8 { G(u8).Inner.s += 1; G(u16).Inner.s += 3; return G(u8).Inner.s * 10 + @as(u8, @intCast(G(u16).Inner.s)); }
            """, 57),
        // The sibling spellings in one file: a var of a container nested in an enum, a generic's own var, its nested
        // container's, and a pointer to another instance's.
        ("container_var_path_sibling_spellings", """
            const C = struct {
                const E = enum {
                    a,
                    b,
                    const In = struct { var n: u8 = 5; };
                };
            };
            fn G(comptime T: type) type {
                return struct {
                    var s: T = 1;
                    const Inner = struct { var s: T = 4; };
                };
            }
            pub fn main() u8 {
                C.E.In.n += 1;
                G(u8).s += 1;
                G(u8).Inner.s += 1;
                const p = &G(u16).s;
                p.* += 7;
                return C.E.In.n * 10 + G(u8).s + G(u8).Inner.s + @as(u8, @intCast(G(u16).s));
            }
            """, 75),
        // A function of a container named as a value through a path (the same resolved base).
        ("container_var_path_function_value", """
            const C = struct { const Inner = struct { var s: u8 = 4; fn two() u8 { s += 2; return s; } }; const I = Inner; };
            fn G(comptime T: type) type { return struct { fn three() T { return 3; } }; }
            pub fn main() u8 {
                const f = &C.Inner.two;
                const g = &C.I.two;
                const h = &G(u8).three;
                _ = f();
                return g() * 10 + h();
            }
            """, 83),
        // An enum's body declares a var, a const and a function beside its members.
        ("container_var_path_enum_body", """
            const C = struct {
                const E = enum {
                    a,
                    b,
                    var c: u8 = 4;
                    const k: u8 = 3;
                    fn two() u8 { return 2; }
                };
            };
            const E = C.E;
            pub fn main() u8 {
                C.E.c += 1;
                E.c += 1;
                const f = &C.E.two;
                const g = &E.two;
                return C.E.c * 10 + E.k + f() + g() + @intFromEnum(C.E.b);
            }
            """, 68),
    ];

    /// <summary>The module <c>m.zig</c> of <see cref="TwoFileMain"/>.</summary>
    public const string TwoFileModule = """
        pub const C = struct {
            pub var s: u8 = 1;
            pub const Inner = struct {
                pub var s: u8 = 4;
                pub const k: u8 = 3;
                pub fn two() u8 { return 2; }
            };
            pub const I = Inner;
        };
        pub fn G(comptime T: type) type {
            return struct {
                pub var s: T = 1;
                pub const Inner = struct { pub var s: T = 4; };
            };
        }
        """;

    /// <summary>The root of the two-file program: the vars of another module's containers, through the module and
    /// through a local alias of the container.</summary>
    public const string TwoFileMain = """
        const m = @import("m.zig");
        const C = m.C;
        pub fn main() u8 {
            m.C.s += 1;
            C.s += 1;
            m.C.Inner.s += 1;
            C.Inner.s += 1;
            m.C.I.s += 1;
            m.G(u8).s += 1;
            m.G(u8).Inner.s += 2;
            const f = &m.C.Inner.two;
            return m.C.s * 10 + m.C.Inner.s + C.Inner.k + m.G(u8).s * 10 + m.G(u8).Inner.s + f();
        }
        """;

    /// <summary>What zig returns for <see cref="TwoFileMain"/>.</summary>
    public const int TwoFileExit = 68;

    /// <summary>The module <c>n.zig</c> that <see cref="ReexportModule"/> re-exports.</summary>
    public const string ReexportedModule = """
        pub const N = struct {
            pub var s: u8 = 9;
            pub const k: u8 = 2;
            pub fn two() u8 { return 2; }
            pub const In = struct { pub var s: u8 = 3; };
        };
        """;

    /// <summary>The module <c>m.zig</c> of <see cref="ReexportMain"/>: it only re-exports another.</summary>
    public const string ReexportModule = """
        pub const n = @import("n.zig");
        """;

    /// <summary>The root of the three-file program: a container's members behind a module re-export, read, written,
    /// addressed and called through the whole path.</summary>
    public const string ReexportMain = """
        const m = @import("m.zig");
        pub fn main() u8 {
            m.n.N.s += 1;
            m.n.N.In.s += 1;
            const p = &m.n.N.s;
            p.* += 1;
            const f = &m.n.N.two;
            return m.n.N.s * 10 + m.n.N.In.s + f() + m.n.N.k;
        }
        """;

    /// <summary>What zig returns for <see cref="ReexportMain"/>.</summary>
    public const int ReexportExit = 118;

    /// <summary>The module <c>n.zig</c> that <see cref="EnumModule"/> re-exports.</summary>
    public const string EnumReexportedModule = """
        pub const E = enum {
            p,
            q,
            pub var c: u8 = 5;
            pub const k: u8 = 2;
        };
        """;

    /// <summary>The module <c>m.zig</c> of <see cref="EnumMain"/>: an enum, one nested in a struct and a tagged union, each
    /// with a var in its body.</summary>
    public const string EnumModule = """
        pub const n = @import("n.zig");
        pub const E = enum {
            a,
            b,
            pub var c: u8 = 1;
            pub const k: u8 = 3;
            pub fn two() u8 { return 2; }
        };
        pub const S = struct {
            pub const In = enum {
                x,
                y,
                pub var c: u8 = 4;
            };
        };
        pub const U = union(enum) {
            i: u8,
            j: u8,
            pub var c: u8 = 7;
        };
        """;

    /// <summary>The root of the program over another module's enums: what an enum's body declares is found through the
    /// module path, and so are its members.</summary>
    public const string EnumMain = """
        const m = @import("m.zig");
        pub fn main() u8 {
            m.E.c += 1;
            m.S.In.c += 1;
            m.n.E.c += 1;
            m.U.c += 1;
            const p = &m.E.c;
            p.* += 1;
            const f = &m.E.two;
            const e: m.E = m.E.b;
            const tag: u8 = if (e == m.E.b) 10 else 0;
            return m.E.c * 10 + m.S.In.c + m.n.E.c + m.U.c + m.E.k + m.n.E.k + f() + tag + @intFromEnum(m.n.E.q);
        }
        """;

    /// <summary>What zig returns for <see cref="EnumMain"/>.</summary>
    public const int EnumExit = 67;
}
