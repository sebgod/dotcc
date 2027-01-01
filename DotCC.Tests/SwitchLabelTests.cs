#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A C <c>switch</c> compares in the promoted type of its controlling expression (C11 6.8.4.2p5), so every <c>case</c>
/// label is a constant of that type, whatever it is written as. dotcc converts the label and writes the value it comes to
/// (GH #440, #459). End-to-end in the <c>switch-label-types/</c> fixture.
/// </summary>
public sealed class SwitchLabelTests
{
    private static string Emit(string body, Func<string[], string> emit)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-swl-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return emit([path]); }
        finally { File.Delete(path); }
    }

    /// <summary>The C# of <c>probe_switch</c>, which <paramref name="source"/> defines ahead of <c>main</c>. The rest of an
    /// emitted program is the runtime, which has switches of its own.</summary>
    private static string CSharp(string source, string? std = null)
    {
        var emitted = Emit(source + "\nint main(void) { return 0; }\n", paths =>
            Compiler.EmitCSharp(paths, dialect: std is null ? null : CDialect.Parse(std)));
        var start = emitted.IndexOf("probe_switch(", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0);
        var end = emitted.IndexOf("main(", start, StringComparison.Ordinal);
        return emitted[start..(end < 0 ? emitted.Length : end)];
    }

    /// <summary>The wat of <paramref name="source"/>, one instruction per line without indentation.</summary>
    private static string Wat(string source) => string.Join('\n',
        Emit(source, paths => Compiler.EmitWat(paths)).Split('\n').Select(line => line.Trim()));

    private static string Probe(string subjectType, string label) =>
        $"int probe_switch({subjectType} x) {{ switch (x) {{ case {label}: return 1; default: return 0; }} }}";

    [Theory]
    [InlineData("int", "sizeof(int[2])", "case 8:")]
    [InlineData("int", "(_Bool)7", "case 1:")]
    [InlineData("int", "1 == 1", "case 1:")]
    [InlineData("int", "2 > 3", "case 0:")]
    [InlineData("int", "4294967295u", "case -1:")]
    [InlineData("int", "1LL << 32 | 9", "case 9:")]
    [InlineData("int", "~0u", "case -1:")]
    [InlineData("int", "5 ? 6 : 7u", "case 6:")]
    [InlineData("unsigned", "-1", "case 4294967295u:")]
    [InlineData("unsigned long long", "-1", "case 18446744073709551615UL:")]
    [InlineData("long long", "0x8000000000000000ull", "case -9223372036854775808L:")]
    [InlineData("long long", "7u", "case 7L:")]
    [InlineData("int", "-2147483647 - 1", "case -2147483648:")]
    [InlineData("_Bool", "(_Bool)0", "case 0:")]
    public void A_label_is_written_as_its_value_in_the_promoted_type(string subjectType, string label, string expected) =>
        CSharp(Probe(subjectType, label)).ShouldContain(expected);

    [Fact]
    public void A_constexpr_label_is_written_as_its_value_in_the_promoted_type() =>
        CSharp("constexpr unsigned long K = 4;\n" + Probe("int", "K"), "c23").ShouldContain("case 4:");

    [Fact]
    public void A_label_on_an_enum_subject_takes_the_enums_integer_type() =>
        CSharp("enum E { A };\n" + Probe("enum E", "sizeof(long)")).ShouldContain("case 8:");

    [Theory]
    [InlineData("unsigned char")]
    [InlineData("char")]
    [InlineData("short")]
    public void A_narrow_subject_is_promoted_so_that_a_label_past_its_range_compiles(string subjectType)
    {
        var emitted = CSharp(Probe(subjectType, "300"));
        emitted.ShouldContain("switch ((int)x)");
        emitted.ShouldContain("case 300:");
    }

    [Theory]
    [InlineData("int", "10", "case 10:")]
    [InlineData("int", "-1", "case -1:")]
    [InlineData("unsigned", "7u", "case 7u:")]
    [InlineData("int", "0x10", "case 0x10:")]
    public void A_literal_of_the_promoted_type_keeps_its_spelling(string subjectType, string label, string expected) =>
        CSharp(Probe(subjectType, label)).ShouldContain(expected);

    [Fact]
    public void A_pointer_cast_label_is_still_its_value() =>
        // chibi-scheme spells its immediates so: `case (sexp_uint_t)SEXP_VOID:`.
        CSharp(Probe("unsigned long", "(unsigned long)((void*)((2 << 8) + 62))")).ShouldContain("case 574UL:");

    [Fact]
    public void Every_jump_to_a_converted_label_spells_it_alike()
    {
        var emitted = CSharp("""
            int probe_switch(int x) {
                int r = 0;
                switch (x) {
                    case 1: r += 1;
                    case sizeof(int): again: r += 2; break;
                    case 9: goto again;
                }
                return r;
            }
            """);
        emitted.ShouldContain("case 4:");
        // The fall-through from `case 1:` and the `goto` into the section.
        emitted.Split("goto case 4;").Length.ShouldBe(3);
    }

    /// <summary>What the compiler warns about <paramref name="source"/>.</summary>
    private static string Warnings(string source)
    {
        var warnings = new StringWriter();
        Compiler.DiagnosticsWriter = warnings;
        try { CSharp(source); }
        finally { Compiler.DiagnosticsWriter = null; }
        return warnings.ToString();
    }

    [Theory]
    [InlineData("\"a\"[0]")]
    [InlineData("u\"a\"[0]")]
    [InlineData("*\"a\"")]
    [InlineData("(1, 3)")]
    [InlineData("2 + (1, 3)")]
    [InlineData("1 ? (1, 3) : 4")]
    public void A_label_that_is_no_integer_constant_expression_is_refused(string label) =>
        Should.Throw<CompileException>(() => CSharp(Probe("int", label)))
            .Message.ShouldContain("case label does not reduce to an integer constant");

    [Theory]
    [InlineData("1 ? 2 : (3, 4)", "case 2:")]
    [InlineData("0 && (1, 1)", "case 0:")]
    [InlineData("sizeof \"abc\"", "case 4:")]
    public void What_is_not_evaluated_does_not_count_against_a_label(string label, string expected) =>
        CSharp(Probe("int", label)).ShouldContain(expected);

    [Theory]
    [InlineData("char", "-1", "is less than minimum")]
    [InlineData("unsigned char", "300", "exceeds maximum")]
    [InlineData("signed char", "200", "exceeds maximum")]
    [InlineData("_Bool", "2", "exceeds maximum")]
    public void A_label_that_the_subjects_type_cannot_hold_is_warned_about(string subjectType, string label, string expected) =>
        Warnings(Probe(subjectType, label)).ShouldContain($"case label value {expected} value for type");

    [Theory]
    [InlineData("char", "255")]
    [InlineData("signed char", "-128")]
    [InlineData("int", "-1")]
    [InlineData("unsigned", "-1")]
    public void A_label_that_the_subjects_type_holds_is_not_warned_about(string subjectType, string label) =>
        Warnings(Probe(subjectType, label)).ShouldNotContain("case label value");

    [Theory]
    [InlineData("unsigned", "-2")]
    [InlineData("unsigned char", "300")]
    public void A_constant_cast_to_an_enum_past_its_range_is_unchecked(string underlying, string value) =>
        CSharp($"enum U : {underlying} {{ A }};\nint probe_switch(void) {{ enum U u = (enum U){value}; return u; }}")
            .ShouldContain("unchecked((U)");

    [Fact]
    public void Wat_does_not_mask_a_label_to_the_subjects_byte() =>
        Wat("int main(void) { unsigned char x = 44; switch (x) { case 300: return 1; default: return 0; } }\n")
            .ShouldContain("i32.const 300\ni32.eq");

    [Fact]
    public void Wat_does_not_turn_a_label_into_a_truth_value() =>
        Wat("int main(void) { _Bool x = 1; switch (x) { case 7: return 1; default: return 0; } }\n")
            .ShouldContain("i32.const 7\ni32.eq");

    [Fact]
    public void Wat_compares_in_the_promoted_type_in_a_function_with_a_goto() =>
        Wat("""
            int main(void) {
                int x = 9, r = 0;
                switch (x) { case 1LL << 32 | 9: r = 1; break; }
                goto done;
            done:
                return r;
            }
            """).ShouldContain("i32.const 9\ni32.eq");
}
