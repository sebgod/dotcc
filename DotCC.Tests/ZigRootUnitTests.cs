#nullable enable

using System;
using System.IO;
using System.Linq;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>GH #363: several root <c>.zig</c> files in one build. A declaration that is not <c>export</c> is its own file's
/// in zig, and every unit of the emitted program shares one class. The oracle rows
/// (<c>ZigOracleTests.Dotcc_matches_zig_two_roots</c>) check the same programs against real zig.</summary>
public class ZigRootUnitTests
{
    /// <summary>Run <paramref name="body"/> over the root files (name and source), written to one directory. A name
    /// with a leading <c>+</c> is a module they import.</summary>
    private static T WithFiles<T>(Func<string[], T> body, params (string Name, string Source)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dotcc-zigroots-{Guid.NewGuid():N}");
        try
        {
            foreach (var (name, source) in files)
            {
                var path = Path.Combine(dir, name.TrimStart('+'));
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? dir);
                File.WriteAllText(path, source);
            }
            return body(files.Where(f => f.Name[0] != '+').Select(f => Path.Combine(dir, f.Name)).ToArray());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string Emit(params (string Name, string Source)[] files) => WithFiles(paths => Compiler.EmitCSharp(paths), files);

    [Fact]
    public void Private_names_of_two_roots_are_their_own()
    {
        var cs = Emit(
            ("a.zig", """
                extern fn other() u8;
                const table = [_]u8{ 1, 2 };
                var count: u8 = 1;
                fn helper() u8 { count += 1; return table[0] + count; }
                pub fn main() u8 { return helper() + other(); }
                """),
            ("b.zig", """
                const table = [_]u8{ 7, 8, 9 };
                var count: u8 = 10;
                fn helper() u8 { count += 1; return table[2] + count; }
                export fn other() u8 { return helper(); }
                """));
        // The first root's names are as spelled, a later one's its file's; an `export` is the program's.
        cs.ShouldContain("byte helper()");
        cs.ShouldContain("byte b__helper()");
        cs.ShouldContain("byte other()");
        cs.ShouldContain("return b__helper();");
        cs.ShouldContain("b__table[2] + b__count");
        cs.ShouldContain("return (byte)(helper() + other());");
    }

    [Fact]
    public void A_private_function_does_not_answer_another_units_extern()
    {
        // The call was bound to the other file's private `abs`, silently: 10 where zig returns 25.
        var cs = Emit(
            ("a.zig", """
                extern fn other() u8;
                extern fn abs(x: c_int) c_int;
                pub fn main() u8 { return @intCast(abs(-5) + other()); }
                """),
            ("b.zig", """
                fn abs(x: c_int) c_int { return x * 2; }
                export fn other() u8 { return @intCast(abs(10)); }
                """));
        cs.ShouldContain("int b__abs(int x)");
        cs.ShouldContain("abs(-5) + other()");
        cs.ShouldNotContain("internal static int abs(");
    }

    [Fact]
    public void The_first_root_gives_way_to_an_export()
    {
        var cs = Emit(
            ("a.zig", """
                extern fn other() u8;
                fn helper() u8 { return 1; }
                pub fn main() u8 { return helper() + other(); }
                """),
            ("b.zig", """
                export fn helper() u8 { return 5; }
                export fn other() u8 { return helper(); }
                """));
        cs.ShouldContain("return (byte)(a__helper() + other());");
        cs.ShouldContain("return helper();");
    }

    [Fact]
    public void Containers_of_two_roots_are_two_types()
    {
        var cs = Emit(
            ("a.zig", """
                extern fn other() u8;
                const P = struct { x: u8, fn get(p: P) u8 { return p.x; } };
                fn Box(comptime T: type) type { return struct { v: T }; }
                fn f() u8 { const Q = struct { k: u8 }; const q = Q{ .k = 3 }; return q.k; }
                const H = struct { a: struct { v: u8 } };
                pub fn main() u8 { const p = P{ .x = 4 }; const b = Box(u8){ .v = 3 }; const h = H{ .a = .{ .v = 1 } }; return p.get() + b.v + h.a.v + f() + other(); }
                """),
            ("b.zig", """
                const P = struct { y: u16, fn get(p: P) u8 { return @intCast(p.y); } };
                fn Box(comptime T: type) type { return struct { pad: u16 = 1, v: T }; }
                fn f() u8 { const Q = struct { j: u16, k: u8 }; const q = Q{ .j = 1, .k = 30 }; return q.k; }
                const G = struct { a: struct { w: u16, v: u8 } };
                export fn other() u8 { const p = P{ .y = 4 }; const b = Box(u8){ .v = 3 }; const h = G{ .a = .{ .w = 1, .v = 1 } }; return p.get() + b.v + h.a.v + f(); }
                """));
        foreach (var type in new[] { "P", "b__P", "Box__u8", "b__Box__u8", "f__Q", "b__f__Q" })
        {
            cs.ShouldContain($"struct {type}\n", customMessage: type);
        }
        cs.ShouldContain("b__P_get(b__P p)");
    }

    [Fact]
    public void Plain_data_both_roots_declare_alike_is_one_type()
    {
        // How two files spell the struct an `extern fn` passes between them.
        const string shared = """
            const n = 2;
            const Pt = extern struct { x: i32, y: [n]i32 };
            const Px = extern struct { at: Pt, c: Color };
            const Color = enum(c_int) { red, green };
            """;
        var cs = Emit(
            ("a.zig", shared + "\nconst Own = extern struct { m: M };\nconst M = u8;\nextern fn paint(p: *Px) Pt;\n"
                + "pub fn main() u8 { var p = Px{ .c = .red, .at = .{ .x = 1, .y = .{ 2, 3 } } }; const r = paint(&p); const o = Own{ .m = 1 }; return @intCast(r.x + o.m); }\n"),
            ("b.zig", shared + "\nconst Own = extern struct { m: M };\nconst M = u16;\n"
                + "export fn paint(p: *Px) Pt { p.c = .green; const o = Own{ .m = 1 }; return .{ .x = p.at.x + o.m, .y = .{ 0, 0 } }; }\n"));
        cs.ShouldContain("Pt paint(Px* p)");
        cs.ShouldNotContain("b__Px");
        cs.ShouldNotContain("b__Pt");
        cs.ShouldNotContain("b__Color");
        // `Own` is spelled alike too, but its `M` is another type in each file.
        cs.ShouldContain("struct b__Own\n");
    }

    [Fact]
    public void Two_roots_import_modules_of_their_own_or_share_one()
    {
        var cs = Emit(
            ("a.zig", """
                const util = @import("util.zig");
                const both = @import("both.zig");
                extern fn other() u8;
                pub fn main() u8 { const p = util.P{ .x = 4 }; const b = both.B{ .v = 1 }; return p.x + b.get() + other(); }
                """),
            ("sub/b.zig", """
                const util = @import("util.zig");
                const both = @import("../both.zig");
                export fn other() u8 { const p = util.P{ .x = 40, .y = 5 }; const b = both.B{ .v = 1 }; return p.x + p.y + b.get(); }
                """),
            ("+util.zig", "pub const P = struct { x: u8 };\n"),
            ("+both.zig", "pub const B = struct { v: u8, pub fn get(b: B) u8 { return b.v; } };\n"),
            ("+sub/util.zig", "pub const P = struct { x: u8, y: u8 };\n"));
        cs.ShouldContain("struct util__P\n");
        cs.ShouldContain("struct util_2__P\n");
        cs.Split("struct both__B\n").Length.ShouldBe(2);
    }

    [Fact]
    public void A_type_declared_in_a_function_is_its_files_own()
    {
        // `f__P` in every file, and the build stopped at the second.
        const string call = "pub fn f() u8 { const P = struct { x: u8 }; const p = P{ .x = 1 }; return p.x; }\n";
        var cs = Emit(
            ("a.zig", "const one = @import(\"one.zig\");\nconst two = @import(\"two.zig\");\n"
                + "fn f() u8 { const P = struct { z: u8, w: u8 }; const p = P{ .z = 1, .w = 1 }; return p.z + p.w; }\n"
                + "pub fn main() u8 { return one.f() + two.f() + f(); }\n"),
            ("+one.zig", call),
            ("+two.zig", call.Replace("x: u8", "y: u16 = 3, x: u8")));
        foreach (var type in new[] { "f__P", "one__f__P", "two__f__P" }) { cs.ShouldContain($"struct {type}\n", customMessage: type); }
    }

    [Fact]
    public void C_code_still_calls_a_later_roots_pub_function_by_its_name()
    {
        var cs = Emit(
            ("m.c", "int first(void); int third(void); static int helper(void) { return 1; } int main(void) { return helper() + first() + third(); }\n"),
            ("a.zig", "fn helper() c_int { return 2; }\nexport fn first() c_int { return helper(); }\n"),
            ("b.zig", "fn helper() c_int { return 3; }\npub fn third() c_int { return helper(); }\n"));
        cs.ShouldContain("return a__helper();");
        cs.ShouldContain("int third()");
        cs.ShouldContain("return b__helper();");
    }

    [Fact]
    public void An_object_keeps_what_only_its_file_can_name_to_itself()
    {
        // Linked together, two objects' private `helper` was a "multiple definition" error.
        var fragment = WithFiles(paths => Compiler.EmitObject(paths[0]),
            ("b.zig", """
                fn helper() u8 { return 2; }
                export fn other() u8 { return helper(); }
                """));
        fragment.ShouldContain("return helper__b_");
        fragment.ShouldContain("byte other()");
    }
}
