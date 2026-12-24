#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The C# target puts an operand that C# has no expression for ahead of the statement it is in. There it runs after all that
/// C evaluates before it, and only if C evaluates it (C11 5.1.2.3p3). End-to-end in <c>evaluation-order/</c> (gcc-matched).
/// </summary>
[Collection("EvaluationOrder")]
public sealed class EvaluationOrderTests
{
    [Theory]
    // An initializer is evaluated before the next variable's (C11 6.8p4), so what that one hoists goes between them.
    [InlineData("int a = use(p), b = (n++, n), c = 2;", @"int a = use\(p\);\s*n\+\+;\s*int b = n, c = 2;")]
    [InlineData("int a = n++, b = use(&(struct s){ n });", @"int a = n\+\+;\s*s __cl0 = new s \{ i = n \};\s*int b = use\(&__cl0\);")]
    // A comma inside an operand of a comma keeps its place as well.
    [InlineData("n = ((take(1), p = &(struct s){ n }), 2);", @"take\(1\);\s*s __cl0 = new s \{ i = n \};\s*p = &__cl0;\s*n = 2;")]
    // Only the chosen arm of a conditional runs, with what it hoists.
    [InlineData("n = (n ? take(use(&(struct s){ n++ })) : take(2), 3);",
        @"if \(n != 0\) \{ s __cl0 = new s \{ i = n\+\+ \}; take\(use\(&__cl0\)\); \} else \{ take\(2\); \};\s*n = 3;")]
    public void What_is_hoisted_keeps_its_place(string statement, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-order-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $$"""
            struct s { int i; };
            int use(struct s *p) { return p->i; }
            void take(int v) { }
            void f(int n, struct s *p) { {{statement}} }
            int main(void) { return 0; }
            """);
        try { Compiler.EmitCSharp(new[] { path }).ShouldMatch(expected); }
        finally { File.Delete(path); }
    }
}
