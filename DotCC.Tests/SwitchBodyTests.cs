#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #470: the body of a <c>switch</c> is any statement (C11 6.8.4), not only a block. One that is no block is a list of
/// that one statement. End-to-end in <c>switch-nested-labels/</c> (gcc-matched).
/// </summary>
public sealed class SwitchBodyTests
{
    private static string Emit(string statements)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-swbody-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            int g(void);
            int f(int n) { int k = 0; {{statements}} return k; }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_case_label_may_be_the_whole_body()
    {
        var emitted = Emit("switch (n) case 1: k = 5;");
        emitted.ShouldMatch(@"case 1:\s*k = 5;\s*break;");
        emitted.ShouldNotContain("__switch");
    }

    [Fact]
    public void Stacked_labels_and_a_default_are_one_section()
        => Emit("switch (n) case 1: case 2: default: k = 5;").ShouldMatch(@"case 1:\s*case 2:\s*default:\s*k = 5;");

    [Theory]
    [InlineData("switch (n) while (k < 3) { case 1: k++; }")]
    [InlineData("switch (n) for (; k < 3; k++) { case 1:; }")]
    [InlineData("switch (n) do case 1: k++; while (k < 3);")]
    [InlineData("switch (n) if (k) { case 1: k = 1; } else { default: k = 2; }")]
    public void A_label_deeper_in_the_body_makes_the_computed_jump(string statement)
        => Emit(statement).ShouldContain("__switch1_case0:");

    [Theory]
    [InlineData("switch (g()) ;")]
    [InlineData("switch (g()) k = 5;")]
    [InlineData("switch (g()) {}")]
    public void The_subject_is_evaluated_without_any_label(string statement)
    {
        var emitted = Emit(statement);
        emitted.ShouldContain("switch (g())");
        emitted.ShouldNotContain("k = 5");
    }

    [Fact]
    public void Each_else_goes_with_the_nearest_if_that_has_none()
        => Emit("if (n > 0) switch (n) case 1: if (n > 1) k = 10; else k = 20; else k = 30;")
            .ShouldMatch(@"(?s)n > 0.*switch \(n\).*n > 1.*k = 10;.*else.*k = 20;.*else.*k = 30;");

    [Theory]
    [InlineData("if (n) switch (n) case 1: k = 1;")]
    [InlineData("while (k < 3) switch (k++) default: continue;")]
    [InlineData("for (;;) switch (n) case 0: break;")]
    [InlineData("switch (n) break;")]
    [InlineData("switch (n) L: case 1: if (++k < 3) goto L;")]
    public void A_body_without_braces_stands_wherever_a_statement_does(string statement)
        => Should.NotThrow(() => Emit(statement));

    [Theory]
    [InlineData("switch (n) case 1: continue;", "continue statement not within a loop")]
    [InlineData("switch (n) k = 1; case 2: k = 2;", "case label not within a switch statement")]
    public void A_body_without_braces_ends_with_its_statement(string statement, string message)
        => Should.Throw<CompileException>(() => Emit(statement)).Message.ShouldContain(message);
}
