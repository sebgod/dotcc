#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// GH #464: control never reaches what stands before the first label of a <c>switch</c> body, but a declaration there still
/// declares: the name is in scope in the whole body, and the object exists without its initializer (C11 6.8.4.2p7).
/// End-to-end in <c>switch-declarations/</c> (gcc-matched).
/// </summary>
[Collection("SwitchDeclaration")]
public sealed class SwitchDeclarationTests
{
    private static string Emit(string statements)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-swdecl-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            int unreached(void);
            int f(int n) { {{statements}} return 0; }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("switch (n) { int x = unreached(); case 1: x = 3; return x; }", @"\{\s*int x = default;\s*switch \(n\)")]
    [InlineData("switch (n) { int a[2] = { unreached() }, *p; case 1: p = a; return *p; }",
        @"\{\s*int\* a = stackalloc int\[2\];\s*int\* p = default;\s*switch \(n\)")]
    // A constexpr variable is its value, whether control passes its declaration or not.
    [InlineData("switch (n) { constexpr int k = 5; case 1: return k; }", @"\{\s*int k = 5;\s*switch \(n\)")]
    // Nothing to make room for: a type, a function, a static local.
    [InlineData("switch (n) { typedef int T; enum { A = 2 }; static int kept; case A: kept++; return (T)n; }", @"int f\(int n\)\s*\{\s*switch \(n\)")]
    public void Its_storage_goes_ahead_of_the_switch_and_its_initializer_does_not_run(string statement, string expected)
    {
        var emitted = Emit(statement);
        emitted.ShouldMatch(expected);
        emitted.ShouldNotContain("unreached()");
    }

    [Fact]
    public void It_hides_an_outer_variable_of_the_same_name()
    {
        // Dropped, it left the assignment to the outer x.
        var emitted = Emit("int x = 2; switch (x) { int x; case 2: x = 7; } return x;");
        emitted.ShouldMatch(@"switch \(x\)\s*\{\s*case 2:\s*x__1 = 7;");
        emitted.ShouldContain("return x;");
    }

    [Theory]
    [InlineData("switch (n) { nope = 1; case 1: return 0; }", "'nope' undeclared (first use in this function)")]
    // C11 6.8.4.2p2.
    [InlineData("switch (n) { int a[n]; case 1: return 0; }", "switch jumps into scope of identifier with variably modified type")]
    [InlineData("switch (n) { case 1:; int a[n]; break; default: return 0; }", "switch jumps into scope of identifier with variably modified type")]
    // A jump may reach these, which no section can hold: the statement had been dropped without a word.
    [InlineData("switch (n) { do { case 1: n--; } while (n); }", "a label in a statement before the first `case` of its `switch`")]
    [InlineData("switch (n) { again: n--; case 1: if (n) goto again; }", "a label in a statement before the first `case` of its `switch`")]
    public void What_stands_before_the_first_label_is_checked(string statement, string message)
        => Should.Throw<CompileException>(() => Emit(statement)).Message.ShouldContain(message);

    [Theory]
    [InlineData("switch (n) { case 1:; int a[n]; return a[0]; }")]
    [InlineData("switch (n) { default: { int a[n]; return a[0]; } case 1: return 0; }")]
    [InlineData("switch (n) { switch (n) { case 2: return 1; } case 1: return 0; }")]
    public void What_no_label_jumps_past_is_accepted(string statement)
        => Emit(statement).ShouldContain("switch (n)");
}
