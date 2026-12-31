#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Compatible types and their composite type (C11 6.2.7). An array of unknown size is compatible with one of any size, which
/// <c>_Generic</c> goes by, and what two declarations of one thing or the two arms of a conditional say of a type holds together
/// (GH #663). End-to-end in <c>open-arrays/</c> and <c>conditional-pointers/</c> (gcc-matched).
/// </summary>
[Collection("Console")]
public sealed class CompatibleTypeTests
{
    /// <summary>The C# for a program with the declarations <paramref name="body"/>, and what compiling it writes to
    /// stderr.</summary>
    private static (string Emitted, string Warnings) Compile(string body, WarningFlags warnings = WarningFlags.Default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-compatible-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body + "\nint main(void) { return 0; }\n");
        var (prior, stderr) = (Console.Error, new StringWriter());
        Console.SetError(stderr);
        try
        {
            var emitted = Compiler.EmitCSharp([path], emit: EmitMode.Translation, dialect: CDialect.Parse("c23"), warnings: warnings);
            return (emitted, stderr.ToString());
        }
        finally
        {
            Console.SetError(prior);
            File.Delete(path);
        }
    }

    private static string Emit(string body) => Compile(body).Emitted;

    private static string Error(string body) => Should.Throw<CompileException>(() => Emit(body)).Message;

    /// <summary>Compiles only if the constant expression <paramref name="claim"/> holds after <paramref name="declarations"/>.</summary>
    private static void Holds(string declarations, string claim) => Emit($"{declarations}\n_Static_assert({claim}, \"\");");

    // ---- _Generic ---------------------------------------------------------

    [Theory]
    [InlineData("extern int a[];", "&a", "int (*)[4]")]
    [InlineData("extern int a[][3];", "&a", "int (*)[5][3]")]
    [InlineData("extern const int a[];", "&a", "const int (*)[4]")]
    [InlineData("int a[4];", "&a", "int (*)[]")]
    [InlineData("extern int (**a)[];", "a", "int (**)[4]")]
    [InlineData("int (*a(void))[];", "a", "int (*(*)(void))[4]")]
    [InlineData("int a(int (*)[]);", "a", "int (*)(int (*)[4])")]
    [InlineData("extern int a[]; int a[4];", "&a", "int (*)[4]")]
    public void An_array_of_unknown_size_is_compatible_with_one_of_any_size(string declaration, string selector, string type)
        => Holds(declaration, $"_Generic({selector}, {type}: 1, default: 0)");

    [Theory]
    [InlineData("extern int a[];", "&a", "unsigned (*)[4]")]
    [InlineData("extern int a[];", "&a", "const int (*)[4]")]
    [InlineData("extern int a[];", "&a", "int (**)[4]")]
    [InlineData("extern int a[][3];", "&a", "int (*)[5][4]")]
    [InlineData("int (*a(void))[];", "a", "int (*(*)(int))[4]")]
    [InlineData("extern int a[]; extern int a[4];", "&a", "int (*)[3]")]
    [InlineData("int (*a(void))[]; int (*a(void))[4];", "a", "int (*(*)(void))[3]")]
    public void And_with_no_other_type(string declaration, string selector, string type)
        => Holds(declaration, $"_Generic({selector}, {type}: 0, default: 1)");

    [Theory]
    [InlineData("extern int a[];", "int (*)[3]", "int (*)[4]", "'_Generic' selector matches multiple associations")]
    [InlineData("int a[4];", "int (*)[]", "int (*)[4]", "'_Generic' specifies two compatible types")]
    public void Only_one_association_may_match(string declaration, string first, string second, string message)
        => Error($"{declaration} int n = _Generic(&a, {first}: 1, {second}: 2);").ShouldContain(message);

    // ---- what several declarations say ------------------------------------

    [Theory]
    [InlineData("extern int a[4]; extern int a[];")]
    [InlineData("extern int a[]; extern int a[4];")]
    [InlineData("extern int a[4]; int a[];")]
    [InlineData("int a[]; extern int a[4];")]
    [InlineData("int a[]; int a[4];")]
    [InlineData("int a[4]; int a[];")]
    [InlineData("int a[]; int a[] = { 1, 2, 3, 4 };")]
    [InlineData("static int a[]; static int a[4];")]
    [InlineData("typedef int T[]; T a; int a[4];")]
    public void Any_declaration_of_an_array_may_say_its_size(string declarations) => Holds(declarations, "sizeof a == 16");

    [Theory]
    [InlineData("int (*f(void))[]; int (*f(void))[4];")]
    [InlineData("int (*f(void))[4]; int (*f(void))[];")]
    [InlineData("static int b[4]; int (*f(void))[4]; int (*f(void))[] { return &b; }")]
    [InlineData("static int b[4]; int (*f(void))[] { return &b; } int (*f(void))[4];")]
    public void And_so_for_a_function(string declarations) => Holds(declarations, "sizeof *f() == 16");

    [Theory]
    [InlineData("int a[];", "int* a = Libc.GlobalArrayZeroed<int>(1);")]
    [InlineData("int a[][3];", "int* a = Libc.GlobalArrayZeroed<int>(3);")]
    [InlineData("struct s { int n; } a[];", "s* a = Libc.GlobalArrayZeroed<s>(1);")]
    public void An_array_has_one_element_if_none_says_it(string declaration, string emitted)
    {
        var (text, warnings) = Compile(declaration);
        text.ShouldContain(emitted);
        warnings.ShouldContain("array 'a' assumed to have one element");
    }

    [Theory]
    [InlineData("int a[]; int n(void) { return a[1]; } int a[4];", "int* a = Libc.GlobalArrayZeroed<int>(4);")]
    [InlineData("int a[]; int n(void) { return a[1]; } int a[] = { 7, 8 };", "int* a = Libc.GlobalArrayFrom<int>(new int[]{ 7, 8 });")]
    [InlineData("static int a[]; int n(void) { return a[1]; } static int a[4];", "int* a = Libc.GlobalArrayZeroed<int>(4);")]
    public void An_array_that_gets_its_size_later_is_defined_once(string declarations, string emitted)
    {
        var (text, warnings) = Compile(declarations);
        text.ShouldContain(emitted);
        text.Split("int* a = ").Length.ShouldBe(2);
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void Pedantic_wants_the_size_of_a_static_array()
        => Should.Throw<CompileException>(() => Compile("static int a[]; static int a[4];", WarningFlags.Default | WarningFlags.PedanticErrors))
            .Message.ShouldContain("array size missing in 'a'");

    // ---- the arms of a conditional ------------------------------------------

    private const string Objects = """
        extern int open[]; int sized[4]; int *ip; const int *cip; volatile int *vip; void *vp; const void *cvp; int **ipp;
        int function(int); int (*pointer)(int); int yes;
        """;

    [Theory]
    [InlineData("ip", "vp", "void *")]
    [InlineData("cip", "vp", "const void *")]
    [InlineData("vip", "cvp", "const volatile void *")]
    [InlineData("ipp", "vp", "void *")]
    [InlineData("ip", "cip", "const int *")]
    [InlineData("cip", "vip", "const volatile int *")]
    [InlineData("sized", "cip", "const int *")]
    [InlineData("&open", "&sized", "int (*)[4]")]
    [InlineData("function", "pointer", "int (*)(int)")]
    [InlineData("0", "ip", "int *")]
    [InlineData("(void *)0", "ip", "int *")]
    [InlineData("((void *)0)", "cip", "const int *")]
    [InlineData("nullptr", "ip", "int *")]
    [InlineData("(void *)0", "sized", "int *")]
    [InlineData("(void *)0", "function", "int (*)(int)")]
    [InlineData("0", "(void *)0", "void *")]
    [InlineData("(const void *)0", "ip", "const void *")]
    [InlineData("(void *)ip", "ip", "void *")]
    public void Both_arms_say_what_a_conditional_points_to(string one, string other, string type)
    {
        Holds(Objects, $"_Generic(yes ? {one} : {other}, {type}: 1, default: 0)");
        Holds(Objects, $"_Generic(yes ? {other} : {one}, {type}: 1, default: 0)");
    }

    [Fact]
    public void A_conditional_of_two_arrays_has_the_size_that_one_of_them_says()
    {
        Holds(Objects, "sizeof *(yes ? &open : &sized) == 16");
        Holds(Objects, "_Generic(yes ? &open : &sized, int (*)[3]: 0, default: 1)");
    }

    [Theory]
    [InlineData("int *r = yes ? ip : vp;", "int* r = (int*)((yes != 0 ? ip : vp));")]
    [InlineData("int *r = yes ? vp : ip;", "int* r = (int*)((yes != 0 ? vp : ip));")]
    [InlineData("int *r = yes ? (void *)0 : ip;", "int* r = (yes != 0 ? null : ip);")]
    public void A_void_pointer_among_the_arms_is_converted_where_it_is_stored(string declaration, string emitted)
        => Emit($"{Objects}\nint f(void) {{ {declaration} return *r; }}").ShouldContain(emitted);
}
