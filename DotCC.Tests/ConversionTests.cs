#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What converts as if by assignment (C11 6.5.16.1, GH #680): a value that is assigned, initializes something, is passed or returned.
/// Which ones C has no conversion for, in gcc's words, and what has to be taken all the same. The rows are examples out of a table of
/// every value in every place, 76,160 lines, where dotcc and gcc 15 agree but for the integer type that carries an enum, and the width of
/// <c>wchar_t</c>. End to end in the fixtures <c>conversions/</c> and <c>conversions-c90/</c>.
/// </summary>
[Collection("Console")]
public sealed class ConversionTests
{
    /// <summary>The C# for a program of these <paramref name="files"/>, and what compiling it writes to stderr.</summary>
    private static (string Emitted, string Warnings) Compile(string std, WarningFlags flags, params string[] files)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-conversions-").FullName;
        var paths = files.Select((text, i) => Path.Combine(folder, $"{(char)('a' + i)}.c")).ToArray();
        for (var i = 0; i < files.Length; i++) { File.WriteAllText(paths[i], files[i]); }
        var (prior, stderr) = (Console.Error, new StringWriter());
        Console.SetError(stderr);
        try { return (Compiler.EmitCSharp(paths, emit: EmitMode.Translation, dialect: CDialect.Parse(std), warnings: flags), stderr.ToString()); }
        finally
        {
            Console.SetError(prior);
            Directory.Delete(folder, recursive: true);
        }
    }

    private static (string Emitted, string Warnings) Compile(string program, string std = "c17", WarningFlags flags = WarningFlags.Default)
        => Compile(std, flags, program);

    private static string CompileErrors(string program, string std = "c17") => Should.Throw<CompileException>(() => Compile(program, std)).Message;

    /// <summary>The errors of a program, without the places they are at.</summary>
    private static string[] Errors(string program, string std = "c17") =>
        [.. CompileErrors(program, std).Split('\n').Select(line => line[(line.IndexOf(": error: ", StringComparison.Ordinal) + ": error: ".Length)..])];

    private static string[] Warned(string warnings) =>
        [.. warnings.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line[(line.LastIndexOf("warning: ", StringComparison.Ordinal) + "warning: ".Length)..])];

    /// <summary>One object and one function of every kind.</summary>
    private const string Kinds = """
        struct s { int a; int b; }; union u { int i; float f; }; struct o { int a; }; enum e { E0, E1 }; enum n { M = -1, N0 };
        static int i; static unsigned k; static enum e e; static enum n n; static _Bool b; static double d; static double _Complex z;
        static int *p; static const int *cp; static volatile int *vp; static const volatile int *cvp; static char *q; static void *v; static const void *w;
        static struct s st, *ps; static union u un; static struct o ot; static int a[4], (*pr)[4]; static int **pp; static int *const *pcp;
        static int fn(int x) { return x; } static void vf(void) { } static int (*pf)(int);

        """;

    private static string InFunction(string statements) => $"{Kinds}static void t(void) {{ {statements} }}\nint main(void) {{ t(); return 0; }}\n";

    // ---- the table ---------------------------------------------------------

    private static readonly string[] Values = ["i", "e", "b", "d", "z", "0", "p", "cp", "q", "v", "ps", "a", "pf", "fn", "st", "un", "vf()"];

    /// <summary>The places by the type each one has, as a declarator around <c>@</c>, and what gcc 15.2 makes of each of
    /// <see cref="Values"/> there: taken (<c>o</c>), taken with a warning (<c>w</c>) or refused (<c>-</c>).</summary>
    private static readonly (string Type, string Row)[] Places =
    [
        ("int @", "oooooo-----------"), ("enum e @", "oooooo-----------"), ("_Bool @", "oooooooooooooo---"), ("double @", "oooooo-----------"),
        ("double _Complex @", "oooooo-----------"), ("int *@", "-----oow-o-o-----"), ("const int *@", "-----ooo-o-o-----"), ("char *@", "-----o--oo-------"),
        ("void *@", "-----oowoooooo---"), ("const void *@", "-----ooooooooo---"), ("struct s *@", "-----o---oo------"), ("int (*@)(int)", "-----o---o--oo---"),
        ("struct s @", "--------------o--"), ("union u @", "---------------o-"),
    ];

    [Theory]
    [InlineData("static void t@(void) { T(x); x = V; }")]
    [InlineData("static void t@(void) { T(x) = V; }")]
    [InlineData("static void T@(T(x)); static void t@(void) { T@(V); } static void T@(T(x)) { }")]
    [InlineData("static T(t@(void)) { return V; }")]
    // A member of a struct would take a number for its own first member (C11 6.7.9p20), so only the others.
    [InlineData("static void t@(void) { struct { int first; T(m); } x = { 1, V }; }")]
    [InlineData("static void t@(void) { T(x[2]) = { [1] = V }; }")]
    [InlineData("static void t@(void) { (void)(T()){ V }; }")]
    public void Every_place_takes_what_gcc_takes(string form)
    {
        var inside = form.Contains("struct {", StringComparison.Ordinal) || form.Contains("x[2]", StringComparison.Ordinal) || form.Contains("T()", StringComparison.Ordinal);
        var places = inside ? Places.Where(p => !p.Type.EndsWith("s @", StringComparison.Ordinal) && !p.Type.EndsWith("u @", StringComparison.Ordinal)).ToArray() : Places;
        string Line(int place, int value)
        {
            var text = Regex.Replace(form, @"T\(((?:[^()]|\((?:[^()]|\([^()]*\))*\))*)\)", m => places[place].Type.Replace("@", m.Groups[1].Value, StringComparison.Ordinal));
            return text.Replace("@", $"{place}_{value}", StringComparison.Ordinal).Replace("V", Values[value], StringComparison.Ordinal);
        }
        HashSet<int> Lines(string text) => [.. Regex.Matches(text, @"a\.c:(\d+):\d+: ").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - Kinds.Count(c => c == '\n') - 1)];
        string Program(Func<int, bool> with) => Kinds + string.Concat(Enumerable.Range(0, places.Length * Values.Length).Select(at => (with(at) ? Line(at / Values.Length, at % Values.Length) : "") + "\n")) + "int main(void) { return 0; }\n";

        var refused = Lines(CompileErrors(Program(_ => true)));
        var warned = Lines(Compile(Program(at => !refused.Contains(at))).Warnings);
        var rows = Enumerable.Range(0, places.Length).Select(place => string.Concat(Enumerable.Range(0, Values.Length).Select(value => place * Values.Length + value).Select(at => refused.Contains(at) ? '-' : warned.Contains(at) ? 'w' : 'o')));
        rows.ShouldBe(places.Select(p => p.Row), form);
    }

    // ---- the words ---------------------------------------------------------

    [Theory]
    [InlineData("p = 5;", "assignment to 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("i = p;", "assignment to 'int' from 'int *' makes integer from pointer without a cast")]
    [InlineData("p = q;", "assignment to 'int *' from incompatible pointer type 'char *'")]
    [InlineData("pp = pcp; cp = d;", "assignment discards 'const' qualifier from pointer target type", "incompatible types when assigning to type 'const int *' from type 'double'")]
    [InlineData("st = ot;", "incompatible types when assigning to type 'struct s' from type 'struct o'")]
    [InlineData("i = st;", "incompatible types when assigning to type 'int' from type 'struct s'")]
    [InlineData("e = p;", "incompatible types when assigning to type 'enum e' from type 'int *'")]
    [InlineData("i = vf();", "invalid use of void expression")]
    [InlineData("int *x = i;", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("int *x = E1;", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("int x = fn;", "initialization of 'int' from 'int (*)(int)' makes integer from pointer without a cast")]
    [InlineData("int *x = pr;", "initialization of 'int *' from incompatible pointer type 'int (*)[4]'")]
    [InlineData("const int **x = pp;", "initialization of 'const int **' from incompatible pointer type 'int **'")]
    [InlineData("double x = st;", "incompatible types when initializing type 'double' using type 'struct s'")]
    [InlineData("struct s x = i;", "invalid initializer")]
    [InlineData("struct s x = vf();", "invalid initializer")]
    [InlineData("int x[2] = 5;", "invalid initializer")]
    [InlineData("int x = vf();", "void value not ignored as it ought to be")]
    [InlineData("int x[2] = { p };", "initialization of 'int' from 'int *' makes integer from pointer without a cast")]
    [InlineData("struct { int *m; } x = { .m = 7 };", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("struct { struct s in; } x = { un };", "incompatible types when initializing type 'int' using type 'union u'")]
    [InlineData("p = (int *){ 5 };", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("static int *x = 1;", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("i = fn(p);", "passing argument 1 of 'fn' makes integer from pointer without a cast")]
    [InlineData("i = pf(st);", "incompatible type for argument 1 of 'pf'")]
    [InlineData("struct { int (*f)(int, int *); } x = { 0 }; x.f(1, q);", "passing argument 2 of 'x.f' from incompatible pointer type")]
    [InlineData("i = fn(vf());", "invalid use of void expression")]
    public void A_value_that_does_not_convert_is_refused(string statements, params string[] messages)
    {
        var errors = messages.Where(m => !m.Contains("discards", StringComparison.Ordinal)).ToArray();
        Errors(InFunction(statements)).ShouldBe(errors);
    }

    /// <summary>C11's generic functions on an atomic object, whose value gcc's macros initialize one of its type with (7.17.7).</summary>
    [Theory]
    [InlineData("atomic_store(&ap, 5);", "initialization of 'int *' from 'int' makes pointer from integer without a cast")]
    [InlineData("atomic_init(&ai, p);", "initialization of 'int' from 'int *' makes integer from pointer without a cast")]
    [InlineData("p = atomic_exchange_explicit(&ap, q, memory_order_relaxed);", "initialization of 'int *' from incompatible pointer type 'char *'")]
    [InlineData("int seen = 0; b = atomic_compare_exchange_strong(&ai, &seen, st);", "incompatible types when initializing type 'int' using type 'struct s'")]
    [InlineData("p = atomic_load(&ai);", "assignment to 'int *' from 'int' makes pointer from integer without a cast")]
    public void A_value_stored_into_an_atomic_object_has_to_convert(string statements, string message)
        => Errors("#include <stdatomic.h>\n" + InFunction("static _Atomic int ai; static int *_Atomic ap; " + statements)).ShouldBe([message]);

    [Theory]
    [InlineData("int *", "i", "returning 'int' from a function with return type 'int *' makes pointer from integer without a cast")]
    [InlineData("int", "p", "returning 'int *' from a function with return type 'int' makes integer from pointer without a cast")]
    [InlineData("char *", "p", "returning 'int *' from a function with incompatible return type 'char *'")]
    [InlineData("int", "st", "incompatible types when returning type 'struct s' but 'int' was expected")]
    [InlineData("struct s", "ot", "incompatible types when returning type 'struct o' but 'struct s' was expected")]
    [InlineData("int", "vf()", "void value not ignored as it ought to be")]
    [InlineData("int", "", "'return' with no value, in function returning non-void")]
    [InlineData("void", "1", "'return' with a value, in function returning void")]
    public void A_return_has_to_fit_its_function(string type, string value, string message)
        => Errors($"{Kinds}static {type} t(void) {{ return {value}; }}\nint main(void) {{ t(); return 0; }}\n").ShouldBe([message]);

    [Theory]
    [InlineData("p = cp;", "assignment discards 'const' qualifier from pointer target type")]
    [InlineData("p = vp;", "assignment discards 'volatile' qualifier from pointer target type")]
    [InlineData("cp = cvp;", "assignment discards 'volatile' qualifier from pointer target type")]
    [InlineData("int *x = cvp;", "initialization discards 'const volatile' qualifier from pointer target type")]
    [InlineData("v = w;", "assignment discards 'const' qualifier from pointer target type")]
    [InlineData("pp = pcp;", "assignment discards 'const' qualifier from pointer target type")]
    // A cast to a pointer to `const` is no excuse for losing that again.
    [InlineData("p = (const int *)v;", "assignment discards 'const' qualifier from pointer target type")]
    public void A_qualifier_that_is_lost_is_a_warning(string statements, string message)
        => Warned(Compile(InFunction(statements)).Warnings).ShouldBe([message]);

    [Theory]
    [InlineData("cvp = p; cp = p; vp = p; w = cp; w = v; pcp = pp;")]
    [InlineData("p = (int *)cp; p = (void *)cp;")]
    // GNU C has an object pointer become one to a function, whatever qualifiers it has.
    [InlineData("pf = v; pf = w; v = pf; v = fn;")]
    public void Nothing_is_said_where_no_qualifier_is_lost(string statements)
        => Compile(InFunction(statements)).Warnings.ShouldBeEmpty();

    // ---- what is taken -------------------------------------------------------

    [Theory]
    // A null pointer constant is any integer constant expression with the value 0 (C11 6.3.2.3p3).
    [InlineData("p = 0; p = 0L; p = '\\0'; p = 1 - 1; p = (int)0; p = E0; p = (void *)0; pf = 0; pf = (void *)0; int *x[2] = { 0, E0 };")]
    [InlineData("b = p; b = pf; b = a; b = fn; _Bool x = q;")]
    [InlineData("p = v; v = p; q = v; ps = v; w = ps; pp = v; pr = v;")]
    [InlineData("unsigned char *x = \"text\"; signed char *y = q; k = 1; unsigned *o = p; p = &k; long l = 0; unsigned long *ul = &l;")]
    [InlineData("int *x = &n; enum n *y = p; unsigned *o = &e; enum e *g = &k;")]
    // The array of unknown size goes with each, and a row with the pointer to it.
    [InlineData("int m[2][4]; pr = m; pr = &a; int (*open)[] = &a; pr = open; p = m[1]; const int (*rows)[4] = m;")]
    // Neither a parameter's qualifiers nor those of what is returned count (C11 6.7.6.3p15).
    [InlineData("int (*x)(const int) = fn; pf = x; const int (*y)(int) = fn; int (*g)(enum n) = fn; enum n (*h)(int) = fn;")]
    [InlineData("int (*x)() = fn; pf = x; void (*y)() = vf; int (*none)(void) = 0; x = none;")]
    [InlineData("struct s x = st; x = st; struct s y[2] = { st, { 1, 2 } }; union u g = un; struct { struct s in; int after; } w2 = { st, 3 }, w3 = { 1, 2, 3 };")]
    [InlineData("static _Atomic int ai; static int *_Atomic ap; atomic_store(&ap, 0); atomic_store(&ap, v); atomic_store(&ai, 2.5); p = atomic_exchange(&ap, a);")]
    [InlineData("z = i; d = z; i = d; k = -1; e = 1; i = e; b = d; float f = 1e9; short h = k; char c = 'x' + 256 * 0;")]
    public void What_gcc_takes_is_taken(string statements) => Compile("#include <stdatomic.h>\n" + InFunction(statements)).Warnings.ShouldBeEmpty();

    /// <summary>A file is compiled alone: what another one says of the same function does not count in it.</summary>
    [Fact]
    public void A_call_is_checked_against_the_declaration_in_its_own_file()
    {
        var (emitted, warnings) = Compile("c17", WarningFlags.Default,
            "struct s { int a; };\nint take(struct s *p) { return p->a; }\nchar *give(void) { return 0; }\n",
            "int take(void *p);\nstruct t { int a; };\nchar *give(void);\nint use(void *p) { struct t t = { 3 }; return take(&t) + take(p) + (give() == 0); }\n",
            "int use(void *p);\nint main(void) { int x = 4; return use(&x); }\n");
        warnings.ShouldBeEmpty();
        emitted.ShouldContain("take((s*)&t)");
    }

    // ---- calls -------------------------------------------------------------

    [Theory]
    [InlineData("fn();", "too few arguments to function 'fn'; expected 1, have 0")]
    [InlineData("fn(1, 2);", "too many arguments to function 'fn'; expected 1, have 2")]
    [InlineData("vf(1);", "too many arguments to function 'vf'; expected 0, have 1")]
    [InlineData("pf();", "too few arguments to function 'pf'; expected 1, have 0")]
    [InlineData("(*pf)(1, 2);", "too many arguments to function 'pf'; expected 1, have 2")]
    [InlineData("int va(int, int, ...); va(1);", "too few arguments to function 'va'; expected at least 2, have 1")]
    public void A_prototype_says_how_many_arguments_there_are(string statements, string message)
        => Errors(InFunction(statements)).ShouldBe([message]);

    /// <summary>From C23 on <c>int f();</c> is <c>int f(void);</c>. Before, every call is taken (<see cref="NoPrototypeTests"/>).</summary>
    [Fact]
    public void In_C23_empty_parentheses_are_a_prototype()
    {
        const string program = "int f();\nstatic int sum(int a, double b) { return a + (int)b; }\nint main(void) { int (*q)() = sum; return q(1, 2.0) + f(3, 4); }\nint f(int a, int b) { return a - b; }\n";
        Compile(program).Warnings.ShouldBeEmpty();
        Errors(program, "c23").ShouldBe([
            "initialization of 'int (*)(void)' from incompatible pointer type 'int (*)(int, double)'",
            "too many arguments to function 'q'; expected 0, have 2",
            "too many arguments to function 'f'; expected 0, have 2"]);
    }

    [Theory]
    // A `char` or a `float` arrives promoted, so a function that takes one cannot be called without its prototype (C11 6.7.6.3p15).
    [InlineData("static int f(char x) { return x; }", "int (*)(char)")]
    [InlineData("static int f(float x) { return x; }", "int (*)(float)")]
    [InlineData("static int f(int x, ...) { return x; }", "int (*)(int, ...)")]
    [InlineData("static long f(int x) { return x; }", "long (*)(int)")]
    public void Not_every_function_goes_without_its_prototype(string function, string type)
        => Errors($"{function}\nint main(void) {{ int (*q)() = f; return q != 0; }}\n").ShouldBe([$"initialization of 'int (*)()' from incompatible pointer type '{type}'"]);

    // ---- return --------------------------------------------------------------

    [Fact]
    public void A_function_without_a_value_returns_the_call_of_another()
    {
        var emitted = Compile("static int n;\nstatic void g(void) { n++; }\nstatic void f(int x) { if (x) return g(); return (void)x; }\nint main(void) { f(1); return n; }\n").Emitted;
        emitted.ShouldContain("g();\n");
        emitted.ShouldNotContain("return g()");
    }

    // ---- C90 and -fpermissive --------------------------------------------------

    private const string Old = """
        static int first(int *p) { return *p; }
        static int *at(long x) { return x; }
        static int none(int x) { if (x) return x; return; }
        static void some(int x) { return x; }
        int main(void) { static int a[2]; int *p; long l; char *q; p = a; l = p; p = l; q = a; some(none(1)); return first(l) + first(q) + *at(l); }

        """;

    /// <summary>gcc's warnings for these in C90, where compilers took all of it.</summary>
    private static readonly string[] OldWarnings =
    [
        "returning 'long' from a function with return type 'int *' makes pointer from integer without a cast",
        "'return' with a value, in function returning void",
        "assignment to 'long' from 'int *' makes integer from pointer without a cast",
        "assignment to 'int *' from 'long' makes pointer from integer without a cast",
        "assignment to 'char *' from incompatible pointer type 'int *'",
        "passing argument 1 of 'first' makes pointer from integer without a cast",
        "passing argument 1 of 'first' from incompatible pointer type",
    ];

    [Fact]
    public void C90_warns_of_a_missing_cast_and_makes_it()
    {
        var (emitted, warnings) = Compile(Old, "c90");
        Warned(warnings).ShouldBe(OldWarnings);
        emitted.ShouldContain("l = (long)p;");
        emitted.ShouldContain("p = (int*)l;");
        emitted.ShouldContain("q = (byte*)a__s0;");
        emitted.ShouldContain("return (int*)x;");
        emitted.ShouldContain("return default(int);");
    }

    /// <summary><c>return;</c> in a function with a value is C90, and no later standard's.</summary>
    [Fact]
    public void Permissive_does_so_for_a_later_standard()
    {
        string[] expected = [OldWarnings[0], "'return' with no value, in function returning non-void", .. OldWarnings[1..]];
        Warned(Compile(Old, "c17", WarningFlags.Default | WarningFlags.Permissive).Warnings).ShouldBe(expected);
        Errors(Old).ShouldBe(expected);
    }

    [Theory]
    [InlineData("i = st;", "incompatible types when assigning to type 'int' from type 'struct s'")]
    [InlineData("i = vf();", "invalid use of void expression")]
    [InlineData("fn();", "too few arguments to function 'fn'; expected 1, have 0")]
    public void What_no_compiler_took_is_an_error_in_C90_too(string statements, string message)
        => Errors("struct s { int a; }; static struct s st; static int i; static int fn(int x) { return x; } static void vf(void) { }\n"
            + $"int main(void) {{ {statements} return 0; }}\n", "c90").ShouldBe([message]);
}
