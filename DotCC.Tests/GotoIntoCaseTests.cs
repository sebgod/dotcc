#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #390: a <c>goto</c> may jump into another case of a switch from anywhere.
/// C# sees a label that stands directly in a case section from the whole switch,
/// but not one inside the braces of a case body, and a moved tail must still see
/// the locals and labels it names. End-to-end in <c>goto-nested-switch/</c>
/// (gcc-matched).
/// </summary>
[Collection("GotoIntoCase")]
public sealed class GotoIntoCaseTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gotocase-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The emitted method whose signature contains <paramref name="signature"/>,
    /// up to its closing brace.</summary>
    private static string Method(string emitted, string signature)
    {
        var start = emitted.IndexOf(signature, StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, $"no method '{signature}' in the emit");
        var end = emitted.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return emitted.Substring(start, end - start);
    }

    private static string Emitted(string function)
        => Method(Emit(function + "\nint main(void) { return f(1, 2); }\n"), "int f(int a, int b)");

    [Fact]
    public void A_goto_from_a_nested_switch_takes_a_braced_label_out_of_the_switch()
    {
        var method = Emitted("""
            static int f(int a, int b) {
                int r = 0;
                switch (a) {
                case 1: { switch (b) { case 7: goto hit; default: r = 1; } break; }
                case 2: { r = 2; hit: r += 10; break; }
                }
                return r;
            }
            """);
        method.ShouldContain("goto __sw_leave_hit;");
        method.IndexOf("hit:", StringComparison.Ordinal)
            .ShouldBeGreaterThan(method.LastIndexOf("case 2:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_goto_from_a_nested_switch_leaves_a_bare_label_in_its_case()
    {
        var method = Emitted("""
            static int f(int a, int b) {
                int r = 0;
                switch (a) {
                case 1: switch (b) { case 7: goto two; default: r = 1; } break;
                case 2: r = 2; two: r += 10; break;
                }
                return r;
            }
            """);
        method.ShouldContain("goto two;");
        method.ShouldNotContain("__sw_leave");
    }

    [Fact]
    public void A_switch_that_is_the_whole_body_of_a_loop_is_split()
    {
        var method = Emitted("""
            static int f(int a, int b) {
                int r = 0;
                if (b) goto hit;
                while (a--) switch (a) {
                case 1: r += 1; break;
                case 2: { r += 2; hit: r += 10; break; }
                }
                return r;
            }
            """);
        method.ShouldContain("goto __sw_leave_hit;");
    }

    [Theory]
    [InlineData("case 2: { int x = 2; r = x; hit: x = 5; r += x; break; }")]
    [InlineData("case 2:; int x = 2; r = x; hit: x = 5; r += x; break;")]
    public void A_moved_tail_that_names_a_local_of_its_head_takes_the_declaration_out(string section)
    {
        var method = Emitted($$"""
            static int f(int a, int b) {
                int r = b;
                switch (a) {
                case 1: goto hit;
                {{section}}
                }
                return r;
            }
            """);
        method.IndexOf("int x__h", StringComparison.Ordinal).ShouldBeGreaterThanOrEqualTo(0);
        method.IndexOf("int x__h", StringComparison.Ordinal)
            .ShouldBeLessThan(method.IndexOf("switch (", StringComparison.Ordinal));
    }

    [Fact]
    public void A_moved_tail_that_names_no_local_of_its_head_stays_with_RenderSwitch()
    {
        var method = Emitted("""
            static int f(int a, int b) {
                int r = b;
                switch (a) {
                case 1: goto hit;
                case 2: { int x = 2; r = x; hit: r += 5; break; }
                }
                return r;
            }
            """);
        method.ShouldContain("__sw_past_");
        method.ShouldNotContain("__h");
    }

    [Fact]
    public void A_goto_reaches_the_second_of_two_labels_inside_braces()
    {
        var method = Emitted("""
            static int f(int a, int b) {
                int r = 0;
                switch (a) {
                case 1: goto hit;
                case 2: { r = 2; x: hit: r += 10; if (b-- == 5) goto x; break; }
                }
                return r;
            }
            """);
        method.ShouldContain("hit:");
        method.ShouldContain("x:");
    }

    [Fact]
    public void A_goto_under_setjmp_reaches_a_braced_label_of_another_case()
    {
        var emitted = Emit("""
            #include <setjmp.h>
            static jmp_buf env;
            static int f(int a, int b) {
                int r = b;
                switch (a) {
                case 1: if (setjmp(env)) goto hit; else longjmp(env, 1);
                case 2: { r += 2; hit: r += 10; break; }
                }
                return r;
            }
            int main(void) { return f(1, 2); }
            """);
        var method = Method(emitted, "int f(int a, int b)");
        method.ShouldContain("__sw_past_");
    }
}
