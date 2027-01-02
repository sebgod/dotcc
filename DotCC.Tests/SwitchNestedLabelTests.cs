#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #470: a <c>case</c> or <c>default</c> label may stand on any statement of a <c>switch</c> body. Such a switch is a computed
/// jump: a switch that only chooses where to go, and the body behind it. End-to-end in <c>switch-nested-labels/</c>
/// (gcc-matched).
/// </summary>
[Collection("Console")]
public sealed class SwitchNestedLabelTests
{
    private static string Emit(string statements, WarningFlags warnings = WarningFlags.Default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-swnest-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            int f(int n) { int k = 0; {{statements}} return k; }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23"), warnings: warnings); }
        finally { File.Delete(path); }
    }

    private static string Warnings(string statements)
    {
        // The Console collection runs by itself, so Console.Error can be swapped.
        var prior = Console.Error;
        var stderr = new StringWriter();
        Console.SetError(stderr);
        try { Emit(statements, WarningFlags.Default | WarningFlags.ImplicitFallthrough); }
        finally { Console.SetError(prior); }
        return stderr.ToString();
    }

    [Fact]
    public void A_nested_label_makes_the_switch_a_computed_jump()
    {
        var emitted = Emit("switch (n) { case 1: if (k) { case 2: k = 10; } break; default: k = 1; }");
        emitted.ShouldMatch(@"case 1:\s*goto __switch1_case0;\s*case 2:\s*goto __switch1_case1;\s*default:\s*goto __switch1_default2;");
        emitted.ShouldContain("__switch1_case1:");
        emitted.ShouldContain("goto __switch1_end;");
        emitted.ShouldContain("__switch1_end:");
    }

    [Fact]
    public void Without_a_default_the_other_values_leave()
        => Emit("switch (n) { case 1: { case 2: k = 10; } }")
            .ShouldMatch(@"default:\s*goto __switch1_end;");

    [Fact]
    public void A_break_of_a_loop_stays_the_loops()
    {
        var emitted = Emit("switch (n) { case 0: for (;;) { break; case 1: k++; } break; }");
        emitted.ShouldMatch(@"break;\s");
        emitted.ShouldContain("goto __switch1_end;");
    }

    [Fact]
    public void A_continue_stays_a_continue()
        => Emit("for (;;) { switch (n) { case 0: if (k) { case 1: continue; } } }")
            .ShouldContain("continue;");

    [Fact]
    public void A_nested_label_is_converted_like_any_other()
        => Emit("unsigned u = n; switch (u) { case 1: { case -1: k = 1; } }")
            .ShouldContain("case 4294967295");

    [Fact]
    public void A_switch_with_its_labels_in_its_own_list_keeps_its_form()
        => Emit("switch (n) { case 1: case 2: { k = 1; break; } default: k = 2; }")
            .ShouldNotContain("__switch");

    [Theory]
    [InlineData("switch (n) { case 1: { case (2, 3): k = 1; } }", "case label does not reduce to an integer constant")]
    [InlineData("switch (n) { case 0: { int a[n]; case 1: a[0] = 0; } }", "switch jumps into scope of identifier with variably modified type")]
    [InlineData("if (n) { case 1: k = 1; }", "case label not within a switch statement")]
    public void A_nested_label_is_checked(string statement, string message)
        => Should.Throw<CompileException>(() => Emit(statement)).Message.ShouldContain(message);

    [Theory]
    // Both in one list, or in the bare blocks of one.
    [InlineData("switch (n) { case 0: do { k = 1; case 1: k = 2; } while (k < 0); }")]
    [InlineData("switch (n) { case 0: k = 1; { case 1: k = 2; } }")]
    [InlineData("switch (n) { case 0: { k = 1; } case 1: { case 2: k = 2; } }")]
    // A declaration that stores nothing is not what goes on.
    [InlineData("switch (n) { case 0: k = 1; int a[4]; case 1: { case 2: a[0] = k; } }")]
    public void What_goes_on_into_a_label_is_warned_about(string statement)
        => Warnings(statement).ShouldContain("this statement may fall through");

    [Theory]
    [InlineData("switch (n) { case 0: k = 1; [[fallthrough]]; case 1: { case 2: k = 2; } }")]
    [InlineData("switch (n) { case 0: k = 1; [[fallthrough]]; { case 1: k = 2; } }")]
    [InlineData("switch (n) { case 0: if (k) { case 1: k = 2; } break; }")]
    [InlineData("switch (n) { case 0: { int a[4]; case 1: a[0] = 1; } }")]
    [InlineData("switch (n) { case 0: { case 1:; case 2: k = 2; } }")]
    public void What_does_not_go_on_into_a_label_is_not_warned_about(string statement)
        => Warnings(statement).ShouldNotContain("fall through");
}
