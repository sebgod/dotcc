#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #470: a label may stand on or inside a statement that has no braces of its own, or inside one that is
/// itself labelled, and a <c>goto</c> may jump to it. C# takes no labelled statement as an <c>if</c> arm or a
/// loop body (CS1023), so GotoScopeNormalizer gives such an arm or body its braces and hoists the label out of
/// it as out of any block. End-to-end in <c>goto-into-bare/</c> (gcc-matched).
/// </summary>
[Collection("GotoIntoBareStatement")]
public sealed class GotoIntoBareStatementTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-gotobare-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The emitted method of <paramref name="function"/> (a <c>static int f(int n)</c>), up to its
    /// closing brace, with its indentation taken out.</summary>
    private static string Emitted(string function)
    {
        var emitted = Emit(function + "\nint main(void) { return f(1); }\n");
        var start = emitted.IndexOf("int f(int n)", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, "no method 'f' in the emit");
        var end = emitted.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        var lines = emitted.Substring(start, end - start).Split('\n', StringSplitOptions.TrimEntries);
        return string.Join('\n', lines);
    }

    [Theory]
    [InlineData("a: if (n > 1) { n = 1; L: n += 2; }")]
    [InlineData("a: if (n > 1) n = 0; else { n = 1; L: n += 2; }")]
    [InlineData("if (n) while (n < 9) { n++; L: n += 2; }")]
    [InlineData("if (n) n = 9; else for (; n < 9; n++) { L: n += 2; }")]
    [InlineData("if (n > 1) n = 9; else if (n) while (n < 9) { L: n += 2; }")]
    [InlineData("while (n < 9) if (n) { n++; L: n += 2; }")]
    [InlineData("while (n < 9) while (n < 5) { n++; L: n += 2; }")]
    [InlineData("do if (n) { n++; L: n += 2; } while (n < 9);")]
    [InlineData("a: while (n < 9) if (n) { L: n += 2; }")]
    public void A_goto_reaches_a_label_inside_a_bare_or_labelled_statement(string statement)
    {
        var method = Emitted($"static int f(int n) {{ if (n == 7) goto L; {statement} return n; }}");

        // The label stands in the function's own block, where the goto sees it.
        method.ShouldContain("\nL:\n");
        method.ShouldContain("goto L;");
    }

    [Theory]
    [InlineData("if (n) L: n++;")]
    [InlineData("if (n) n++; else L: n += 2;")]
    [InlineData("for (; n < 9;) L: n++;")]
    [InlineData("while (n < 9) L: n++;")]
    [InlineData("do L: n++; while (n < 9);")]
    public void A_label_on_a_bare_arm_or_body_stands_in_braces(string statement)
    {
        var method = Emitted($"static int f(int n) {{ {statement} return n; }}");

        method.ShouldContain("{\nL:\n");
    }

    [Fact]
    public void A_bare_arm_without_a_label_gets_no_braces()
    {
        var method = Emitted("static int f(int n) { if (n == 7) goto L; if (n) n++; else n--; L: return n; }");

        method.ShouldContain("if (n != 0)\nn++;\nelse\nn--;");
    }
}
