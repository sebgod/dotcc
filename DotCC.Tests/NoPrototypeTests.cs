#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A function declared as <c>int f();</c>, which before C23 does not say what it takes (C11 6.7.6.3p14). A call passes what the arguments
/// are promoted to (6.5.2.2p6), and C# and wasm need to know the types for it: the definition has them, wherever it is. What such a
/// type goes with is in <see cref="ConversionTests"/>. End to end in the fixture <c>no-prototype/</c>.
/// </summary>
public sealed class NoPrototypeTests
{
    private static string With(Func<string[], string> compile, params string[] files)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-noproto-").FullName;
        try
        {
            return compile([.. files.Select((text, i) =>
            {
                var path = Path.Combine(folder, $"{(char)('a' + i)}.c");
                File.WriteAllText(path, text);
                return path;
            })]);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string Emit(params string[] files) => With(paths => Compiler.EmitCSharp(paths), files);

    private static readonly CDialect C90 = CDialect.Parse("c90");

    /// <summary>The definition, which may come later or in another file, says what C# has to pass, and what a pointer to the function
    /// is.</summary>
    [Theory]
    [InlineData("char c = 1; float x = 2; return f(c, x);", "int f(int c, double x) { return c + (int)x; }", "f(c, x)")]
    [InlineData("enum e x = B; return f(x);", "int f(enum e x) { return x; }", "f(x)")]
    [InlineData("return f(B);", "int f(enum e x) { return x; }", "f(e.B)")]
    [InlineData("return f(1, 0);", "int f(enum e x, int *p) { return p ? *p : x; }", "f((e)(1), null)")]
    [InlineData("enum e x = B; return f(x);", "int f(unsigned x) { return x; }", "f((uint)((int)x))")]
    [InlineData("int (*p)() = f; return p(1L);", "int f(long n) { return n; }", "delegate*<int> p = (delegate*<int>)(delegate*<long, int>)&f;")]
    [InlineData("int (*p)() = f; return p(1L);", "int f(long n) { return n; }", "((delegate*<long, int>)p)(1")]
    public void The_definition_says_what_a_call_passes(string body, string definition, string expected)
    {
        const string color = "enum e { A, B };\n";
        var program = $"{color}int f();\nint main(void) {{ {body} }}\n";
        Emit(program + definition + "\n").ShouldContain(expected);
        Emit(program, color + definition + "\n").ShouldContain(expected);
        Emit(color + definition + "\n", program).ShouldContain(expected);
    }

    [Fact]
    public void A_call_through_a_pointer_passes_what_is_promoted()
    {
        const string program = "static int sum(int a, double b) { return a + (int)b; }\nint main(void) { int (*q)() = sum; char c = 1; float x = 2; return q(c, x); }\n";
        var emitted = Emit(program);
        emitted.ShouldContain("delegate*<int> q = (delegate*<int>)(delegate*<int, double, int>)&sum;");
        emitted.ShouldContain("((delegate*<int, double, int>)q)(c, x)");
        With(paths => Compiler.EmitWat(paths), program).ShouldContain("f64.promote_f32");
    }

    /// <summary>C90 has a function that nothing declares declared by its call, as <c>extern int f();</c> (3.3.2.2).</summary>
    [Fact]
    public void So_does_a_call_of_an_undeclared_function_in_C90()
    {
        const string call = "enum e { A, B };\nint main(void) { enum e x = B; float y = 2; return f(x, y); }\n", definition = "int f(enum e x, double y) { return x + (int)y; }\n";
        foreach (string[] files in (string[][])[[call + definition], [call, "enum e { A, B };\n" + definition]])
        {
            With(paths => Compiler.EmitCSharp(paths, dialect: C90), files).ShouldContain("return f(x, y);");
            With(paths => Compiler.EmitWat(paths, dialect: C90), files).ShouldContain("f64.promote_f32");
        }
    }

    [Fact]
    public void A_call_of_a_function_that_the_file_does_not_define_passes_what_is_promoted()
        => With(paths => Compiler.EmitObject(paths[0]), "enum e { A, B };\nint f();\nint main(void) { enum e x = B; float y = 2; return f(x, y); }\n")
            .ShouldContain("f((int)x, y)");
}
