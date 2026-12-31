#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Every translation unit has a file scope of its own (C11 6.2.1p4). A name with internal linkage is the unit's, whatever
/// other units call theirs, and one with external linkage is the same function or object in all of them (6.2.2p2). The units of
/// one build share a class for functions and one for objects, so what two of them call alike gets two names there (GH #657).
/// End-to-end in <c>unit-scopes/</c> (gcc-matched).
/// </summary>
[Collection("Linkage")]
public sealed class LinkageTests
{
    private static T With<T>(string[] units, Func<string[], T> compile)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-linkage-").FullName;
        try
        {
            var paths = units.Select((text, i) => Path.Combine(folder, $"{(char)('a' + i)}.c")).ToArray();
            foreach (var (path, text) in paths.Zip(units)) { File.WriteAllText(path, text); }
            return compile(paths);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string Emit(params string[] units) => With(units, paths => Compiler.EmitCSharp(paths));

    /// <summary>The program's own functions and objects.</summary>
    private static string Program(params string[] units)
    {
        var emitted = Emit(units);
        var from = emitted.IndexOf("static class DotCcProgram", StringComparison.Ordinal);
        return emitted[from..emitted.IndexOf("static class Cond", from, StringComparison.Ordinal)];
    }

    private static string Error(params string[] units) => Should.Throw<CompileException>(() => Emit(units)).Message;

    private static int Count(string text, string pattern) => Regex.Matches(text, pattern).Count;

    private const string Main = "int f(void); int g(void); int main(void) { return f() + g(); }\n";

    [Fact]
    public void A_static_object_is_its_unit_s()
    {
        var program = Program("static int n = 1; int f(void) { return n; }", "static int n = 2; int g(void) { return ++n; }", Main);
        program.ShouldContain("public static int n = 1;");
        program.ShouldContain("public static int n__2 = 2;");
        program.ShouldContain("return ++n__2;");
    }

    /// <summary>So is a <c>constexpr</c> one in C23 (6.2.2p3). A header's is there once.</summary>
    [Fact]
    public void A_constexpr_object_is_its_unit_s()
    {
        const string header = "constexpr int m = 3; ";
        var program = With([header + "constexpr int n = 1; int f(void) { return n + m; }", header + "constexpr int n = 2; int g(void) { return n + m; }", Main],
            paths => Compiler.EmitCSharp(paths, emit: EmitMode.Translation, dialect: CDialect.Parse("c23")));
        program.ShouldContain("public static int n = 1;");
        program.ShouldContain("public static int n__2 = 2;");
        Count(program, @"static int m(__2)? = 3;").ShouldBe(1);
    }

    /// <summary>A static keeps out of the way of every other thing that has a field's or a method's name.</summary>
    [Theory]
    [InlineData("static int x(void) { return 1; } int f(void) { return x(); }", "static int x = 2; int g(void) { return x; }", "return x();", "return x__2;")]
    [InlineData("static int x = 1; int f(void) { return x; }", "int x(void) { return 2; } int g(void) { return x(); }", "return x__1;", "return x();")]
    [InlineData("static int x = 1; int f(void) { return x; }", "extern int x; int g(void) { return x; }", "return x__1;", "return x;")]
    // The library's `puts`, and one that no unit declares.
    [InlineData("static int puts(int x) { return x; } int f(void) { return puts(1); }", "#include <stdio.h>\nint g(void) { return puts(\"\"); }", "return puts__1(1);", "return puts(")]
    // The next name is taken too, by a function or by a local.
    [InlineData("static int x = 1; int f(void) { return x; }", "int x__1(void) { return 0; } int x = 2; int g(void) { return x + x__1(); }", "return x__2;", "return x + x__1();")]
    [InlineData("static int x = 1; int f(void) { int x__1 = 3; return x + x__1; }", "int x = 2; int g(void) { return x; }", "return x__2 + x__1;", "return x;")]
    public void Names_of_two_units_that_are_not_one_thing_stay_apart(string first, string second, string inFirst, string inSecond)
    {
        var program = Program(first, second, Main);
        program.ShouldContain(inFirst);
        program.ShouldContain(inSecond);
    }

    /// <summary>What several units take from one header is there once, as long as it cannot tell which unit it is in.</summary>
    [Fact]
    public void A_header_s_function_or_table_is_emitted_once()
    {
        const string header = "typedef int (*op)(int); static const int t[] = { 1, 2 }; static inline int at(int i) { return t[i]; }\n"
            + "static int apply(op o, int x) { return x ? o(apply(o, x - 1)) : at(0); }\n";
        var program = Program(header + "int f(void) { return apply(at, 1); }", header + "int g(void) { return apply(at, 0) + t[1]; }", Main);
        Count(program, @"static unsafe int\* t\b").ShouldBe(1);
        Count(program, @"static unsafe int at\(").ShouldBe(1);
        Count(program, @"static unsafe int apply\(").ShouldBe(1);
        program.ShouldNotContain("__2");
    }

    /// <summary>The same words are another function or object where a name in them means something of the unit's own, or
    /// where they have a state.</summary>
    [Theory]
    [InlineData("static int n; static int x(void) { return ++n; }\n", "", "")]
    [InlineData("static int x(void) { static int n; return ++n; }\n", "", "")]
    [InlineData("static int x(void) { return N; }\n", "enum { N = 1 };\n", "enum { N = 2 };\n")]
    [InlineData("static int x(void) { return (T)300; }\n", "typedef unsigned char T;\n", "typedef int T;\n")]
    [InlineData("static int x(void) { return n(); }\n", "static int n(void) { return 1; }\n", "static int n(void) { return 2; }\n")]
    [InlineData("static int x(void) { return n(); }\n", "static int n(void) { return 1; }\n", "int n(void) { return 2; }\n")]
    [InlineData("static int n(void) { return N; } static int (*const x)(void) = n;\n", "enum { N = 1 };\n", "enum { N = 2 };\n")]
    [InlineData("static int *const x = (int[]){ 1, 2 };\n", "", "")]
    [InlineData("__attribute__((constructor)) static void x(void) { }\n", "", "")]
    [InlineData("static int x(void); static int y(void) { return x(); } static int x(void) { return 1; }\n", "", "")]
    public void The_same_words_with_another_meaning_are_emitted_for_each_unit(string shared, string first, string second)
    {
        var use = shared.Contains("*const x =") ? "x[0]" : shared.Contains("void x") ? "0" : "x()";
        var program = Program($"{first}{shared}int f(void) {{ return {use}; }}", $"{second}{shared}int g(void) {{ return {use}; }}", Main);
        Count(program, @"\bstatic [^=\n]*\bx\b").ShouldBe(1);
        Count(program, @"\bstatic [^=\n]*\bx__2\b").ShouldBe(1);
    }

    /// <summary>A tentative definition is not all that a unit says of the object: the value may follow (C11 6.9.2p2).</summary>
    [Theory]
    [InlineData("static const int x;\n", "static const int x = 2;\n", "int {0} = 2;", "int {0};")]
    [InlineData("static const int x[2];\n", "static const int x[2] = { 1, 2 };\n", "int* {0} = Libc.L<int>(new int[]{{ 1, 2 }});", "int* {0} = Libc.GlobalArrayZeroed<int>(2);")]
    [InlineData("static const int x[];\n", "static const int x[] = { 1, 2 };\n", "int* {0} = Libc.L<int>(new int[]{{ 1, 2 }});", "int* {0} = Libc.GlobalArrayZeroed<int>(1);")]
    public void A_header_s_tentative_definition_is_each_unit_s_own(string header, string definition, string defined, string tentative)
    {
        const string f = "int f(void) { return x != 0; }\n", g = "int g(void) { return x != 0; }\n";
        var firstSays = Program(header + definition + f, header + g, Main);
        firstSays.ShouldContain(string.Format(defined, "x"));
        firstSays.ShouldContain(string.Format(tentative, "x__2"));
        var secondSays = Program(header + f, header + definition + g, Main);
        secondSays.ShouldContain(string.Format(tentative, "x"));
        secondSays.ShouldContain(string.Format(defined, "x__2"));
    }

    [Fact]
    public void A_name_that_only_another_unit_declares_means_nothing()
    {
        Error("int n = 1; int f(void) { return n; }", "int g(void) { return n; }", Main).ShouldContain("b.c:1:22: error: 'n' undeclared (first use in this function)");
        Error("int f(void) { return 1; }", "int g(void) { return f(); }", Main).ShouldContain("b.c:1:22: error: implicit declaration of function 'f'");
        Error("enum { N = 1 }; int f(void) { return N; }", "int g(void) { return N; }", Main).ShouldContain("'N' undeclared");
    }

    /// <summary>A declaration has the linkage of the one in scope (C11 6.2.2p4 and p5).</summary>
    [Fact]
    public void A_later_declaration_is_of_the_static_one()
    {
        var program = Program("""
            static int n = 1, a[2] = { 1, 2 }; static int h(int);
            extern int n, a[]; int h(int);
            int f(void) { extern int n, a[]; return n + a[1] + h(2); }
            int h(int x) { return x; }
            """, "int n = 5, a[1] = { 6 }; int h(int x) { return x + 1; } int g(void) { return n + a[0] + h(1); }", Main);
        program.ShouldContain("return n__1 + a__1[1] + h__1(2);");
        program.ShouldContain("return n + a[0] + h(1);");
        Count(program, @"static [^=;\n]*\b(n|a|h)(__\d)?\b").ShouldBe(6);
    }

    /// <summary>An array is defined once, however often it is declared: the second definition here had been another array, which
    /// what came before it did not see (GH #657).</summary>
    [Theory]
    [InlineData("static int a[3]; int f(void) { return a[0]; } static int a[3] = { 7 }; int g(void) { return a[0]; }")]
    [InlineData("int a[3]; int f(void) { return a[0]; } int a[3] = { 7 }; int a[3]; int g(void) { return a[0]; }")]
    [InlineData("extern int a[]; int f(void) { return a[0]; } int a[] = { 7 }; extern int a[]; int g(void) { int n = sizeof a; return a[0]; }")]
    public void A_tentative_array_is_completed(string unit)
    {
        var program = Program(unit + Main);
        Count(program, @"static unsafe int\* a").ShouldBe(1);
        program.ShouldContain("new int[]{ 7");
        Count(program, @"return a\[0\]").ShouldBe(2);
    }

    /// <summary>When a unit takes the address of a pointer that another defines, the field is one that has an address.</summary>
    [Fact]
    public void Taking_the_address_of_another_unit_s_pointer_shows_in_its_definition()
    {
        var program = Program("char *p; int f(void) { return p[0]; }", "extern char *p; char **where(void) { return &p; } int g(void) { return 0; }", Main);
        program.ShouldContain("nint p;");
        program.ShouldContain("ref p)");
    }

    [Fact]
    public void An_extern_array_of_unknown_size_is_an_array()
    {
        Program("extern int a[]; int f(void) { int (*q)[2] = (int (*)[2])&a; return (*q)[1]; } int g(void) { return 0; } int a[2];", Main)
            .ShouldContain("int* q = (int*)a;");
        Error("extern int a[]; int f(void) { return sizeof a; } int g(void) { return 0; } int a[2];", Main)
            .ShouldContain("invalid application of 'sizeof' to incomplete type 'int[]'");
    }

    /// <summary>One definition with external linkage per program (C11 6.9p5), as dotcc's linker has it for objects.</summary>
    [Theory]
    [InlineData("int x = 1;", "int x = 2;")]
    [InlineData("int x;", "int y, x;")]
    [InlineData("int x;", "int x = 2;")]
    [InlineData("int x;", "double x;")]
    [InlineData("int x[2];", "int x[2] = { 1 };")]
    [InlineData("int x(void) { return 1; }", "int x(void) { return 2; }")]
    public void A_second_external_definition_is_an_error(string first, string second)
        => Error(first + "int f(void) { return 0; }", second + "int g(void) { return 0; }", Main)
            .ShouldMatch(@"error: b\.c:1:\d+: error: multiple definition of 'x', first defined in 'a\.c'");

    /// <summary>But for one in a header, the same text in both: one object serves them, as it always has here.</summary>
    [Theory]
    [InlineData("int x;")]
    [InlineData("int x = 1, y[2] = { 1 };")]
    [InlineData("inline int x(void) { return 1; }")]
    public void A_header_s_external_definition_is_one(string header)
    {
        var program = Program(header + "int f(void) { return sizeof(x); }".Replace("(x)", header.StartsWith("inline", StringComparison.Ordinal) ? "(x())" : "(x)"),
            header + "int g(void) { return 0; }", Main);
        Count(program, @"static int x\b").ShouldBe(1);
    }

    [Theory]
    [InlineData("static int x(void) { return 1; } static int x(void) { return 1; }")]
    [InlineData("int x(void) { return 1; } int x(void) { return 2; }")]
    [InlineData("static int x = 1; static int x = 1;")]
    [InlineData("int x[] = { 1 }; int x[] = { 1 };")]
    public void Two_definitions_in_a_unit_are_an_error(string unit)
        => Error(unit + "int f(void) { return 0; } int g(void) { return 0; }" + Main).ShouldContain("error: redefinition of 'x'");

    /// <summary>A static that is named like a static local's field.</summary>
    [Fact]
    public void A_static_local_has_a_field_of_its_own()
    {
        var program = Program("int f(void) { static int n = 1; return n++; } int n__s0 = 5; int g(void) { return n__s0; }", Main);
        program.ShouldContain("return n__s0__1++;");
        program.ShouldContain("return n__s0;");
    }

    [Fact]
    public void The_wat_target_keeps_units_apart_too()
    {
        const string shared = "static int n; static int next(void) { return ++n; }\n";
        var wat = With([shared + "int f(void) { return next(); }", shared + "int g(void) { return next(); }", Main], paths => Compiler.EmitWat(paths));
        wat.ShouldContain("(func $next ");
        wat.ShouldContain("(func $next__2 ");
        wat.ShouldContain("call $next__2");
    }
}
