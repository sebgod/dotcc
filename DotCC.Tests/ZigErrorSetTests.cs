#nullable enable

using System;
using System.IO;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// An error set is known by its members wherever dotcc has it as a type, a set made with <c>||</c> included, so that a
/// returned <c>error.Z</c> and an <c>E.Z</c> outside it are refused (GH #485, #139), and a set that dotcc cannot resolve
/// refuses nothing. The end-to-end side is <c>ZigErrorSetRunTests</c>.
/// </summary>
[Collection("ZigFrontend")]
public sealed class ZigErrorSetTests
{
    private const string Sets = "const A = error{X};\nconst B = error{Y};\n";

    private const string Main = "pub fn main() u8 { _ = &g; return 0; }\n";

    /// <summary>Emit <paramref name="source"/> as <c>main.zig</c>, with the files it imports beside it.</summary>
    private static string Emit(string source, params (string Name, string Source)[] imports)
    {
        var dir = Directory.CreateTempSubdirectory("dotcc-zigset-").FullName;
        try
        {
            foreach (var (name, text) in imports) { File.WriteAllText(Path.Combine(dir, name), text); }
            var main = Path.Combine(dir, "main.zig");
            File.WriteAllText(main, source);
            return Compiler.EmitCSharp(new[] { main });
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string Refusal(string source, params (string Name, string Source)[] imports)
        => Should.Throw<CompileException>(() => Emit(source, imports)).Message;

    private const string Union = "const E = error{ X, Y };\nconst A = error{X};\n";

    private const string Joined = Sets + "const E = A || B;\n";

    private const string NotHandled = "switch must handle all possibilities";

    [Theory]
    // The programs of the issue's comment that zig refuses, one of each kind of place.
    [InlineData(Union + "pub fn main() u8 { const e: E!u8 = error.Z; return e catch 1; }\n", "expected type 'error{X,Y}!u8', found 'error{Z}'")]
    [InlineData(Union + "fn f(e: E) u8 { return if (e == error.X) 1 else 2; }\npub fn main() u8 { return f(error.Z); }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Union + "fn g(k: u8) E!u8 { if (k == 0) return error.Y; return k; }\npub fn main() u8 { return g(1) catch |e| switch (e) { error.X => 10 }; }\n", NotHandled)]
    [InlineData(Union + "fn g() E!void { return error.Y; }\nfn h() A!void { return g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n", "expected type 'error{X}!void', found 'error{X,Y}!void'")]
    [InlineData(Union + "fn g() E!void { return error.Y; }\nfn h() A!void { try g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n", "expected type 'error{X}!void', found 'error{X,Y}'")]
    [InlineData(Union + "pub fn main() u8 { var e: E = error.X; e = error.Z; return if (e == error.X) 1 else 2; }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Union + "pub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { error.X => 10, error.Y => 11, error.Z => 12 }; }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Union + "const S = struct { e: E };\npub fn main() u8 { const s = S{ .e = error.Z }; return if (s.e == error.X) 1 else 2; }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Union + "pub fn main() u8 { const e: anyerror = error.Q; const f: E = e; return if (f == error.X) 1 else 2; }\n", "expected type 'error{X,Y}', found 'anyerror'")]
    [InlineData(Joined + "fn g() E!void { return error.Z; }\n" + Main, "expected type 'error{X,Y}!void', found 'error{Z}'")]
    [InlineData(Joined + "pub fn main() u8 { const e: E = error.Z; return if (e == error.X) 1 else 2; }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Joined + "pub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { error.X => 1 }; }\n", NotHandled)]
    [InlineData(Sets + "const E = A || error{Y};\nfn g() E!void { return error.Y; }\nfn h() A!void { return g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n", "expected type 'error{X}!void', found 'error{X,Y}!void'")]
    // The same rule at the other places.
    [InlineData(Union + "pub fn main() u8 { const a: A = E.X; return if (a == error.X) 1 else 0; }\n", "expected type 'error{X}', found 'error{X,Y}'")]
    [InlineData(Union + "fn f() A!u8 { return E.X; }\npub fn main() u8 { return f() catch 3; }\n", "found 'error{X,Y}'")]
    [InlineData(Union + "pub fn main() u8 { var e: E = error.X; _ = &e; const a: A = e; return if (a == error.X) 1 else 0; }\n", "expected type 'error{X}', found 'error{X,Y}'")]
    [InlineData("pub fn main() u8 { var e = error.X; e = error.Y; return 0; }\n", "expected type 'error{X}', found 'error{Y}'")]
    [InlineData(Union + "const g: E = error.Z;\npub fn main() u8 { return if (g == error.X) 1 else 0; }\n", "expected type 'error{X,Y}', found 'error{Z}'")]
    [InlineData(Union + "pub fn main() u8 { var a = [_]E{ error.X, error.Z }; _ = &a; return 0; }\n", "found 'error{Z}'")]
    [InlineData(Union + "pub fn main() u8 { var a: [2]E = .{ error.X, error.Y }; a[1] = error.Z; return 0; }\n", "found 'error{Z}'")]
    [InlineData(Union + "const S = struct { e: E };\npub fn main() u8 { var s = S{ .e = error.X }; s.e = error.Z; return 0; }\n", "found 'error{Z}'")]
    [InlineData(Union + "fn f() E { return error.Z; }\npub fn main() u8 { return if (f() == error.X) 1 else 0; }\n", "found 'error{Z}'")]
    [InlineData(Union + "const S = struct { fn f(e: A) void { _ = e; } };\npub fn main() u8 { var e: E = error.X; _ = &e; S.f(e); return 0; }\n", "found 'error{X,Y}'")]
    [InlineData(Union + "fn g() anyerror!void {}\nfn h() A!void { try g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n", "expected type 'error{X}!void', found 'anyerror'")]
    [InlineData(Union + "fn g() E!void { return error.Y; }\nfn h() A!void { errdefer {} try g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n", "found 'error{X,Y}'")]
    [InlineData(Union + "fn g() E!u8 { return 7; }\npub fn main() u8 { const p: *const fn () A!u8 = &g; return p() catch 1; }\n", "expected type")]
    [InlineData(Union + "pub fn main() u8 { var a = [_]A{error.X}; const s: []E = &a; return if (s[0] == error.X) 1 else 0; }\n", "expected type")]
    [InlineData(Union + "fn g() E!u8 { return 7; }\npub fn main() u8 { const u: A!u8 = g(); return u catch 1; }\n", "expected type 'error{X}!u8', found 'error{X,Y}!u8'")]
    [InlineData(Union + "pub fn main() u8 { var a: ?E = error.X; _ = &a; const s: ?A = a; return if (s == null) 1 else 0; }\n", "expected type")]
    // A switch over an error, and over anyerror.
    [InlineData(Union + "pub fn main() u8 { const e: E = error.X; return switch (e) { error.X => 1 }; }\n", NotHandled)]
    [InlineData(Union + "pub fn main() u8 { var e: E = error.X; _ = &e; var r: u8 = 0; switch (e) { error.X => r = 1 } return r; }\n", NotHandled)]
    [InlineData("pub fn main() u8 { var e: anyerror = error.X; _ = &e; return switch (e) { error.X => 1 }; }\n", "else prong required when switching on type 'anyerror'")]
    [InlineData("const A = error{ X, Z };\npub fn main() u8 { var e: A = error.X; _ = &e; return switch (e) { error.Y => 4, else => 5 }; }\n", "expected type 'error{X,Z}', found 'error{Y}'")]
    [InlineData(Union + "pub fn main() u8 { var e: A = error.X; _ = &e; return switch (e) { E.X => 4 }; }\n", "expected type 'error{X}', found 'error{X,Y}'")]
    // A switch without prongs handles no error.
    [InlineData(Union + "fn g() E!u8 { return error.X; }\npub fn main() u8 { return g() catch |e| switch (e) {}; }\n", NotHandled)]
    [InlineData("fn g() anyerror!u8 { return error.X; }\npub fn main() u8 { return g() catch |e| switch (e) {}; }\n", "else prong required when switching on type 'anyerror'")]
    [InlineData(Union + "fn g() E!u8 { return error.X; }\npub fn main() u8 { const v: u8 = if (g()) |x| x else |e| switch (e) {}; return v; }\n", NotHandled)]
    // A prong may name its error through a constant.
    [InlineData(Union + "const ex = error.X;\npub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { ex => 1 }; }\n", NotHandled)]
    [InlineData(Union + "const ex: E = error.X;\npub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { ex => 1 }; }\n", NotHandled)]
    [InlineData(Union + "pub fn main() u8 { const ex: E = error.X; var e: E = error.X; _ = &e; return switch (e) { ex => 1 }; }\n", NotHandled)]
    [InlineData(Union + "const ex = error.X;\nfn g() E!u8 { return error.Y; }\nfn h() error{P}!u8 { return g() catch |e| switch (e) { ex => 1, else => |o| return o }; }\n"
        + "pub fn main() u8 { return h() catch 9; }\n", "expected type 'error{P}!u8', found 'error{Y}'")]
    // An error that two prongs list, or one prong twice.
    [InlineData(Union + "pub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { error.X => 1, error.X => 3, error.Y => 2 }; }\n", "duplicate switch value")]
    [InlineData("pub fn main() u8 { var e: anyerror = error.X; _ = &e; return switch (e) { error.X => 1, error.X => 3, else => 2 }; }\n", "duplicate switch value")]
    [InlineData(Union + "const ex = error.X;\npub fn main() u8 { var e: E = error.X; _ = &e; return switch (e) { error.X, ex => 1, else => 2 }; }\n", "duplicate switch value")]
    // zig does not narrow the switched value: the outer capture still has the whole set, whatever the prong.
    [InlineData("const E = error{ X, Y, Z };\nconst S = error{ Y, Z };\nfn g() E!u8 { return error.Y; }\n"
        + "fn h() S!u8 { return g() catch |e| switch (e) { error.X => 10, else => return e }; }\npub fn main() u8 { return h() catch 1; }\n",
        "expected type 'error{Y,Z}!u8', found 'error{X,Y,Z}'")]
    public void An_error_outside_the_set_of_its_place_is_refused(string source, string message)
        => Refusal(source).ShouldContain(message);

    [Theory]
    [InlineData(Union + "fn g() E!void { return error.Y; }\ntest { try g(); }\npub fn main() u8 { return 0; }\n")]
    [InlineData(Union + "fn g() E!void { return error.Y; }\nfn h() !void { try g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n")]
    [InlineData("const std = @import(\"std\");\ntest { try std.testing.expectError(error.Z, @as(error{Z}!u8, error.Z)); }\npub fn main() u8 { return 0; }\n")]
    // A switch without prongs, over a set without errors and over one that is not known.
    [InlineData("fn g() error{}!u8 { return 7; }\npub fn main() u8 { return g() catch |e| switch (e) {}; }\n")]
    [InlineData("fn g() !u8 { return 7; }\npub fn main() u8 { return g() catch |e| switch (e) {}; }\n")]
    // The errors of an inferred set are not worked out, so nothing is refused for it.
    [InlineData(Union + "fn g() !void { return error.Y; }\nfn h() A!void { try g(); }\npub fn main() u8 { h() catch return 1; return 0; }\n")]
    public void A_place_or_a_set_that_is_not_known_refuses_nothing(string source)
        => Should.NotThrow(() => Emit(source));

    [Fact]
    public void A_switch_over_an_imported_set_is_checked()
        => Refusal("const sets = @import(\"sets.zig\");\npub fn main() u8 { var e: sets.E = error.X; _ = &e; return switch (e) { error.X => 1 }; }\n",
                ("sets.zig", "pub const E = error{X} || error{Y};\n"))
            .ShouldContain(NotHandled);

    [Theory]
    [InlineData("const E = A || B;\n")]
    [InlineData("const E = (A || B);\n")]
    [InlineData("const E = B || A;\n")]
    [InlineData("const F = A || B;\nconst E = F;\n")]
    [InlineData("const E = F;\nconst F = A || B;\n")]
    [InlineData("const E = A || error{Y};\n")]
    [InlineData("const F = A || B;\nconst E = F || A;\n")]
    [InlineData("const S = struct { const E = A || B; };\nconst E = S.E;\n")]
    public void A_returned_error_outside_a_merged_set_is_refused(string declarations)
    {
        var message = Refusal(Sets + declarations + "fn g() E!void { return error.Z; }\n" + Main);
        message.ShouldContain("found 'error{Z}'");
        message.ShouldContain("expected type 'error{");
        message.ShouldContain("}!void'");
    }

    [Fact]
    public void The_refusal_is_worded_as_zig_words_it()
        => Refusal(Sets + "const E = A || B;\nfn g() E!void { return error.Z; }\n" + Main)
            .ShouldContain("expected type 'error{X,Y}!void', found 'error{Z}'");

    [Fact]
    public void Operands_declared_after_the_merge_count()
        => Refusal("const E = A || B;\nfn g() E!void { return error.Z; }\n" + Sets + Main)
            .ShouldContain("expected type 'error{X,Y}!void', found 'error{Z}'");

    [Theory]
    [InlineData("fn g() (error{X} || error{Y})!void { return error.Z; }\n")]
    [InlineData("fn g() (A || B)!void { return error.Z; }\n")]
    [InlineData("const R = (A || B)!void;\nfn g() R { return error.Z; }\n")]
    [InlineData("const S = struct { const E = A || B; fn g() E!void { return error.Z; } };\nfn g() void { _ = &S.g; }\n")]
    [InlineData("const S = struct { const E = A || B; };\nfn g() S.E!void { return error.Z; }\n")]
    public void A_set_written_in_place_or_in_a_container_is_known(string functions)
        => Refusal(Sets + functions + Main).ShouldContain("found 'error{Z}'");

    [Theory]
    [InlineData("const E = A || B;\nfn g() u8 { const e = E.Z; return if (e == error.X) 1 else 0; }\n", "E")]
    [InlineData("const E = F;\nconst F = A || B;\nfn g() u8 { const e = E.Z; return if (e == error.X) 1 else 0; }\n", "E")]
    [InlineData("const E = A || B;\nfn g() E!void { return E.Z; }\n", "E")]
    [InlineData("const S = struct { const E = A || B; };\nfn g() u8 { const e = S.E.Z; return if (e == error.X) 1 else 0; }\n", "S.E")]
    public void A_member_outside_a_merged_set_is_refused(string functions, string spelled)
        => Refusal(Sets + functions + Main).ShouldContain($"error 'Z' is not a member of error set '{spelled}' (error{{X,Y}})");

    [Theory]
    [InlineData("const sets = @import(\"sets.zig\");\nconst E = sets.A || sets.B;\n")]
    [InlineData("const sets = @import(\"sets.zig\");\nconst E = sets.E;\n")]
    [InlineData("const E = @import(\"sets.zig\").E;\n")]
    [InlineData("const sets = @import(\"sets.zig\");\nconst E = sets.S.E;\n")]
    public void A_set_from_an_imported_file_is_known(string declarations)
    {
        var sets = ("sets.zig", "pub const A = error{X};\npub const B = error{Y};\npub const E = A || B;\npub const S = struct { pub const E = A || B; };\n");
        Refusal(declarations + "fn g() E!void { return error.Z; }\n" + Main, sets)
            .ShouldContain("expected type 'error{X,Y}!void', found 'error{Z}'");
    }

    [Fact]
    public void A_member_of_an_imported_set_is_checked()
        => Refusal("const sets = @import(\"sets.zig\");\nfn g() u8 { const e = sets.E.Z; return if (e == error.X) 1 else 0; }\n" + Main,
                ("sets.zig", "pub const E = error{X} || error{Y};\n"))
            .ShouldContain("error 'Z' is not a member of error set 'sets.E' (error{X,Y})");

    [Fact]
    public void A_function_of_an_imported_file_is_checked_against_its_set()
        => Refusal("const lib = @import(\"lib.zig\");\npub fn main() u8 { lib.g() catch return 1; return 0; }\n",
                ("lib.zig", "const sets = @import(\"sets.zig\");\nconst E = sets.A || error{Y};\npub fn g() E!void { return error.Z; }\n"),
                ("sets.zig", "pub const A = error{X};\n"))
            .ShouldContain("expected type 'error{X,Y}!void', found 'error{Z}'");

    [Theory]
    [InlineData("const E = A || B;\nfn g() E!void { return error.Y; }\n")]
    [InlineData("const E = A || anyerror;\nfn g() E!void { return error.Q; }\n")]
    [InlineData("const E = anyerror;\nfn g() E!void { return error.Q; }\n")]
    [InlineData("fn g() anyerror!void { return error.Q; }\n")]
    [InlineData("fn g() !void { return error.Q; }\n")]
    [InlineData("const E = A || anyerror;\nfn g() u8 { const e = E.Q; return if (e == error.X) 1 else 0; }\n")]
    // A set that dotcc does not resolve is not known, and so is a merge with one.
    [InlineData("const std = @import(\"std\");\nconst E = std.mem.Allocator.Error || A;\nfn g() E!void { return error.Q; }\n")]
    [InlineData("fn F(comptime T: type) type { return error{Q}; }\nconst E = F(u8) || A;\nfn g() E!void { return error.Q; }\n")]
    // A set that names itself does not run away.
    [InlineData("const E = F || A;\nconst F = E || B;\nfn g() E!void { return error.Q; }\n")]
    public void An_error_that_may_be_in_the_set_is_not_refused(string functions)
        => Should.NotThrow(() => Emit(Sets + functions + Main));

    [Fact]
    public void A_merge_of_a_set_with_its_own_members_holds_each_once()
        => Refusal(Sets + "const E = A || A || B;\nfn g() E!void { return error.Z; }\n" + Main)
            .ShouldContain("'error{X,Y}!void'");

    [Fact]
    public void Two_errors_meet_at_the_set_of_both()
        => Refusal("fn g(c: bool) u8 { const e = if (c) error.X else error.Y; return e; }\n" + Main)
            .ShouldContain("found 'error{X,Y}'");

    [Fact]
    public void A_captured_error_has_the_set_of_the_union()
        => Refusal(Sets + "const E = A || B;\nfn h() E!void {}\nfn g() u8 { h() catch |e| return e; return 0; }\n" + Main)
            .ShouldContain("found 'error{X,Y}'");

    [Fact]
    public void Two_sets_get_two_instances_of_a_generic()
    {
        var cs = Emit("fn code(e: anytype) u8 { return if (e == error.X) 1 else 2; }\n"
            + "pub fn main() u8 { return code(error.X) + code(error.Y); }\n");
        cs.ShouldContain("code__errors1_X");
        cs.ShouldContain("code__errors1_Y");
    }

    [Fact]
    public void Two_sets_with_the_same_members_are_one_type()
    {
        var a = new CType.ErrorSetType { Set = CType.ErrorMembers.Of(["X", "Y"]) };
        var b = new CType.ErrorSetType { Set = CType.ErrorMembers.Of(["Y", "X"]) };
        a.ShouldBe(b);
        a.GetHashCode().ShouldBe(b.GetHashCode());
        a.ShouldNotBe(new CType.ErrorSetType { Set = CType.ErrorMembers.Of(["X"]) });
        a.ShouldNotBe(CType.ErrorSet);
        a.SameLayout(CType.ErrorSet).ShouldBeTrue();
    }
}
