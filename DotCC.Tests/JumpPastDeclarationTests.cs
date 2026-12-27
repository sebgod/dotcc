#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #471: in C a variable exists from the moment control enters its block, however
/// control gets to a use of it (C11 6.2.4p6). C# wants it definitely assigned there,
/// so the storage of one that a <c>goto</c> or a later <c>case</c> passes by goes ahead
/// of the jump, and its initializer stays where it stood. End-to-end in
/// <c>jump-past-declaration/</c> (gcc-matched).
/// </summary>
[Collection("JumpPastDeclaration")]
public sealed class JumpPastDeclarationTests
{
    private static string Emit(string source)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-jumpdecl-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    /// <summary>The emitted <c>f(int n)</c>, up to its closing brace.</summary>
    private static string Emitted(string function, string includes = "")
    {
        var emitted = Emit(includes + function + "\nint main(void) { return f(1); }\n");
        var start = emitted.IndexOf("int f(int n)", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = emitted.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return emitted.Substring(start, end - start);
    }

    /// <summary>Where <paramref name="text"/> first stands in <paramref name="method"/>.</summary>
    private static int At(string method, string text)
    {
        var at = method.IndexOf(text, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, $"no '{text}' in:\n{method}");
        return at;
    }

    [Fact]
    public void An_array_a_goto_passes_has_its_storage_ahead_and_is_filled_where_it_stood()
    {
        var method = Emitted("""
            static int f(int n) {
                if (n) goto done;
                int a[2] = { 6, 7 };
            done:
                a[1] = 2;
                return a[1];
            }
            """);
        At(method, "stackalloc int[2]").ShouldBeLessThan(At(method, "goto done;"));
        At(method, "goto done;").ShouldBeLessThan(At(method, "FillArray<int>(a, 2, [6, 7])"));
    }

    [Fact]
    public void Storage_goes_ahead_of_a_label_a_later_goto_jumps_back_to()
    {
        var method = Emitted("""
            static int f(int n) {
                int r = 0;
            again:;
                if (n++) goto done;
                int x = 7;
                r += 1;
            done:
                r += x;
                if (n < 2) goto again;
                return r;
            }
            """);
        At(method, "int x = default;").ShouldBeLessThan(At(method, "again:"));
        method.ShouldContain("x = 7;");
    }

    [Theory]
    [InlineData("int b[4];", "b[0]", "stackalloc int[4]")]
    [InlineData("int b = 3;", "b", "int b = default;")]
    public void A_variable_a_later_case_names_has_its_storage_ahead_of_the_switch(string decl, string use, string storage)
    {
        var method = Emitted($$"""
            static int f(int n) {
                switch (n) {
                case 1:; {{decl}} {{use}} = 1; return {{use}};
                case 2: {{use}} = 8; return {{use}};
                }
                return -1;
            }
            """);
        At(method, storage).ShouldBeLessThan(At(method, "switch ("));
    }

    [Theory]
    // Another section jumps back to the label that starts this one.
    [InlineData("case 1: L:; if (p++) goto done; int x = 7; done: p += x; case 2: if (p < 9) goto L; return p;")]
    // A later section jumps into the middle of this one.
    [InlineData("case 1: goto hit; case 2: p += 2; hit:; if (p++) goto done; int x = 7; done: p += x; case 3: if (p < 9) goto hit; return p;")]
    public void A_variable_of_a_section_part_that_is_entered_again_is_declared_ahead_of_the_switch(string body)
    {
        var method = Emitted($$"""
            static int f(int n) {
                int p = 0;
                switch (n) {
                {{body}}
                }
                return -1;
            }
            """);
        At(method, "int x = default;").ShouldBeLessThan(At(method, "switch ("));
    }

    [Fact]
    public void A_label_taken_out_of_a_setjmp_switch_declares_ahead_of_the_capture()
    {
        var method = Emitted("""
            static jmp_buf env;
            static int f(int n) {
                int r = 0;
                switch (setjmp(env)) {
                case 0:; volatile int x = 5; switch (n) { case 7: longjmp(env, 1); default: goto hit; }
                case 1: { r += x; hit: r += 10; break; }
                }
                return r;
            }
            """, "#include <setjmp.h>\n");
        At(method, "x__h").ShouldBeLessThan(At(method, "try"));
    }

    [Fact]
    public void A_goto_passes_a_declaration_behind_two_labels()
    {
        var method = Emitted("""
            static int f(int n) {
                if (n) goto done;
            L1: L2: int x[2];
                x[0] = 1;
            done:
                x[1] = 2;
                return x[1];
            }
            """);
        At(method, "stackalloc int[2]").ShouldBeLessThan(At(method, "goto done;"));
    }

    [Fact]
    public void A_moved_constexpr_leaves_the_constexpr_its_value_names_behind()
    {
        var method = Emitted("""
            static int f(int n) {
                switch (n) {
                case 1:; constexpr int k1 = 3; constexpr int k2 = k1 + 1; return k2;
                case 2: return k2 + 10;
                }
                return -1;
            }
            """);
        At(method, "int k1 = 3;").ShouldBeGreaterThan(At(method, "switch ("));
        At(method, "int k2 = 4;").ShouldBeLessThan(At(method, "switch ("));
    }

    [Fact]
    public void A_variable_no_later_case_names_stays_in_its_case()
    {
        var method = Emitted("""
            static int f(int n) {
                switch (n) {
                case 1:; int x = 3; return x;
                case 2: return 2;
                }
                return -1;
            }
            """);
        At(method, "switch (").ShouldBeLessThan(At(method, "int x = 3;"));
    }

    [Fact]
    public void A_constexpr_variable_a_later_case_names_keeps_its_value()
    {
        var method = Emitted("""
            static int f(int n) {
                switch (n) {
                case 1:; constexpr int k = 5; return k;
                case 2: return k + 1;
                }
                return -1;
            }
            """);
        At(method, "int k = 5;").ShouldBeLessThan(At(method, "switch ("));
    }

    [Fact]
    public void A_variable_of_a_setjmp_switch_has_its_storage_ahead_of_the_capture()
    {
        var method = Emitted("""
            static jmp_buf env;
            static int f(int n) {
                switch (setjmp(env)) {
                case 0:; volatile int x = 5; longjmp(env, n);
                case 1: return x;
                }
                return -1;
            }
            """, "#include <setjmp.h>\n");
        At(method, "x = default").ShouldBeLessThan(At(method, "catch ("));
        At(method, "x = default").ShouldBeLessThan(At(method, "switch ("));
    }

    [Fact]
    public void An_array_sized_by_a_sizeof_is_not_variable_length()
    {
        var method = Emitted("""
            static int f(int n) {
                if (n) goto done;
                char b[sizeof(jmp_buf)];
                b[0] = 1;
            done:
                b[0] = 4;
                switch (n) {
                    char c[sizeof(jmp_buf)];
                case 1:
                    c[0] = 3;
                    return c[0];
                }
                return b[0];
            }
            """, "#include <setjmp.h>\n");
        At(method, "byte* b = stackalloc").ShouldBeLessThan(At(method, "goto done;"));
        method.ShouldContain("byte* c = stackalloc");
    }

    [Fact]
    public void A_moved_constexpr_takes_its_folded_value_along()
    {
        var method = Emitted("""
            static int f(int n) {
                switch (n) {
                case 1:;
                    constexpr int k1 = 3;
                    constexpr int k2 = k1 + 1;
                    char b[sizeof(jmp_buf) * k1];
                    b[0] = 1;
                    return k2 + b[0];
                case 2:
                    b[0] = 2;
                    return k2 + b[0];
                }
                return -1;
            }
            """, "#include <setjmp.h>\n");
        var ahead = method[..At(method, "switch (")];
        ahead.ShouldContain("int k2 = 4;");
        ahead.ShouldContain("byte* b = stackalloc");
        ahead.ShouldNotContain("k1");
    }

    [Fact]
    public void A_constexpr_ahead_of_a_setjmp_capture_names_nothing_inside_it()
    {
        var method = Emitted("""
            static jmp_buf env;
            static int f(int n) {
                int r = setjmp(env);
                constexpr int k1 = 3;
                if (n > 0) { constexpr int k2 = k1 + 1; L: r += k2; }
                if (r < 8) goto L;
                return r;
            }
            """, "#include <setjmp.h>\n");
        method.ShouldContain(" = 4;");
        method.ShouldNotContain("k1 + 1");
    }

    [Fact]
    public void A_nested_switch_that_is_a_whole_section_takes_its_storage_ahead()
    {
        var method = Emitted("""
            static int f(int n) {
                switch (n) {
                case 0: return 0;
                default:
                    switch (n) { case 1:; int v = 1; return v; case 2: v = 2; return v; default: return 3; }
                }
                return 9;
            }
            """);
        At(method, "v = default").ShouldBeGreaterThan(At(method, "default:"));
        At(method, "v = default").ShouldBeLessThan(At(method, "v = 1"));
    }

    /// <summary>A zig <c>const</c> whose value folds is a <c>constexpr</c> to the C# backend: behind a labelled block's
    /// jump it moves with its value, not with an initializer that names a <c>const</c> declared after it.</summary>
    [Fact]
    public void A_zig_const_behind_a_jump_moves_with_its_value()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-jumpdecl-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, """
            pub fn main() u8 {
                const c = true;
                const k: i32 = 1;
                const a: i32 = 2 + (if (c) blk: { break :blk @as(i32, 20); } else @as(i32, 0));
                const b: i32 = 5 + (switch (k) { 1 => @as(i32, 7), else => @as(i32, 0) });
                return @intCast(a + b);
            }
            """);
        string emitted;
        try { emitted = Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
        emitted.ShouldContain("int b = 12;");
    }

    /// <summary>On wat a local <c>constexpr</c> reads as its value, since a later case never ran its declaration.</summary>
    [Fact]
    public void A_constexpr_reads_as_its_value_on_wat()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-jumpdecl-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, """
            int main(void) {
                switch (2) {
                case 1:; constexpr int k = 4321; return k;
                case 2: return k + 1;
                }
                return -1;
            }
            """);
        string wat;
        try { wat = Compiler.EmitWat(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
        wat.Split("i32.const 4321").Length.ShouldBe(4, "the initializer and both reads");
    }
}
