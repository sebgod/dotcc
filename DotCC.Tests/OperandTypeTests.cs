#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The types of operands (C11 6.5.2.1 to 6.5.16.2, 6.8.4, 6.8.5; GH #672): what each operator refuses, in gcc's words, what it takes,
/// and how C# is made to take it too. The rows are examples out of a table of every operator over 66 kinds of operands, in which
/// dotcc and gcc 15 agree; plain <c>=</c> is in <see cref="ConversionTests"/>. End to end in the fixtures <c>operand-kinds/</c>,
/// <c>operand-kinds-gnu/</c> and <c>int128-counts/</c>.
/// </summary>
[Collection("Console")]
public sealed class OperandTypeTests
{
    /// <summary>The C# for <paramref name="program"/>, and what compiling it writes to stderr.</summary>
    private static (string Emitted, string Warnings) Compile(string program)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-operands-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, program);
        var (prior, stderr) = (Console.Error, new StringWriter());
        Console.SetError(stderr);
        try { return (Compiler.EmitCSharp([path], emit: EmitMode.Translation, dialect: CDialect.Parse("c17")), stderr.ToString()); }
        finally
        {
            Console.SetError(prior);
            File.Delete(path);
        }
    }

    /// <summary>A function with <paramref name="statement"/> in it, and an operand of every kind.</summary>
    private static string Function(string statement) => $$"""
        struct s { int a; int bits : 5; struct { int in; }; }; union u { int i; float f; }; struct o { int a; }; struct inc; enum e { E0, E1 };
        int fn(int x); void vf(void); struct s fs(void);
        void t(int i, unsigned k, char c, double d, float f, _Bool b, enum e e, double _Complex z, int *p, const int *cp, char *q, void *v, const void *w,
               struct s *ps, struct s **pps, struct inc *px, int (*pr)[3], int (*pf)(int), enum e *pe) {
            struct s st = { 0 }; union u un = { 0 }; struct o ot = { 0 }; int a[4] = { 0 };
            {{statement}}
        }
        int main(void) { return 0; }
        """;

    /// <summary>The errors of a program, without the places they are at.</summary>
    private static string[] Errors(string program) =>
        [.. Should.Throw<CompileException>(() => Compile(program)).Message.Split('\n').Select(line => line[(line.IndexOf(": error: ", StringComparison.Ordinal) + ": error: ".Length)..])];

    // ---- the table ---------------------------------------------------------

    /// <summary>The operands of the tables below, in the order of their rows and columns.</summary>
    private static readonly string[] Kinds = ["i", "e", "b", "d", "z", "0", "p", "cp", "q", "v", "ps", "a", "pf", "fn", "st", "un", "vf()"];

    /// <summary>Every binary operator over every pair of <see cref="Kinds"/>, the left operand by the row: <c>o</c> where gcc 15.2
    /// takes the pair and <c>-</c> where it refuses it.</summary>
    [Theory]
    [InlineData("+", """
        oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooo----------- oooooo----------- oooooooooooooo---
        ooo--o----------- ooo--o----------- ooo--o----------- ooo--o----------- ooo--o----------- ooo--o-----------
        ooo--o----------- ooo--o----------- ----------------- ----------------- -----------------
        """)]
    [InlineData("-", """
        oooooo----------- oooooo----------- oooooo----------- oooooo----------- oooooo----------- oooooo-----------
        ooo--ooo---o----- ooo--ooo---o----- ooo--o--o-------- ooo--o---o------- ooo--o----o------ ooo--ooo---o-----
        ooo--o------oo--- ooo--o------oo--- ----------------- ----------------- -----------------
        """)]
    [InlineData("* /", """
        oooooo----------- oooooo----------- oooooo----------- oooooo----------- oooooo----------- oooooo-----------
        ----------------- ----------------- ----------------- ----------------- ----------------- -----------------
        ----------------- ----------------- ----------------- ----------------- -----------------
        """)]
    [InlineData("% << >> & | ^", """
        ooo--o----------- ooo--o----------- ooo--o----------- ----------------- ----------------- ooo--o-----------
        ----------------- ----------------- ----------------- ----------------- ----------------- -----------------
        ----------------- ----------------- ----------------- ----------------- -----------------
        """)]
    [InlineData("== !=", """
        oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooo----------- oooooo----------- oooooooooooooo---
        ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo---
        ooo--ooooooooo--- ooo--ooooooooo--- ----------------- ----------------- -----------------
        """)]
    [InlineData("< > <= >=", """
        oooo-ooooooooo--- oooo-ooooooooo--- oooo-ooooooooo--- oooo-o----------- ----------------- oooo-ooooooooo---
        ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo--- ooo--ooooooooo---
        ooo--ooooooooo--- ooo--ooooooooo--- ----------------- ----------------- -----------------
        """)]
    [InlineData("&& ||", """
        oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo---
        oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo--- oooooooooooooo---
        oooooooooooooo--- oooooooooooooo--- ----------------- ----------------- -----------------
        """)]
    public void A_binary_operator_takes_what_gcc_takes(string operators, string table)
    {
        foreach (var op in operators.Split(' '))
        {
            var pairs = from left in Kinds from right in Kinds select $"(void)({left} {op} {right});";
            var program = Function("\n" + string.Join('\n', pairs) + "\n");
            var first = program[..program.IndexOf("(void)(i ", StringComparison.Ordinal)].Count(c => c == '\n') + 1;
            var refused = Regex.Matches(Should.Throw<CompileException>(() => Compile(program)).Message, @"\.c:(\d+):\d+: error: ")
                .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - first).ToHashSet();
            var rows = Enumerable.Range(0, Kinds.Length).Select(row => string.Concat(Enumerable.Range(0, Kinds.Length).Select(column => refused.Contains(row * Kinds.Length + column) ? '-' : 'o')));
            rows.ShouldBe(table.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), $"the operator {op}");
        }
    }

    // ---- what is refused --------------------------------------------------

    [Theory]
    [InlineData("i = st + 1;", "+", "struct s", "int")]
    [InlineData("i = 1 + un;", "+", "int", "union u")]
    [InlineData("p = p + p;", "+", "int *", "int *")]
    [InlineData("p = p + 1.5;", "+", "int *", "double")]
    [InlineData("p = z + p;", "+", "double _Complex", "int *")]
    [InlineData("i = 1 - p;", "-", "int", "int *")]
    [InlineData("i = p - q;", "-", "int *", "char *")]
    [InlineData("i = v - p;", "-", "void *", "int *")]
    [InlineData("i = pr - p;", "-", "int (*)[3]", "int *")]
    [InlineData("i = p * 2;", "*", "int *", "int")]
    [InlineData("i = a / a;", "/", "int *", "int *")]
    [InlineData("i = d % 2;", "%", "double", "int")]
    [InlineData("i = z % 2;", "%", "double _Complex", "int")]
    [InlineData("i = k << 1.5;", "<<", "unsigned int", "double")]
    [InlineData("i = c >> f;", ">>", "int", "float")]
    [InlineData("i = d & 1;", "&", "double", "int")]
    [InlineData("i = p | 1;", "|", "int *", "int")]
    [InlineData("i = b ^ 1.0;", "^", "int", "double")]
    [InlineData("i = st == st;", "==", "struct s", "struct s")]
    [InlineData("i = p != d;", "!=", "int *", "double")]
    [InlineData("i = z == p;", "==", "double _Complex", "int *")]
    [InlineData("i = z < 1;", "<", "double _Complex", "int")]
    [InlineData("i = pf >= d;", ">=", "int (*)(int)", "double")]
    [InlineData("i = fn > st;", ">", "int (*)(int)", "struct s")]
    [InlineData("i = i && st;", "&&", "int", "struct s")]
    [InlineData("i = p || un;", "||", "int", "union u")]
    [InlineData("i <<= 1.5;", "<<", "int", "double")]
    [InlineData("d %= 2;", "%", "double", "int")]
    [InlineData("p += p;", "+", "int *", "int *")]
    [InlineData("p *= 2;", "*", "int *", "int")]
    [InlineData("p -= 1.5;", "-", "int *", "double")]
    [InlineData("st += 1;", "+", "struct s", "int")]
    [InlineData("c &= d;", "&", "int", "double")]
    public void A_binary_operator_refuses(string statement, string op, string left, string right)
        => Errors(Function(statement)).ShouldBe([$"invalid operands to binary {op} (have '{left}' and '{right}')"]);

    [Theory]
    [InlineData("i += p;", "assignment to 'int' from 'int *' makes integer from pointer without a cast")]
    [InlineData("p -= p;", "assignment to 'int *' from 'long' makes pointer from integer without a cast")]
    [InlineData("e += p;", "incompatible types when assigning to type 'enum e' from type 'int *'")]
    [InlineData("i = +p;", "wrong type argument to unary plus")]
    [InlineData("i = -st;", "wrong type argument to unary minus")]
    [InlineData("i = -a;", "wrong type argument to unary minus")]
    [InlineData("i = ~d;", "wrong type argument to bit-complement")]
    [InlineData("i = ~p;", "wrong type argument to bit-complement")]
    [InlineData("i = !st;", "wrong type argument to unary exclamation mark")]
    [InlineData("st++;", "wrong type argument to increment")]
    [InlineData("--un;", "wrong type argument to decrement")]
    [InlineData("i = *i;", "invalid type argument of unary '*' (have 'int')")]
    [InlineData("i = *st;", "invalid type argument of unary '*' (have 'struct s')")]
    [InlineData("i = i[3];", "subscripted value is neither array nor pointer nor vector")]
    [InlineData("i = fn[1];", "subscripted value is neither array nor pointer nor vector")]
    [InlineData("i = vf()[1];", "subscripted value is neither array nor pointer nor vector")]
    [InlineData("i = a[1.5];", "array subscript is not an integer")]
    [InlineData("i = d[a];", "array subscript is not an integer")]
    [InlineData("i = a[p];", "array subscript is not an integer")]
    [InlineData("i = pf[1] != 0;", "subscripted value is pointer to function")]
    [InlineData("i = i.a;", "request for member 'a' in something not a structure or union")]
    [InlineData("i = p->a;", "request for member 'a' in something not a structure or union")]
    [InlineData("i = ps.a;", "'ps' is a pointer; did you mean to use '->'?")]
    [InlineData("i = pps->a;", "'pps' is a pointer to pointer; did you mean to dereference it before applying '->' to it?")]
    [InlineData("i = st->a;", "invalid type argument of '->' (have 'struct s')")]
    [InlineData("i = st.nope;", "'struct s' has no member named 'nope'")]
    [InlineData("i = ((const struct s *)ps)->i;", "'const struct s' has no member named 'i'")]
    [InlineData("i = un.in;", "'union u' has no member named 'in'")]
    public void An_operator_refuses(string statement, string error) => Errors(Function(statement)).ShouldBe([error]);

    [Theory]
    [InlineData("if (st) i = 1;", "used struct type value where scalar is required")]
    [InlineData("if (un) i = 1; else i = 2;", "used union type value where scalar is required")]
    [InlineData("while (fs()) i = 1;", "used struct type value where scalar is required")]
    [InlineData("do i = 1; while (st);", "used struct type value where scalar is required")]
    [InlineData("for (; st; ) i = 1;", "used struct type value where scalar is required")]
    [InlineData("i = st ? 1 : 2;", "used struct type value where scalar is required")]
    [InlineData("i = st && i;", "used struct type value where scalar is required")]
    [InlineData("i = un || i;", "used union type value where scalar is required")]
    [InlineData("switch (d) { case 1: i = 1; }", "switch quantity not an integer")]
    [InlineData("switch (p) { case 1: i = 1; }", "switch quantity not an integer")]
    [InlineData("switch (st) { default: i = 1; }", "switch quantity not an integer")]
    [InlineData("i = i ? st : 1;", "type mismatch in conditional expression")]
    [InlineData("st = i ? st : ot;", "type mismatch in conditional expression")]
    [InlineData("p = i ? p : 1.5;", "type mismatch in conditional expression")]
    [InlineData("p = i ? p : q;", "pointer type mismatch in conditional expression")]
    [InlineData("p = i ? p : i;", "pointer/integer type mismatch in conditional expression")]
    [InlineData("p = i ? 1 : p;", "pointer/integer type mismatch in conditional expression")]
    public void A_tested_value_and_the_arms_of_a_conditional_are_refused(string statement, string error) => Errors(Function(statement)).ShouldBe([error]);

    [Theory]
    [InlineData("i = vf() + 1;", "void value not ignored as it ought to be")]
    [InlineData("i = 1 == *v;", "void value not ignored as it ought to be")]
    [InlineData("i = i && vf();", "void value not ignored as it ought to be")]
    [InlineData("i = vf() || i;", "void value not ignored as it ought to be")]
    [InlineData("if (vf()) i = 1;", "void value not ignored as it ought to be")]
    [InlineData("i = vf() ? 1 : 2;", "void value not ignored as it ought to be")]
    [InlineData("*vf();", "void value not ignored as it ought to be")]
    [InlineData("i = vf()->a;", "void value not ignored as it ought to be")]
    [InlineData("i = -vf();", "invalid use of void expression")]
    [InlineData("i = !vf();", "invalid use of void expression")]
    [InlineData("i += vf();", "invalid use of void expression")]
    [InlineData("i = (int)vf();", "invalid use of void expression")]
    [InlineData("vf()++;", "invalid use of void expression")]
    [InlineData("*v += 1;", "invalid use of void expression")]
    public void A_void_value_is_no_operand(string statement, string error) => Errors(Function(statement)).ShouldBe([error]);

    [Theory]
    [InlineData("i = (int)st;", "aggregate value used where an integer was expected")]
    [InlineData("d = (double)un;", "aggregate value used where a floating-point was expected")]
    [InlineData("z = (double _Complex)st;", "aggregate value used where a complex was expected")]
    [InlineData("b = (_Bool)st;", "used struct type value where scalar is required")]
    [InlineData("st = (struct s)i;", "conversion to non-scalar type requested")]
    [InlineData("st = (struct s)ot;", "conversion to non-scalar type requested")]
    [InlineData("un = (union u)d;", "cast to union type from type not present in union")]
    [InlineData("p = (int *)d;", "cannot convert to a pointer type")]
    [InlineData("v = (void *)st;", "cannot convert to a pointer type")]
    [InlineData("d = (double)p;", "pointer value used where a floating-point was expected")]
    [InlineData("z = (double _Complex)p;", "pointer value used where a complex was expected")]
    [InlineData("(int[3])i;", "cast specifies array type")]
    [InlineData("(int(int))i;", "cast specifies function type")]
    public void A_cast_refuses(string statement, string error) => Errors(Function(statement)).ShouldBe([error]);

    // ---- one mistake, one error -------------------------------------------

    [Theory]
    [InlineData("i = (st + 1) * 2 - p[(st + 1)];", 2)]
    [InlineData("i = ((p * 2)[1] + (p * 2)->a) ? (st ? 1 : 2) : 3;", 3)]
    [InlineData("(p * 2)++; (p * 2) = 3; (p * 2).a += 1;", 3)]
    [InlineData("i = nope + st; i = nope.a; nope[3] = 1; nope->a++; i = *nope ? 1 : 2;", 1)]
    [InlineData("if (st.nope) i = 1; while (-st) i = 2; switch (p * 2) { case 1: i = 3; }", 3)]
    [InlineData("i = (i, st + 1) + st; i = (i ? st : 1) + st;", 2)]
    [InlineData("int vla[st + 1]; vla[0] = 1;", 1)]
    [InlineData("i(3); i = st(3) + st; i = ps->a(3) * p;", 3)]
    public void One_mistake_is_one_error(string statement, int count) => Errors(Function(statement)).Length.ShouldBe(count);

    [Theory]
    [InlineData("int a[1.5 << 1];", "<<")]
    [InlineData("enum { A = 1.5 % 2 };", "%")]
    [InlineData("struct t { int b : 1.5 | 1; };", "|")]
    [InlineData("int g[3] = { [1.5 & 1] = 2 };", "&")]
    public void The_error_is_said_and_not_what_it_leads_to(string declaration, string op)
        => Errors(declaration + "\nint main(void) { return 0; }").ShouldBe([$"invalid operands to binary {op} (have 'double' and 'int')"]);

    [Theory]
    [InlineData("i(3);", "called object 'i' is not a function or function pointer")]
    [InlineData("ps->a(3);", "called object 'ps->a' is not a function or function pointer")]
    [InlineData("(i + 1)(3);", "called object is not a function or function pointer")]
    public void What_is_called_is_named(string statement, string error) => Errors(Function(statement)).ShouldBe([error]);

    // ---- how a message spells a type --------------------------------------

    [Theory]
    [InlineData("const int *x", "const int *")]
    [InlineData("int *const *x", "int *const *")]
    [InlineData("const char *const *volatile *x", "const char *const *volatile *")]
    [InlineData("_Atomic int *x", "_Atomic int *")]
    [InlineData("int (*x)[3]", "int (*)[3]")]
    [InlineData("int *x[3]", "int **")]
    [InlineData("int *(*x)[2][3]", "int *(*)[2][3]")]
    [InlineData("int (*x)(void)", "int (*)(void)")]
    [InlineData("void (**x)(const char *, ...)", "void (**)(const char *, ...)")]
    [InlineData("int (*(*x)(int))[3]", "int (*(*)(int))[3]")]
    [InlineData("struct o *x", "struct o *")]
    [InlineData("const union u *x", "const union u *")]
    [InlineData("enum e *x", "enum e *")]
    [InlineData("struct { int a; } *x", "struct <anonymous> *")]
    [InlineData("unsigned long long *x", "unsigned long long *")]
    [InlineData("double _Complex *x", "double _Complex *")]
    public void A_type_is_spelled_as_C_spells_it(string parameter, string spelled)
        => Errors($"struct o {{ int a; }}; union u {{ int a; }}; enum e {{ A }};\nvoid t({parameter}) {{ x * 2; }}\nint main(void) {{ return 0; }}")
            .ShouldBe([$"invalid operands to binary * (have '{spelled}' and 'int')"]);

    // ---- what is taken ----------------------------------------------------

    [Theory]
    [InlineData("i = p == 1;")]
    [InlineData("i = 1 != p;")]
    [InlineData("i = p < e;")]
    [InlineData("i = b >= pf;")]
    [InlineData("i = a <= i;")]
    public void A_pointer_beside_an_integer_is_worth_a_warning(string statement)
        => Compile(Function(statement)).Warnings.ShouldContain("comparison between pointer and integer");

    [Theory]
    [InlineData("i = p == 0; i = 0 != pf; i = p == E0; i = (void *)0 == p; i = p > cp; i = v == p; i = pf == fn; i = pf < pf;")]
    [InlineData("i = z == 1; i = !z; i = z && p; i = d ? 1 : 2; z = +z; z = -z; z++; --z; z = z * i / f;")]
    [InlineData("b++; e++; e += 1.5; b += p; b -= z; c <<= 2; d *= c; st.bits += 3; f -= k; i %= c;")]
    [InlineData("i = st.in; i = ps->in; i = (*pps)->a; i = fs().a; i = pps[0]->bits; i = (i ? st : *ps).a; i = a->nope0;", "request for member 'nope0' in something not a structure or union")]
    [InlineData("i = a[c]; i = c[a]; i = a[b]; i = a[e]; i = E1[a]; i = \"abc\"[2]; i = (i ? p : a)[1]; i = pr[1][2];")]
    [InlineData("if (p) i = 1; if (a) i = 2; if (fn) i = 3; while (z) i = 4; for (; pf; ) i = 5; do i = 6; while (b); switch (c) { case 1: i = 7; } switch (e) { case E1: i = 8; }")]
    [InlineData("i ? vf() : (void)0; i ? vf() : vf(); i ? vf() : 1; v = i ? p : v; w = i ? cp : p; p = i ? 0 : p; pf = i ? fn : 0; w = i ? pf : w; z = i ? z : 1;")]
    [InlineData("(void)st; (void)vf(); (void)*v; st = (struct s)st; un = (union u)i; un = (union u)f; un = (union u)E1; pf = (int (*)(int))v; e = (enum e)p; i = (int)z; p = (int *)e; p = (int *)(i < 2);")]
    public void The_rest_is_taken(string statements, string? error = null)
    {
        if (error is not null) { Errors(Function(statements)).ShouldBe([error]); return; }
        Compile(Function(statements)).Warnings.ShouldBeEmpty();
    }

    // ---- what C# is given -------------------------------------------------

    [Theory]
    [InlineData("if (fn) i = 1;", "if (true)")]
    [InlineData("i = !&fn;", "i = (true ? 0 : 1);")]
    [InlineData("i = fn && i;", "(true && i != 0)")]
    [InlineData("i = p == 1;", "(p == (int*)1)")]
    [InlineData("i = p != e;", "(p != (int*)(int)e)")]
    [InlineData("i = b < p;", "((int*)(int)b < p)")]
    [InlineData("i = (void *)0 <= (void *)0;", "((void*)null <= null)")]
    [InlineData("v = (void *)e;", "v = (void*)(int)e;")]
    [InlineData("v = (void *)(i > 2);", "v = (void*)(int)((CBool)(i > 2));")]
    [InlineData("e = (enum e)v;", "e = (e)(int)v;")]
    [InlineData("i = pe - p;", "(pe - (e*)p)")]
    [InlineData("p = i ? p : pe;", "p = (i != 0 ? p : (int*)pe);")]
    [InlineData("w = i ? w : fn;", "w = (i != 0 ? w : (void*)(delegate*<int, int>)&fn);")]
    [InlineData("v = i ? fn : v;", "v = (i != 0 ? (void*)(delegate*<int, int>)&fn : v);")]
    [InlineData("z = i ? z : 3;", "z = (i != 0 ? z : (System.Numerics.Complex)3);")]
    [InlineData("z = i ? e : z;", "z = (i != 0 ? (System.Numerics.Complex)(double)e : z);")]
    [InlineData("z += e;", "z += (double)e;")]
    [InlineData("z = ~z;", "z = System.Numerics.Complex.Conjugate(z);")]
    [InlineData("un = (union u)f;", "un = new u { f = f };")]
    [InlineData("st = (struct s)st;", "st = st;")]
    public void A_conversion_that_CSharp_does_not_make_is_written_out(string statement, string emitted) => Compile(Function(statement)).Emitted.ShouldContain(emitted);

    [Theory]
    [InlineData("p += wide;", "p += (long)wide;")]
    [InlineData("p = wide + p;", "p = (long)wide + p;")]
    [InlineData("p = p - wide;", "p = p - (long)wide;")]
    [InlineData("i = p[wide] + wide[p];", "p[(long)wide] + p[(long)wide]")]
    [InlineData("p = (int *)wide;", "p = (int*)(long)wide;")]
    public void A_pointer_moves_by_a_128_bit_integer_as_by_a_long(string statement, string emitted)
        => Compile($"void t(int i, int *p, __int128 wide) {{ {statement} }}\nint main(void) {{ return 0; }}").Emitted.ShouldContain(emitted);
}
