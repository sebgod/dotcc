#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using DotCC.Ir;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A pointer where C has another type for what it leads to and takes it without a cast (GH #686): to an enum beside one to the integer
/// that carries it (C11 6.7.2.2p4), a function that takes or returns one, and to an integer of the other signedness. C# has a type of
/// its own for each, so it gets the cast written out. End to end in the fixtures <c>enum-pointers/</c>, <c>enum-between-files/</c>,
/// <c>pointer-signedness/</c> and <c>enum-generic/</c>.
/// </summary>
public sealed class PointerConversionTests
{
    private const string Prelude = """
        enum e { M = -1, A, B };
        enum p { PA, PB };
        struct holder { int *i; unsigned *u; enum e several[3]; };
        static enum e x;
        static int i;
        static int twice(enum e v) { return 2 * v; }
        static int thrice(int v) { return 3 * v; }

        """;

    private static string With(string source, Func<string, string> compile)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-ptrconv-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, Prelude + source);
        try { return compile(path); }
        finally { File.Delete(path); }
    }

    private static string Emit(string source) => With(source, path => Compiler.EmitCSharp(new[] { path }));

    /// <summary>The C# of a function that declares one object of each kind and then has <paramref name="statements"/>.</summary>
    private static string Body(string statements)
        => Emit($"int main(void) {{ enum e x = A, a[3], m[2][3]; enum p y = PA; int i = 0, *pi = &i; {statements} return 0; }}\n");

    [Theory]
    [InlineData("int *q = &x;", "int* q = (int*)&x;")]
    [InlineData("int *q = a;", "int* q = (int*)a;")]
    [InlineData("int *q = a + 1;", "int* q = (int*)(a + 1);")]
    [InlineData("int *q = m[1];", "int* q = (int*)(m + 1 * 3);")]
    [InlineData("enum e *q = &i;", "e* q = (e*)&i;")]
    [InlineData("enum e *q = &x; int **qq = &q;", "int** qq = (int**)&q;")]
    [InlineData("unsigned *q = &i;", "uint* q = (uint*)&i;")]
    [InlineData("const unsigned *q = pi;", "uint* q = (uint*)pi;")]
    [InlineData("unsigned *q = &y;", "uint* q = (uint*)&y;")]
    [InlineData("char c[2]; unsigned char *q = c; signed char *s = c;", "sbyte* s = (sbyte*)c;")]
    // To C# a `char` and an `unsigned char` are one type, and so are `long` and `long long`.
    [InlineData("char c[2]; unsigned char *q = c;", "byte* q = c;")]
    [InlineData("struct holder h = { &x, &i };", "i = (int*)&x, u = (uint*)&i")]
    [InlineData("struct holder h; h.u = &i;", "h.u = (uint*)&i;")]
    [InlineData("struct holder h, *ph = &h; int *q = ph->several;", "int* q = (int*)((byte*)ph + 16);")]
    [InlineData("int (*f)(int) = twice;", "delegate*<int, int> f = (delegate*<int, int>)(delegate*<e, int>)&twice;")]
    [InlineData("int (*f)(enum e) = &thrice;", "delegate*<e, int> f = (delegate*<e, int>)(delegate*<int, int>)&thrice;")]
    [InlineData("int (*f)(int) = thrice;", "delegate*<int, int> f = &thrice;")]
    [InlineData("int (*f)(int); f = i ? twice : thrice;", "(delegate*<e, int>)(&twice) : (delegate*<e, int>)(delegate*<int, int>)&thrice")]
    [InlineData("int (*f)(int); f = (i++, twice);", "f = (delegate*<int, int>)(delegate*<e, int>)&twice;")]
    public void A_pointer_to_what_is_another_type_to_CSharp_is_cast(string statements, string expected)
        => Body(statements).ShouldContain(expected);

    [Theory]
    [InlineData("static void f(int *q) { *q = 1; }\nint main(void) { f(&x); return 0; }", "f((int*)(e*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref x));")]
    [InlineData("static int *f(void) { return &x; }\nint main(void) { return *f(); }", "return (int*)(e*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref x);")]
    [InlineData("static int f(int (*g)(int)) { return g(1); }\nint main(void) { return f(twice); }", "f((delegate*<int, int>)(delegate*<e, int>)&twice)")]
    [InlineData("static int *q = &x;\nint main(void) { return *q; }", "q = (int*)(e*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref x);")]
    [InlineData("static int (*t[2])(int) = { twice, thrice };\nint main(void) { return t[0](1); }", "{ (delegate*<int, int>)(delegate*<e, int>)&twice, &thrice }")]
    public void So_it_is_as_an_argument_a_result_and_in_a_static_initializer(string program, string expected)
        => Emit(program + "\n").ShouldContain(expected);

    /// <summary>What one file declares with an enum and another defines with an integer, or the reverse: what a function takes and
    /// returns, the function itself, and an object.</summary>
    [Theory]
    [InlineData("int f(enum e v);", "return f(x);", "int f(int v) { return v; }", "return f((int)x);")]
    [InlineData("int f(int v);", "return f(i);", "enum e { M = -1, A, B }; int f(enum e v) { return v; }", "return f((e)(i));")]
    [InlineData("void f(enum e *v);", "f(&x); return 0;", "void f(int *v) { *v = 1; }", "f((int*)&x);")]
    [InlineData("enum e f(void);", "x = f(); return x;", "int f(void) { return 1; }", "x = (e)f();")]
    [InlineData("enum e f(void);", "f(); return 0;", "int f(void) { return 1; }", "        f();")]
    [InlineData("int f(enum e v);", "int (*q)(enum e) = f; return q(x);", "int f(int v) { return v; }", "delegate*<e, int> q = (delegate*<e, int>)(delegate*<int, int>)&f;")]
    [InlineData("extern enum e o;", "x = o; return x;", "int o = 1;", "x = System.Runtime.CompilerServices.Unsafe.As<int, e>(ref o);")]
    [InlineData("extern enum e o[2];", "x = o[1]; return x;", "int o[2] = { 1, 2 };", "x = ((e*)o)[1];")]
    public void An_enum_and_an_integer_go_together_between_files(string declaration, string body, string other, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-ptrconv-").FullName;
        string[] files = [$"enum e {{ M = -1, A, B }};\n{declaration}\nint main(void) {{ enum e x = A; int i = 0; enum e *at = &x; i = *at; {body} }}\n", other + "\n"];
        try
        {
            var paths = files.Select((text, i) => { var path = Path.Combine(folder, $"{i}.c"); File.WriteAllText(path, text); return path; }).ToArray();
            Compiler.EmitCSharp(paths).ShouldContain(expected);
            Compiler.EmitWat(paths).ShouldContain("(module");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    // gcc carries an enum by `unsigned int`, or by `int` if an enumerator is negative.
    [InlineData("&x", "int *", true)]
    [InlineData("&x", "unsigned *", false)]
    [InlineData("&y", "unsigned *", true)]
    [InlineData("&y", "int *", false)]
    [InlineData("a", "int *", true)]
    [InlineData("&a", "int (*)[3]", true)]
    [InlineData("twice", "int (*)(int)", true)]
    [InlineData("x", "int", true)]
    [InlineData("y", "unsigned", true)]
    [InlineData("y", "int", false)]
    // An enumerator is an `int`.
    [InlineData("PA", "int", true)]
    [InlineData("PA", "unsigned", false)]
    [InlineData("(0, PA)", "int", true)]
    // The pointee's qualifiers have to be the same.
    [InlineData("(const enum e *)&x", "int *", false)]
    [InlineData("(const enum e *)&x", "const int *", true)]
    public void Generic_takes_an_enum_for_the_integer_that_gcc_carries_it_by(string expression, string type, bool chosen)
        => Body($"int chosen = _Generic({expression}, {type}: 111, default: 222);").ShouldContain($"int chosen = {(chosen ? 111 : 222)};");

    /// <summary>The same with the enum as the association's type, which is spelled by a typedef (GH #686).</summary>
    [Theory]
    [InlineData("1", "negative", true)]
    [InlineData("1", "positive", false)]
    [InlineData("1u", "positive", true)]
    [InlineData("&i", "negative *", true)]
    [InlineData("&i", "positive *", false)]
    [InlineData("x", "positive", false)]
    public void Generic_takes_an_integer_for_an_enum_that_gcc_carries_by_it(string expression, string type, bool chosen)
        => Emit($"typedef enum e negative; typedef enum p positive;\nint main(void) {{ int chosen = _Generic({expression}, {type}: 111, default: 222); return chosen; }}\n")
            .ShouldContain($"int chosen = {(chosen ? 111 : 222)};");

    [Fact]
    public void Where_no_association_is_left_an_enum_is_an_int()
        => Body("int chosen = _Generic(y, int: 111, double: 222);").ShouldContain("int chosen = 111;");

    [Theory]
    [InlineData("negative: 1, int: 2", true)]
    [InlineData("negative *: 1, int *: 2", true)]
    [InlineData("positive: 1, unsigned: 2", true)]
    [InlineData("positive: 1, int: 2, default: 3", false)]
    [InlineData("negative: 1, positive: 2, default: 3", false)]
    public void Two_associations_of_compatible_types_are_refused(string associations, bool refused)
    {
        string Compile() => Emit($"typedef enum e negative; typedef enum p positive;\nint main(void) {{ return _Generic(1.0, {associations}, double: 4); }}\n");
        if (refused) { Should.Throw<CompileException>(Compile).Message.ShouldContain("'_Generic' specifies two compatible types"); }
        else { Compile().ShouldContain("return 4;"); }
    }

    [Fact]
    public void Two_enums_are_not_compatible_for_being_one_integer()
    {
        var (one, other) = (new CType.Enum("one", CType.Int), new CType.Enum("other", CType.Int));
        static bool Carries(CType.Enum e, CType type) => type.Equals(e.Underlying);
        one.IsCompatibleWith(CType.Int).ShouldBeFalse();
        one.IsCompatibleWith(CType.Int, Carries).ShouldBeTrue();
        CType.Int.IsCompatibleWith(one, Carries).ShouldBeTrue();
        new CType.Pointer(one).IsCompatibleWith(new CType.Pointer(CType.Int), Carries).ShouldBeTrue();
        new CType.Pointer(one.WithQuals(TypeQual.Const)).IsCompatibleWith(new CType.Pointer(CType.Int), Carries).ShouldBeFalse();
        one.IsCompatibleWith(other, Carries).ShouldBeFalse();
        one.IsCompatibleWith(CType.UInt, Carries).ShouldBeFalse();
    }

    /// <summary>In wasm a pointer is a number, and needs no cast.</summary>
    [Fact]
    public void The_wasm_target_takes_them_too()
        => With("static int read(int *q) { return *q; }\nint main(void) { x = B; int (*f)(int) = twice; return read(&x) + f(3); }\n", path => Compiler.EmitWat(new[] { path }))
            .ShouldContain("call_indirect");
}
