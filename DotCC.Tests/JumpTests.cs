#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Where a <c>goto</c>, a <c>switch</c>, a <c>break</c> and a <c>continue</c> may lead (C11 6.8.1, 6.8.4.2, 6.8.6). GH #668: a
/// <c>goto</c> into the scope of a variable-length array was taken, and used an array that had never got its storage. The messages
/// are gcc's.
/// </summary>
[Collection("Jump")]
public sealed class JumpTests
{
    private static string Emit(string body, string before = "")
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-jump-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            #include <stdarg.h>
            {{before}}
            int f(int n) { int x = 0; {{body}} return x; }
            int main(void) { return f(3); }
            """);
        try { return Compiler.EmitCSharp(new[] { path }); }
        finally { File.Delete(path); }
    }

    private static void Refuses(string body, string message, string before = "")
        => Should.Throw<CompileException>(() => Emit(body, before)).Message.ShouldContain("error: " + message);

    [Theory]
    [InlineData("goto in; { int a[n]; a[0] = 1; in: x = a[0]; }")]
    [InlineData("if (n) goto in; int a[n]; in: x = 1;")]
    [InlineData("{ int a[n]; goto in; { int b[n]; in: b[0] = 1; } }")]
    [InlineData("{ int a[n]; goto in; } { int b[n]; in: b[0] = 1; }")]
    [InlineData("int a[n]; goto in; int b[n]; in: a[0] = 1;")]
    [InlineData("goto in; for (int i = 0; i < n; i++) { int a[n]; in: a[0] = 1; }")]
    [InlineData("goto in; for (int i = 0, a[n]; i < n; i++) { in: a[0] = 1; }")]
    [InlineData("goto in; do { int a[n]; in: a[0] = 1; } while (0);")]
    [InlineData("switch (n) { case 1: goto in; case 2: { int a[n]; in: a[0] = 1; } }")]
    // C has no other constant expression than a literal, an enumerator, a sizeof and what they make (6.6p6).
    [InlineData("if (n) goto in; const int k = 3; int a[k]; in: x = 1;")]
    public void A_goto_into_the_scope_of_a_variable_length_array_is_an_error(string body)
        => Refuses(body, "jump into scope of identifier with variably modified type");

    [Theory]
    [InlineData("switch (n) { case 0: { int a[n]; a[0] = 1; case 1: x = 2; } }")]
    [InlineData("switch (n) { case 0:; int a[n]; { default: a[0] = 1; } }")]
    [InlineData("int a[n]; switch (n) { case 0:; int b[n]; break; default: a[0] = 2; }")]
    [InlineData("switch (n) { case 0: switch (x) { case 0:; int a[n]; case 1: x = 2; } }")]
    public void A_switch_into_the_scope_of_a_variable_length_array_is_an_error(string body)
        => Refuses(body, "switch jumps into scope of identifier with variably modified type");

    [Theory]
    // Out of the scope, within it, back to before the declaration, past the whole of it.
    [InlineData("{ int a[n]; a[0] = 1; goto out; } out: x = 1;")]
    [InlineData("{ int a[n]; a[0] = 0; back: a[0]++; if (a[0] < 3) goto back; }")]
    [InlineData("{ int a[n]; { int b[n]; goto mid; } mid: a[0] = 1; }")]
    [InlineData("back:; int a[n]; a[0] = 1; if (x++ < 3) goto back;")]
    [InlineData("goto past; { int a[n]; a[0] = 1; } past: x = 1;")]
    [InlineData("goto other; if (n) { int a[n]; a[0] = 1; } else { other: x = 1; }")]
    [InlineData("int a[n]; switch (n) { case 0: a[0] = 1; break; default: a[0] = 2; }")]
    [InlineData("switch (n) { case 0:; int a[n]; switch (x) { case 1: a[0] = 1; } }")]
    [InlineData("switch (n) { case 0: { int a[n]; a[0] = 1; break; } case 1: x = 2; }")]
    // An array of constant length has its storage wherever control comes from, also when only C# knows the length.
    [InlineData("goto in; { int a[3]; in: a[0] = 1; }")]
    [InlineData("goto in; { char a[sizeof(va_list)]; in: a[0] = 1; }")]
    [InlineData("switch (n) { case 0:; char a[sizeof(va_list)]; break; default: a[0] = 2; }")]
    public void Any_other_jump_is_fine(string body) => Emit(body).ShouldContain("int f(int n)");

    [Theory]
    [InlineData("goto nowhere;", "label 'nowhere' used but not defined")]
    [InlineData("goto there;", "label 'there' used but not defined")]   // main has one: a label is its function's
    [InlineData("twice: x = 1; twice: x = 2;", "duplicate label 'twice'")]
    [InlineData("twice: x = 1; { twice: x = 2; }", "duplicate label 'twice'")]
    [InlineData("twice: x = 1; switch (n) { twice: case 1: x = 2; }", "duplicate label 'twice'")]
    public void A_function_has_one_label_of_a_name(string body, string message)
        => Refuses(body, message, "int g(void) { there: return 0; }");

    [Fact]
    public void Two_functions_may_have_the_same_label()
        => Emit("goto there; there: x = 1;", "int g(void) { goto there; there: return 0; }").ShouldContain("goto there;");

    [Theory]
    [InlineData("break;", "break statement not within loop or switch")]
    [InlineData("if (n) { break; }", "break statement not within loop or switch")]
    [InlineData("while (n--) { } break;", "break statement not within loop or switch")]
    [InlineData("switch (n) { default: x = 1; } break;", "break statement not within loop or switch")]
    [InlineData("continue;", "continue statement not within a loop")]
    [InlineData("switch (n) { default: continue; }", "continue statement not within a loop")]
    [InlineData("case 1: x = 2;", "case label not within a switch statement")]
    [InlineData("while (n--) { case 1: x = 2; }", "case label not within a switch statement")]
    [InlineData("switch (n) { default: x = 1; } default: x = 2;", "'default' label not within a switch statement")]
    public void A_break_a_continue_and_a_case_label_need_their_statement(string body, string message) => Refuses(body, message);

    [Theory]
    [InlineData("for (;;) { switch (n) { case 3: x = 5; break; default: continue; } break; }")]
    [InlineData("do { if (x++ > 3) { break; } continue; } while (1);")]
    [InlineData("switch (n) { case 3: while (n) { if (x) break; x = 1; } break; }")]
    public void They_belong_to_the_statement_around(string body) => Emit(body).ShouldContain("int f(int n)");
}
