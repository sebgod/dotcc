#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What an assignment, <c>++</c> and <c>--</c> can store to, and what <c>&amp;</c> can be applied to (C11 6.3.2.1, 6.5.3.2p1; GH #666).
/// The rest is refused in gcc's words: it did not compile as C#, or ran and did something else than the program says.
/// </summary>
[Collection("Lvalues")]
public sealed class LvalueTests
{
    private static string Emit(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-store-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitCSharp(new[] { path }, emit: EmitMode.Translation, dialect: CDialect.Parse("c17")); }
        finally { File.Delete(path); }
    }

    /// <summary>A function with <paramref name="statement"/> in it, and something of every kind to store to.</summary>
    private static string Program(string statement) => """
        struct s { int a; int arr[3]; int b : 3; struct { int in; }; union { int i; float f; } u; };
        struct c { const int a; int b; }; struct cc { struct c in; int z; };
        enum e { A, B }; typedef int row[3];
        struct s f(void); struct s *ps(void); int g(void); int *pg(void); void v(void); int (*rows(void))[3]; int (*fp)(void);
        int t(int n, int par[3], row typed, struct s ap[2], const int k, void *vp, struct cc *pc) {
            int x = 1, y = 2, a[3], d[3], m[2][3], vla[n], *p = a; char str[4]; row r;
            struct s s1, s2, *q = &s1; struct c c1 = { 0 }, c2 = { 0 }; const struct s cs = { 0 }; int (*tab[2])(void) = { g, g };
            register int reg = 0; register struct s rs; register int ra[3];

        """ + statement + """

            return 0;
        }
        int main(void) { return 0; }
        """;

    [Theory]
    [InlineData("(x + 1) = 3;")]
    [InlineData("(x, y) = 3;")]
    [InlineData("(x = 2) = 3;")]
    [InlineData("x++ = 3;")]
    [InlineData("++x = 3;")]
    [InlineData("-x = 3;")]
    [InlineData("!x = 3;")]
    [InlineData("(long)x = 3;")]
    [InlineData("(int)x += 3;")]
    [InlineData("(n ? x : y) = 3;")]
    [InlineData("(n ? s1 : s2) = s1;")]
    [InlineData("n ? x : y = 3;")]
    [InlineData("n ? x : n ? y : x += 3;")]
    [InlineData("(n ? s1 : s2).a = 3;")]
    [InlineData("3 = 4;")]
    [InlineData("A = 1;")]
    [InlineData("sizeof x = 3;")]
    [InlineData("n = sizeof(3 = 4);")]
    [InlineData("n = x + 1 = 3;")]
    [InlineData("g() = 1;")]
    [InlineData("pg() = 0;")]
    [InlineData("f() = s1;")]
    [InlineData("f().a = 1;")]
    [InlineData("f().a += 1;")]
    [InlineData("f().in = 1;")]
    [InlineData("f().u.i = 1;")]
    [InlineData("(s1 = s2).a = 1;")]
    [InlineData("(x, s2).a = 1;")]
    [InlineData("g = 0;")]
    [InlineData("*g = 0;")]
    [InlineData("*fp = 0;")]
    [InlineData("**fp = g;")]
    [InlineData("*tab[0] = g;")]
    [InlineData("_Generic(x, int: x + 1, default: y) = 3;")]
    public void An_assignment_needs_an_lvalue(string statement) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain("lvalue required as left operand of assignment");

    [Theory]
    [InlineData("3++;", "increment")]
    [InlineData("++A;", "increment")]
    [InlineData("(x + 1)++;", "increment")]
    [InlineData("++x++;", "increment")]
    [InlineData("(++x)--;", "decrement")]
    [InlineData("((int)x)++;", "increment")]
    [InlineData("f().a++;", "increment")]
    [InlineData("--f().arr;", "decrement")]
    [InlineData("g++;", "increment")]
    [InlineData("(*fp)--;", "decrement")]
    [InlineData("a++;", "increment")]
    [InlineData("--a;", "decrement")]
    [InlineData("m[0]++;", "increment")]
    [InlineData("vla--;", "decrement")]
    [InlineData("q->arr++;", "increment")]
    [InlineData("\"ab\"++;", "increment")]
    public void A_step_needs_an_lvalue(string statement, string step) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain($"lvalue required as {step} operand");

    [Theory]
    [InlineData("&3;")]
    [InlineData("&A;")]
    [InlineData("&(x + 1);")]
    [InlineData("&(x, y);")]
    [InlineData("&(x = 3);")]
    [InlineData("&x++;")]
    [InlineData("&-x;")]
    [InlineData("&(int)x;")]
    [InlineData("&(n ? s1 : s2);")]
    [InlineData("&g();")]
    [InlineData("&v();")]
    [InlineData("&f();")]
    [InlineData("&f().a;")]
    [InlineData("&f().arr;")]
    [InlineData("&f().in;")]
    [InlineData("&rows();")]
    [InlineData("&(s1 = s2).u;")]
    [InlineData("n = sizeof &(x + 1);")]
    public void The_address_of_a_value_is_refused(string statement) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain("lvalue required as unary '&' operand");

    /// <summary>In C# an array is a pointer variable: <c>b = a</c> made it another name for <c>a</c>.</summary>
    [Theory]
    [InlineData("a = d;")]
    [InlineData("a = 0;")]
    [InlineData("a += 1;")]
    [InlineData("(a) = d;")]
    [InlineData("r = a;")]
    [InlineData("m = 0;")]
    [InlineData("m[0] = a;")]
    [InlineData("*m = a;")]
    [InlineData("*rows() = a;")]
    [InlineData("str = \"abc\";")]
    [InlineData("\"abc\" = str;")]
    [InlineData("s1.arr = a;")]
    [InlineData("q->arr = a;")]
    [InlineData("f().arr = a;")]
    [InlineData("ap[0].arr = a;")]
    [InlineData("vla = a;")]
    [InlineData("vla += 1;")]
    [InlineData("tab = 0;")]
    [InlineData("(int[]){ 1, 2 } = a;")]
    [InlineData("n = sizeof(a = d);")]
    [InlineData("if (a = d) x = 1;")]
    [InlineData("for (a = d; n; n--) x = 1;")]
    public void An_array_is_not_assigned(string statement) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain("assignment to expression with array type");

    [Theory]
    [InlineData("*vp = 1;", "invalid use of void expression")]
    [InlineData("*vp += 1;", "invalid use of void expression")]
    [InlineData("(*vp)++;", "invalid use of void expression")]
    [InlineData("(void)x = 1;", "invalid use of void expression")]
    [InlineData("v() = 1;", "invalid use of void expression")]
    [InlineData("&s1.b;", "cannot take address of bit-field 'b'")]
    [InlineData("&q->b;", "cannot take address of bit-field 'b'")]
    [InlineData("&(struct s){ 1 }.b;", "cannot take address of bit-field 'b'")]
    [InlineData("&reg;", "address of register variable 'reg' requested")]
    [InlineData("&rs.a;", "address of register variable 'rs' requested")]
    [InlineData("&rs.arr[1];", "address of register variable 'rs' requested")]
    [InlineData("&ra;", "address of register variable 'ra' requested")]
    [InlineData("&ra[1];", "address of register variable 'ra' requested")]
    [InlineData("&*ra;", "address of register variable 'ra' requested")]
    public void Void_bit_fields_and_register_variables_have_errors_of_their_own(string statement, string error) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain(error);

    /// <summary>A struct with a const member cannot be assigned as a whole (C11 6.3.2.1p1).</summary>
    [Theory]
    [InlineData("c1 = c2;", "assignment of read-only variable 'c1'")]
    [InlineData("*pc = *pc;", "assignment of read-only location")]
    [InlineData("pc->in = c1;", "assignment of read-only member 'in'")]
    [InlineData("pc->in.a = 1;", "assignment of read-only member 'a'")]
    [InlineData("struct { struct c in[2]; } u1, u2; u1 = u2;", "assignment of read-only variable 'u1'")]
    [InlineData("struct { const int k[2]; } u1, u2; u1 = u2;", "assignment of read-only variable 'u1'")]
    [InlineData("struct { union { const int k; int z; }; } u1, u2; u1 = u2;", "assignment of read-only variable 'u1'")]
    [InlineData("struct { const struct { int k; }; int z; } u1, u2; u1 = u2;", "assignment of read-only variable 'u1'")]
    [InlineData("struct { char *const k; } u1, u2; u1 = u2;", "assignment of read-only variable 'u1'")]
    [InlineData("cs.a = 1;", "assignment of member 'a' in read-only object")]
    [InlineData("cs.a++;", "increment of member 'a' in read-only object")]
    [InlineData("--cs.in;", "decrement of member 'in' in read-only object")]
    [InlineData("k = 1;", "assignment of read-only parameter 'k'")]
    [InlineData("(const int){ 1 } = 2;", "assignment of read-only location")]
    public void A_const_member_makes_the_struct_read_only(string statement, string error) =>
        Should.Throw<CompileException>(() => Emit(Program(statement))).Message.ShouldContain(error);

    /// <summary>One store has one error.</summary>
    [Theory]
    [InlineData("nowhere = 1;", "'nowhere' undeclared")]
    [InlineData("&nowhere;", "'nowhere' undeclared")]
    [InlineData("nowhere++;", "'nowhere' undeclared")]
    [InlineData("f().arr = a;", "assignment to expression with array type")]
    [InlineData("(const int)x = 1;", "lvalue required as left operand of assignment")]
    [InlineData("a = d = a;", "assignment to expression with array type", 2)]
    // Nor does gcc go on to what does not convert.
    [InlineData("a = 1;", "assignment to expression with array type")]
    [InlineData("vla = 1;", "assignment to expression with array type")]
    [InlineData("&x = 1;", "lvalue required as left operand of assignment")]
    [InlineData("(x + 1) = p;", "lvalue required as left operand of assignment")]
    [InlineData("*vp = 1;", "invalid use of void expression")]
    [InlineData("a += p;", "assignment to expression with array type")]
    public void A_store_has_one_error(string statement, string error, int stores = 1)
    {
        var errors = Should.Throw<CompileException>(() => Emit(Program(statement))).Message.Split(": error: ")[1..];
        errors.Length.ShouldBe(stores);
        errors.ShouldAllBe(e => e.StartsWith(error));
    }

    [Theory]
    [InlineData("(x) = 1; ((x))++; *&x = 1; *(&x) += 1; (&x)[0] = 1; 0[a] = 1;")]
    [InlineData("*p++ = 1; *(p + 1) = 1; ++*p++; (*p)--; p[x++]++; *(n ? &x : &y) = 1; *(x, p) = 1;")]
    [InlineData("par = a; par++; par += 1; typed = a; typed--; ap = &s1; ap++; a[0] = 1; vla[0] = 1; m[1][2]++; (*m)[1] = 1;")]
    [InlineData("s1 = s2; s1.u = s2.u; s1.in = 1; ((s1)).a = 1; (*q).a = 1; q[0].arr[1] = 1; *q->arr = 1; s1.b++; ps()->a = 1; *ps() = s1; ps()->b = 1;")]
    [InlineData("*pg() = 1; pg()[0]++; f().arr[0] = 1; (s1 = s2).arr[0] = 1; (*rows())[1] = 1; pc->in.b = 1; pc->z = 1; c1.b++;")]
    [InlineData("&x; &a; &m[1]; &a[1]; &*p; &*vp; &s1.arr; &s1.arr[1]; &q->u; &(s1.u.f); &vla; &\"abc\"; &\"abc\"[1]; &__func__; &f().arr[0]; &*rows();")]
    [InlineData("&g; &*g; fp = &*fp; fp = **g; *&fp = g; tab[0] = fp; *tab = fp; &tab[1]; &*tab[1]; fp = _Generic(x, int: g);")]
    [InlineData("(int){ 5 } = 3; (int){ 5 }++; &(int){ 5 }; (int[]){ 1, 2 }[0] = 3; &(int[]){ 1, 2 }; (struct s){ 1 }.a = 3; (struct s){ 1 } = s1; &(struct s){ 1 }.a;")]
    [InlineData("_Generic(x, int: x, default: y) = 3; &_Generic(x, int: x, default: y); ra[0] = 1; rs.a = 1; register int *rp = a; &rp[1];")]
    [InlineData("struct { const char *k; int *z; } u1, u2; u1 = u2; u1.k = 0; u1.k++;")]
    [InlineData("n ? x = 1 : (y = 2); y = n ? x : n ? y : 3; y = n ? x++, y : (x--, y); n ? x++, y-- : 0;")]
    public void Every_lvalue_can_be_stored_to_and_has_an_address(string statement) => Emit(Program(statement));

    /// <summary><c>&amp;*fp</c> is <c>fp</c> (C11 6.5.3.2p3), not the address of the variable.</summary>
    [Fact]
    public void The_address_of_what_a_function_pointer_points_to_is_the_pointer()
    {
        var emitted = Emit("int g(void); int main(void) { int (*fp)(void) = g; int (**pp)(void) = &fp; int (*q)(void) = &*fp; q = &**pp; return q(); }");
        emitted.ShouldContain("delegate*<int> q = fp;");
        emitted.ShouldContain("q = *pp;");
    }

    /// <summary>A compound literal is an object, which the statement stores to.</summary>
    [Fact]
    public void A_store_to_a_compound_literal_goes_through_its_address()
    {
        var emitted = Emit("struct p { int x, y; }; int main(void) { struct p o = { 1, 2 }; return ((struct p){ 3, 4 } = o).x + ((struct p){ 3, 4 }.y += 5) + ++(int){ 6 }; }");
        emitted.ShouldContain("*&__cl0 = o");
        emitted.ShouldContain("(*&__cl1).y += 5");
        emitted.ShouldContain("++*&__cl2");
    }
}
