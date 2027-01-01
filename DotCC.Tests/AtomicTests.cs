#nullable enable

using System;
using System.IO;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for the C11 <c>_Atomic</c> type-specifier (phase A1). An atomic
/// lvalue of eligible scalar type reads/writes through the seq-cst
/// <c>Atomic.*</c> helpers (Interlocked-backed). The named <c>&lt;stdatomic.h&gt;</c>
/// functions are phase A2. End-to-end behaviour is in the <c>atomic-counter/</c>
/// functional fixture.
/// </summary>
[Collection("Runtime")]
public sealed class AtomicTests
{
    private static string WriteTemp(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-atom-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        return path;
    }

    [Fact]
    public void atomic_load_and_store()
    {
        var src = WriteTemp("""
            int main(void) { _Atomic int x = 0; x = 5; return x; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int x = 0");                 // init is a plain store (non-atomic)
            emitted.ShouldContain("Atomic.Store<int>(ref x, 5)");
            emitted.ShouldContain("Atomic.Load<int>(ref x)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_compound_assign_uses_fetch_helper()
    {
        var src = WriteTemp("""
            int main(void) { _Atomic int x = 0; x += 3; return x; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // `x += 3` yields the NEW value → AddFetch.
            emitted.ShouldContain("Atomic.AddFetch<int>(ref x, 3)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_post_increment_is_fetch_add()
    {
        var src = WriteTemp("""
            int main(void) { _Atomic int x = 0; int old = x++; return old; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // post-inc yields the OLD value → FetchAdd.
            emitted.ShouldContain("Atomic.FetchAdd<int>(ref x, 1)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_paren_form_and_bitwise_or()
    {
        var src = WriteTemp("""
            int main(void) { _Atomic(unsigned) m = 0; m |= 4u; return (int)m; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("uint m = 0");
            emitted.ShouldContain("Atomic.OrFetch<uint>(ref m, 4u)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_struct_member_through_pointer()
    {
        var src = WriteTemp("""
            struct S { _Atomic long hits; int other; };
            static void add(struct S *s, long n) { s->hits += n; }
            int main(void) { struct S s; s.hits = 0; s.other = 0; add(&s, 4); return (int)s.hits; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Atomic.AddFetch<long>(ref s->hits, n)");
            emitted.ShouldContain("Atomic.Store<long>(ref s.hits, 0)");
            emitted.ShouldContain("Atomic.Load<long>(ref s.hits)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_is_c11_gated_under_pedantic()
    {
        var src = WriteTemp("""
            int main(void) { _Atomic int x = 0; return x; }
            """);
        try
        {
            var ex = Should.Throw<CompileException>(() =>
                Compiler.EmitCSharp(new[] { src }, dialect: CDialect.Parse("c99"), warnings: WarningFlags.Default | WarningFlags.PedanticErrors));
            ex.Message.ShouldContain("_Atomic");
            ex.Message.ShouldContain("C11");
        }
        finally { File.Delete(src); }
    }

    // ---- <stdatomic.h> generic functions (phase A2) -----------------------

    [Fact]
    public void stdatomic_functions_lower_onto_Atomic_helpers()
    {
        var src = WriteTemp("""
            #include <stdatomic.h>
            int main(void) {
                atomic_int x;
                atomic_init(&x, 1);
                int a = atomic_load(&x);
                atomic_store(&x, 9);
                int b = atomic_fetch_add(&x, 2);
                int c = atomic_exchange(&x, 4);
                return a + b + c;
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Atomic.Load<int>(ref x)");
            emitted.ShouldContain("Atomic.Store<int>(ref x, 9)");
            emitted.ShouldContain("Atomic.FetchAdd<int>(ref x, 2)");
            emitted.ShouldContain("Atomic.Exchange<int>(ref x, 4)");
            // atomic_init is a plain (non-atomic) store.
            emitted.ShouldContain(" x = 1;");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void compare_exchange_returns_cbool_and_explicit_ignores_order()
    {
        var src = WriteTemp("""
            #include <stdatomic.h>
            int main(void) {
                atomic_int x; atomic_store(&x, 1);
                int e = 1;
                _Bool ok = atomic_compare_exchange_strong_explicit(
                    &x, &e, 2, memory_order_seq_cst, memory_order_relaxed);
                return ok;
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // _explicit stripped, the two memory_order args ignored; expected is a ref.
            emitted.ShouldContain("(CBool)(Atomic.CompareExchange<int>(ref x, ref e, 2))");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_flag_and_fences()
    {
        var src = WriteTemp("""
            #include <stdatomic.h>
            int main(void) {
                atomic_flag f = ATOMIC_FLAG_INIT;
                _Bool was = atomic_flag_test_and_set(&f);
                atomic_flag_clear(&f);
                atomic_thread_fence(memory_order_seq_cst);
                return was;
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("(CBool)(Atomic.Exchange<int>(ref f, 1) != 0)");
            emitted.ShouldContain("Atomic.Store<int>(ref f, 0)");
            emitted.ShouldContain("Atomic.ThreadFence()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void narrow_stdatomic_objects_are_atomic_and_lock_free()
    {
        // 1-byte objects (a `uint8_t` behind a cast, as CPython's _PyOnceFlag, and an
        // atomic_bool) load through Atomic.Load, not a plain read, and report lock-free
        // like gcc; AtomicRuntimeTests pins that the helper touches only their byte.
        var src = WriteTemp("""
            #include <stdatomic.h>
            #include <stdint.h>
            int main(void) {
                uint8_t v = 0; uint8_t want = 0;
                int won = atomic_compare_exchange_strong((_Atomic(uint8_t) *)&v, &want, 1);
                atomic_bool flag = 0;
                return won + atomic_load((_Atomic(uint8_t) *)&v) + atomic_load(&flag) + atomic_is_lock_free(&flag);
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Atomic.CompareExchange<byte>(ref *(byte*)&v, ref want, 1)");
            // atomic_load of an atomic_bool is a _Bool and atomic_is_lock_free a _Bool (C11
            // 7.17), each promoted to int in the sum.
            emitted.ShouldContain("return won + Atomic.Load<byte>(ref *(byte*)&v) + (int)(Atomic.Load<CBool>(ref flag)) + (int)(1);");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void atomic_int_typedef_is_treated_as_atomic()
    {
        var src = WriteTemp("""
            #include <stdatomic.h>
            int main(void) { atomic_int n = 0; n = 5; return n; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // the typedef lowers to the underlying int, and the var is atomic.
            emitted.ShouldContain("int n = 0");
            emitted.ShouldContain("Atomic.Store<int>(ref n, 5)");
            emitted.ShouldContain("Atomic.Load<int>(ref n)");
        }
        finally { File.Delete(src); }
    }

    // ---- pointers, enums and _Bool (GH #667) ------------------------------

    /// <summary>The body of <c>f</c> in C#, one statement of C in it, and an atomic object of every kind.</summary>
    private static string EmitStatement(string statement)
    {
        var src = WriteTemp("""
            #include <stdatomic.h>
            enum level { LOW, HIGH }; typedef int (*op)(int); typedef int row[3];
            struct node { int v; struct node *_Atomic next; }; struct node *_Atomic head;
            int one(int n) { return n; }
            void f(int *_Atomic p, int *_Atomic *pp, _Atomic op fp, _Atomic enum level e, _Atomic _Bool b, _Atomic(row *) rows, int *_Atomic all[2], int *x, int n, struct node *q) {

            """ + statement + "\n}\nint main(void) { return 0; }\n");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation);
            var body = emitted.IndexOf(" f(", StringComparison.Ordinal);
            return emitted[body..emitted.IndexOf("    }", body, StringComparison.Ordinal)];
        }
        finally { File.Delete(src); }
    }

    /// <summary>A pointer cannot be a type argument in C# (CS0306): the operations are on the <c>nint</c> of its slot. An enum and a
    /// <c>_Bool</c> are no numbers in C# (CS0315), so a step of one goes through the compare-and-swap loop, as a pointer's.</summary>
    [Theory]
    [InlineData("x = p;", "x = (int*)Atomic.Load<nint>(ref *(nint*)&p);")]
    [InlineData("p = x;", "Atomic.Store<nint>(ref *(nint*)&p, (nint)(x));")]
    [InlineData("x = p = 0;", "x = (int*)Atomic.Store<nint>(ref *(nint*)&p, (nint)(null));")]
    [InlineData("*p = 1;", "*(int*)Atomic.Load<nint>(ref *(nint*)&p) = 1;")]
    [InlineData("p++;", "Atomic.FetchUpdate<nint, int>(ref *(nint*)&p, 1, static (__old, __arg) => (nint)((int*)__old + __arg));")]
    [InlineData("x = p--;", "x = (int*)Atomic.FetchUpdate<nint, int>(ref *(nint*)&p, 1, static (__old, __arg) => (nint)((int*)__old - __arg));")]
    [InlineData("x = ++p;", "x = (int*)Atomic.UpdateFetch<nint, int>(ref *(nint*)&p, 1, static (__old, __arg) => (nint)((int*)__old + __arg));")]
    [InlineData("x = p -= n;", "x = (int*)Atomic.UpdateFetch<nint, int>(ref *(nint*)&p, n, static (__old, __arg) => (nint)((int*)__old - __arg));")]
    [InlineData("rows++;", "static (__old, __arg) => (nint)((int*)__old + __arg * 3));")]
    [InlineData("*pp = x;", "Atomic.Store<nint>(ref *(nint*)&*pp, (nint)(x));")]
    [InlineData("all[n++] = x;", "Atomic.Store<nint>(ref *(nint*)&all[n++], (nint)(x));")]
    [InlineData("q->next = head;", "Atomic.Store<nint>(ref *(nint*)&q->next, (nint)((node*)Atomic.Load<nint>(ref head)));")]
    [InlineData("n = head->v;", "n = ((node*)Atomic.Load<nint>(ref head))->v;")]
    [InlineData("fp = one;", "Atomic.Store<nint>(ref *(nint*)&fp, (nint)(delegate*<int, int>)(&one));")]
    [InlineData("n = fp(3);", "n = ((delegate*<int, int>)Atomic.Load<nint>(ref *(nint*)&fp))(3);")]
    [InlineData("e = HIGH;", "Atomic.Store<level>(ref e, level.HIGH);")]
    [InlineData("n = e++;", "n = (int)Atomic.FetchUpdate<level, int>(ref e, 1, static (__old, __arg) => (level)((int)__old + __arg));")]
    [InlineData("e |= n;", "Atomic.UpdateFetch<level, int>(ref e, n, static (__old, __arg) => (level)((int)__old | __arg));")]
    [InlineData("b--;", "Atomic.FetchUpdate<CBool, int>(ref b, 1, static (__old, __arg) => (CBool)((int)(__old) - __arg));")]
    [InlineData("_Atomic unsigned char c; c = 300;", "Atomic.Store<byte>(ref c, unchecked((byte)(300)));")]
    public void An_operator_on_an_atomic_pointer_enum_or_bool(string statement, string expected) =>
        EmitStatement(statement).ShouldContain(expected);

    /// <summary>The functions take the same way. <c>atomic_fetch_add</c> counts the elements of a pointer (C11 7.17.7.5, as clang and MSVC
    /// have it; gcc counts bytes), and <c>__atomic_fetch_add</c> the bytes.</summary>
    [Theory]
    [InlineData("x = atomic_load(pp);", "x = (int*)Atomic.Load<nint>(ref *(nint*)&*pp);")]
    [InlineData("atomic_store(&p, x);", "Atomic.Store<nint>(ref *(nint*)&p, (nint)(x));")]
    [InlineData("atomic_init(&p, x);", " p = x;")]
    [InlineData("x = atomic_exchange(&p, 0);", "x = (int*)Atomic.Exchange<nint>(ref *(nint*)&p, (nint)(null));")]
    [InlineData("n = atomic_compare_exchange_strong(&p, &x, x + 1);", "n = ((CBool)(Atomic.CompareExchange<nint>(ref *(nint*)&p, ref *(nint*)&x, (nint)(x + 1))));")]
    [InlineData("atomic_compare_exchange_weak(&p, &x, x);", " Atomic.CompareExchange<nint>(ref *(nint*)&p, ref *(nint*)&x, (nint)(x));")]
    [InlineData("x = atomic_fetch_add(&p, 2);", "x = (int*)Atomic.FetchAdd<nint>(ref *(nint*)&p, (nint)((long)2 * (long)((ulong)(sizeof(int)))));")]
    [InlineData("x = __atomic_fetch_add(&p, 4, 5);", "x = (int*)Atomic.FetchAdd<nint>(ref *(nint*)&p, (nint)(4));")]
    [InlineData("n = atomic_load(all) == 0;", "Atomic.Load<nint>(ref *(nint*)&*all) == null")]
    [InlineData("atomic_store(&fp, one);", "Atomic.Store<nint>(ref *(nint*)&fp, (nint)(delegate*<int, int>)(&one));")]
    [InlineData("e = atomic_fetch_or(&e, 1);", "Atomic.FetchUpdate<level, level>(ref e, (level)1, static (__old, __arg) => (level)((int)__old | (int)__arg))")]
    [InlineData("n = atomic_load(&e);", "n = (int)Atomic.Load<level>(ref e);")]
    [InlineData("atomic_flag g = ATOMIC_FLAG_INIT; atomic_flag_test_and_set(&g);", " Atomic.Exchange<int>(ref g, 1);")]
    public void A_function_on_an_atomic_pointer_or_enum(string statement, string expected) =>
        EmitStatement(statement).ShouldContain(expected);

    [Theory]
    [InlineData("_Atomic row r;", "'_Atomic'-qualified array type")]
    [InlineData("_Atomic(row) r;", "'_Atomic'-qualified array type")]
    [InlineData("typedef int fn(int); extern _Atomic(fn) g;", "'_Atomic'-qualified function type")]
    [InlineData("_Atomic(const int) c;", "'_Atomic' applied to a qualified type")]
    [InlineData("struct { _Atomic int bits : 3; } s;", "bit-field 'bits' has atomic type")]
    [InlineData("atomic_fetch_add(&b, 1);", "operand type '_Atomic _Bool *' is incompatible with argument 1 of 'atomic_fetch_add'")]
    [InlineData("_Atomic float g; atomic_fetch_add_explicit(&g, 1, memory_order_relaxed);", "operand type '_Atomic float *' is incompatible with argument 1 of 'atomic_fetch_add_explicit'")]
    [InlineData("__atomic_or_fetch(&b, 1, 5);", "operand type '_Atomic _Bool *' is incompatible with argument 1 of '__atomic_or_fetch'")]
    [InlineData("int *_Atomic const g = x; g++;", "increment of read-only variable 'g'")]
    [InlineData("int *const _Atomic g = x; g = 0;", "assignment of read-only variable 'g'")]
    public void What_cannot_be_atomic_is_refused(string statement, string error) =>
        Should.Throw<CompileException>(() => EmitStatement(statement)).Message.ShouldContain(error);

    /// <summary>After a <c>*</c>, <c>_Atomic</c> is a qualifier, in any order with the others and also before a parenthesis.</summary>
    [Theory]
    [InlineData("int *_Atomic (g) = x; x = g;")]
    [InlineData("int *_Atomic volatile g = x; x = g;")]
    [InlineData("int *restrict _Atomic g = x; x = g;")]
    [InlineData("int *_Atomic const g = x; x = g;")]
    public void Atomic_after_a_star_is_a_qualifier(string statement) =>
        EmitStatement(statement).ShouldContain("x = (int*)Atomic.Load<nint>(ref *(nint*)&g);");
}
