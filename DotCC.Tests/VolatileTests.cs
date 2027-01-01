#nullable enable

using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for faithful <c>volatile</c> lowering (phase V1). A volatile lvalue
/// of eligible scalar type reads through <c>Volatile.Read(ref …)</c> and writes
/// through <c>Volatile.Write(ref …, …)</c> — C's "do not elide/reorder this
/// access" guarantee, rather than the old erase-the-qualifier behaviour. A type
/// these have no overload for (a struct, an enum, a <c>_Bool</c>), and a store whose
/// value something reads, go through the runtime's <c>Atomic</c>. End-to-end behaviour is
/// checked by the <c>volatile-access/</c> and <c>volatile-store-values/</c> functional fixtures.
/// </summary>
[Collection("Runtime")]
public sealed class VolatileTests
{
    private static string WriteTemp(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-vol-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        return path;
    }

    [Fact]
    public void volatile_local_read_and_write_use_Volatile_api()
    {
        var src = WriteTemp("""
            int main(void) { volatile int n = 0; n = 5; return n; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // The declaration itself is a plain field (`int n = 0`) — volatile is a
            // store/load property, not a storage difference.
            emitted.ShouldContain("int n = 0");
            // Write → Volatile.Write; read → Volatile.Read.
            emitted.ShouldContain("Volatile.Write(ref n, 5)");
            emitted.ShouldContain("Volatile.Read(ref n)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void volatile_compound_assign_is_fenced_read_modify_write()
    {
        var src = WriteTemp("""
            int main(void) { volatile int n = 1; n += 3; return n; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // `n += 3` → Volatile.Write(ref n, Volatile.Read(ref n) + 3).
            emitted.ShouldContain("Volatile.Write(ref n, global::System.Threading.Volatile.Read(ref n) + 3)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void volatile_struct_field_uses_Volatile_api()
    {
        // Lua's `volatile sig_atomic_t trap;` shape — a volatile scalar member.
        var src = WriteTemp("""
            struct S { volatile int trap; int n; };
            int main(void) { struct S s; s.trap = 1; s.n = 2; return s.trap + s.n; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Volatile.Write(ref s.trap, 1)");
            emitted.ShouldContain("Volatile.Read(ref s.trap)");
            // The non-volatile sibling field stays a plain access.
            emitted.ShouldContain("s.n = 2");
            emitted.ShouldNotContain("Volatile.Write(ref s.n");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void volatile_field_through_pointer_uses_Volatile_api()
    {
        var src = WriteTemp("""
            struct S { volatile int trap; };
            static void set(struct S *p) { p->trap = 7; }
            int main(void) { struct S s; set(&s); return s.trap; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Volatile.Write(ref p->trap, 7)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void address_of_volatile_is_the_bare_lvalue()
    {
        // `&n` takes the object's address — NOT a read — so it must be `&n`,
        // not `&Volatile.Read(ref n)` (which wouldn't compile).
        var src = WriteTemp("""
            int main(void) { volatile int n = 4; int *p = &n; return *p; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("&n");
            emitted.ShouldNotContain("&global::System.Threading.Volatile.Read");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void non_eligible_volatile_struct_local_falls_back_to_plain()
    {
        // A member of a volatile struct is itself volatile (C11 6.5.2.3p3), so reading it is
        // the volatile access, through the struct's own storage (a whole-struct load would be a
        // copy, and System.Threading.Volatile has no struct overload). The declaration itself
        // is a plain initializer.
        var src = WriteTemp("""
            typedef struct Pt { int x; int y; } Pt;
            int main(void) { volatile Pt p = { 1, 2 }; return p.x; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Pt p = new Pt");
            emitted.ShouldContain("Volatile.Read(ref p.x)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void volatile_struct_stores_whole_and_by_member()
    {
        // A whole-struct store has no System.Threading.Volatile overload, so it goes through the
        // generic Atomic.VolatileStore; a member store is the member's own volatile write, to the
        // struct's storage (signalmodule.c's `wakeup.fd = fd`).
        var src = WriteTemp("""
            typedef struct Wake { int fd; int warn; } Wake;
            static volatile Wake wakeup;
            int main(void) { Wake w = { 3, 1 }; wakeup = w; wakeup.fd = 4; return wakeup.fd; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Atomic.VolatileStore<Wake>(ref wakeup, w)");
            emitted.ShouldContain("Volatile.Write(ref wakeup.fd, 4)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void narrow_volatile_compound_store_converts_the_promoted_result()
    {
        // C computes `r |= x ^ y` in int; the store back into a volatile unsigned char converts it.
        var src = WriteTemp("""
            int main(void) { volatile unsigned char r = 1; unsigned char x = 2, y = 4; r |= x ^ y; return r; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("Volatile.Write(ref r, (byte)(");
        }
        finally { File.Delete(src); }
    }

    // ---- phase V2: pointer-to-volatile ------------------------------------

    [Fact]
    public void pointer_to_volatile_deref_and_subscript_fence()
    {
        // `volatile int *p` — `*p` and `p[i]` are volatile lvalues; the pointer
        // object itself stays a plain `int*`.
        var src = WriteTemp("""
            int main(void) { int a[2]={0,0}; volatile int *p = a; *p = 5; p[1] = 7; return *p + p[1]; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int* p =");                       // the pointer is plain
            emitted.ShouldContain("Volatile.Write(ref *p, 5)");
            emitted.ShouldContain("Volatile.Write(ref p[1], 7)");
            emitted.ShouldContain("Volatile.Read(ref *p)");
            emitted.ShouldContain("Volatile.Read(ref p[1])");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void volatile_pointer_parameter_fences_the_pointee()
    {
        // The MMIO idiom: a `volatile T *` function parameter.
        var src = WriteTemp("""
            static void poke(volatile int *reg, int v) { *reg = v; }
            int main(void) { int m = 0; poke(&m, 9); return m; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("void poke(int* reg, int v)");
            emitted.ShouldContain("Volatile.Write(ref *reg, v)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void pointer_to_volatile_object_assignment_is_plain()
    {
        // Assigning the POINTER itself (not the pointee) is an ordinary pointer
        // store — only `*p` / `p[i]` fence.
        var src = WriteTemp("""
            int main(void) { int a=0, b=0; volatile int *p = &a; p = &b; *p = 3; return b; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("p = &b");                          // plain pointer reassignment
            emitted.ShouldNotContain("Volatile.Write(ref p,");       // not a fenced pointer store
            emitted.ShouldContain("Volatile.Write(ref *p, 3)");      // but the pointee write fences
        }
        finally { File.Delete(src); }
    }

    /// <summary>The body <paramref name="statements"/> between objects of all kinds, emitted, with the short name of
    /// <c>System.Threading.Volatile</c>.</summary>
    private static string Emit(string statements)
    {
        var src = WriteTemp($$"""
            struct s { int a; }; enum e { A, B }; typedef int *ip; typedef int (*fn)(int);
            static int x[4]; static int take(int i) { return i; } static volatile struct s give(void) { struct s r = { 1 }; return r; }
            volatile ip gp; static struct { volatile ip p; volatile fn f; } h;
            int f(volatile int v, volatile unsigned char c, volatile enum e e, volatile _Bool b, volatile float d, volatile ip p, volatile struct s s, volatile int *m, int n, struct s t, ip q) {
                volatile int w = 0;
                {{statements}}
                return w;
            }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation).Replace("global::System.Threading.Volatile", "Volatile"); }
        finally { File.Delete(src); }
    }

    // ---- bit-fields (GH #457) ---------------------------------------------

    /// <summary>The body <paramref name="statements"/> over structs with bit-fields, emitted, with the short name of
    /// <c>System.Threading.Volatile</c>. <c>P</c> has plain ones, which are volatile where a volatile struct holds them, and
    /// <c>V</c> and <c>U</c> have ones declared so.</summary>
    private static string EmitBitFields(string statements)
    {
        var src = WriteTemp($$"""
            enum e { A, B, C };
            struct V { volatile unsigned a : 5; volatile int s : 4; volatile _Bool f : 1; volatile enum e k : 3; };
            union U { volatile unsigned u : 7; unsigned whole; };
            struct P { unsigned plain : 6; int sgn : 4; };
            struct O { struct P inner; };
            static volatile struct P g;
            static struct P make(void) { struct P r = { 1, 1 }; return r; }
            int f(volatile struct P v, struct P t, volatile struct P *p, volatile struct O *o, struct V d, union U w, int n) {
                {{statements}}
                return n;
            }
            int main(void) { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation).Replace("global::System.Threading.Volatile", "Volatile"); }
        finally { File.Delete(src); }
    }

    /// <summary>The volatile access of a bit-field is to its storage unit, inside the accessor: a <c>ref</c> of a property is
    /// CS0206. A store is one read of the unit and one write of it.</summary>
    [Theory]
    [InlineData("public uint a { get => (uint)(((uint)(Volatile.Read(ref __bf0) >> 0) & 31u)); set => Volatile.Write(ref __bf0, (uint)((Volatile.Read(ref __bf0) & 4294967264u) | ((uint)(((uint)value & 31u) << 0)))); }")]
    [InlineData("public int s { get => (int)(((int)((uint)(Volatile.Read(ref __bf0) >> 5) & 15u) << 28) >> 28); set => Volatile.Write(ref __bf0, ")]
    [InlineData("public CBool f { get => (CBool)(((uint)(Volatile.Read(ref __bf")]
    [InlineData("public e k { get => (e)(")]
    [InlineData("public uint u { get => (uint)(((uint)(Volatile.Read(ref __bf")]
    // A plain bit-field keeps its accessor and gets a second one for a volatile struct.
    [InlineData("public uint plain { get => (uint)(((uint)(__bf0 >> 0) & 63u)); set => __bf0 = (uint)((__bf0 & 4294967232u) | ((uint)(((uint)value & 63u) << 0))); }")]
    [InlineData("public uint __volatile_plain { get => (uint)(((uint)(Volatile.Read(ref __bf0) >> 0) & 63u)); set => Volatile.Write(ref __bf0, (uint)((Volatile.Read(ref __bf0) & 4294967232u) | ((uint)(((uint)value & 63u) << 0)))); }")]
    [InlineData("public int __volatile_sgn { get => ")]
    public void A_bit_field_has_a_volatile_accessor(string accessor) => EmitBitFields("").ShouldContain(accessor);

    /// <summary>Only a bit-field that is not declared volatile has two accessors.</summary>
    [Fact]
    public void A_volatile_bit_field_has_one_accessor()
    {
        var emitted = EmitBitFields("");
        emitted.ShouldNotContain("__volatile_a");
        emitted.ShouldNotContain("__volatile_u ");
    }

    /// <summary>A bit-field is read and stored through its accessor, by name, whatever the operator: the second accessor
    /// where only the object it is reached through is volatile (C11 6.5.2.3p3).</summary>
    [Theory]
    [InlineData("n = v.plain;", "v.__volatile_plain")]
    [InlineData("v.plain = 40;", "v.__volatile_plain = 40")]
    [InlineData("v.plain += 9;", "v.__volatile_plain += ")]
    [InlineData("v.plain++;", "v.__volatile_plain++;")]
    [InlineData("--v.plain;", "--v.__volatile_plain;")]
    [InlineData("n = v.sgn++;", "v.__volatile_sgn++")]
    [InlineData("n = (v.plain = 40);", "(uint)(((uint)(v.__volatile_plain = ")]
    [InlineData("n = ++v.plain;", "(uint)(((uint)(++v.__volatile_plain) & 63u))")]
    [InlineData("v.plain;", "_ = v.__volatile_plain;")]
    [InlineData("(void)p->plain;", "_ = p->__volatile_plain;")]
    [InlineData("for (v.plain = 0; v.plain < 3; v.plain++) { }", "v.__volatile_plain++)")]
    [InlineData("p++->plain += 1;", "p++->__volatile_plain += ")]
    [InlineData("n = g.plain;", "g.__volatile_plain")]
    [InlineData("o->inner.plain = 1;", "o->inner.__volatile_plain = 1")]
    [InlineData("d.a = 1;", "d.a = 1;")]
    [InlineData("d.a += 2;", "d.a += ")]
    [InlineData("d.s++;", "d.s++;")]
    [InlineData("d.a;", "_ = d.a;")]
    [InlineData("w.u = 3;", "w.u = 3;")]
    // Not reached through a volatile object: as before. A value that a function returns is none (6.3.2.1p2).
    [InlineData("t.plain = 5;", "t.plain = 5;")]
    [InlineData("n = make().plain;", "make().plain")]
    public void A_bit_field_is_accessed_through_its_accessor(string statement, string expected)
    {
        var emitted = EmitBitFields(statement);
        emitted.ShouldContain(expected);
        // No fenced call takes a `ref` of a property.
        Regex.IsMatch(emitted, @"Volatile\w*(\.\w+)?(<\w+>)?\(ref [^,()]*(\.|->)(__volatile_)?(plain|sgn|a|s|f|k|u)\b").ShouldBeFalse(emitted);
    }

    /// <summary>A plain bit-field of a plain struct is accessed without any fence.</summary>
    [Fact]
    public void A_bit_field_of_a_plain_struct_is_not_fenced()
    {
        var emitted = EmitBitFields("t.plain = 5; t.plain += 2; n = t.sgn++;");
        emitted.ShouldNotContain(".__volatile_");
    }

    /// <summary>A store has a value (C11 6.5.16p3), which <c>Volatile.Write</c> does not return: where something reads it, the
    /// runtime makes the store (GH #661).</summary>
    [Theory]
    [InlineData("int y = (v = 41);", "int y = Atomic.VolatileStore<int>(ref v, 41);")]
    [InlineData("w = v = 21;", "Volatile.Write(ref w, Atomic.VolatileStore<int>(ref v, 21));")]
    [InlineData("return v = n;", "return Atomic.VolatileStore<int>(ref v, n);")]
    [InlineData("take(v = 42);", "take(Atomic.VolatileStore<int>(ref v, 42));")]
    [InlineData("n = c = 300;", "n = Atomic.VolatileStore<byte>(ref c, unchecked((byte)(300)));")]
    [InlineData("n = *m = 1;", "n = Atomic.VolatileStore<int>(ref *m, 1);")]
    [InlineData("n = m[n] = 1;", "n = Atomic.VolatileStore<int>(ref m[n], 1);")]
    [InlineData("n = v += 2;", "n = Atomic.VolatileStore<int>(ref v, Volatile.Read(ref v) + 2);")]
    [InlineData("n = --c;", "n = Atomic.VolatileStore<byte>(ref c, (byte)(Volatile.Read(ref c) - 1));")]
    [InlineData("if (v = n) { n = 1; }", "if (Atomic.VolatileStore<int>(ref v, n) != 0)")]
    [InlineData("n = n && (v = 0, v = 1);", "(Atomic.VolatileStore<int>(ref v, 0), Atomic.VolatileStore<int>(ref v, 1)).Item2")]
    [InlineData("for (; n < 3; n ? (void)(v = 1) : (void)0) { }", "for (; n < 3; _ = (n != 0 ? Unit.Of(Atomic.VolatileStore<int>(ref v, 1)) : Unit.Of(0)))")]
    [InlineData("q = p = x;", "q = (int*)Atomic.VolatileStore<nint>(ref *(nint*)&p, (nint)(x));")]
    public void The_value_of_a_store_can_be_read(string statement, string expected) => Emit(statement).ShouldContain(expected);

    /// <summary>The value of a postfix <c>++</c> or <c>--</c> is the old one (C11 6.5.2.4p2). A pointer is stepped back, and
    /// for another type the runtime keeps it: neither a <c>_Bool</c> nor a <c>float</c> tells it from the new one.</summary>
    [Theory]
    [InlineData("n = v++;", "n = Atomic.VolatileFetchUpdate<int>(ref v, static __old => __old + 1);")]
    [InlineData("n = c--;", "n = Atomic.VolatileFetchUpdate<byte>(ref c, static __old => (byte)(__old - 1));")]
    [InlineData("n = e++;", "n = (int)Atomic.VolatileFetchUpdate<e>(ref e, static __old => (e)((int)__old + 1));")]
    [InlineData("n = b++;", "n = Atomic.VolatileFetchUpdate<CBool>(ref b, static __old => (CBool)((int)(__old) + 1));")]
    [InlineData("d = d--;", "Volatile.Write(ref d, Atomic.VolatileFetchUpdate<float>(ref d, static __old => __old - 1));")]
    [InlineData("n = m[n++]++;", "n = Atomic.VolatileFetchUpdate<int>(ref m[n++], static __old => __old + 1);")]
    [InlineData("while (v--) { }", "while (Atomic.VolatileFetchUpdate<int>(ref v, static __old => __old - 1) != 0)")]
    [InlineData("q = p++;", "q = (int*)Atomic.VolatileStore<nint>(ref *(nint*)&p, (nint)((int*)Volatile.Read(ref *(nint*)&p) + 1)) - 1;")]
    public void The_value_of_a_postfix_step_is_the_old_one(string statement, string expected) => Emit(statement).ShouldContain(expected);

    /// <summary>Where nothing reads the value, the store is a plain <c>Volatile.Write</c>.</summary>
    [Theory]
    [InlineData("v = 1;", "        Volatile.Write(ref v, 1);")]
    [InlineData("(v = 1);", "        Volatile.Write(ref v, 1);")]
    [InlineData("(void)(v = 1);", "        Volatile.Write(ref v, 1);")]
    [InlineData("v++;", "        Volatile.Write(ref v, Volatile.Read(ref v) + 1);")]
    [InlineData("--v;", "        Volatile.Write(ref v, Volatile.Read(ref v) - 1);")]
    [InlineData("p++;", "        Volatile.Write(ref *(nint*)&p, (nint)((int*)Volatile.Read(ref *(nint*)&p) + 1));")]
    [InlineData("v = 1, n = 2;", "        Volatile.Write(ref v, 1);\n        n = 2;")]
    [InlineData("n = (v = 1, 2);", "        Volatile.Write(ref v, 1);\n        n = 2;")]
    [InlineData("n ? (void)(v = 1) : (void)(v = 2);", "Volatile.Write(ref v, 2);")]
    [InlineData("for (v = 0; v < 3; v++) { }", "for (Volatile.Write(ref v, 0); Volatile.Read(ref v) < 3; Volatile.Write(ref v, Volatile.Read(ref v) + 1))")]
    public void A_store_whose_value_nothing_reads_is_a_write(string statement, string expected)
    {
        var emitted = Emit(statement);
        emitted.ShouldContain(expected);
        emitted.ShouldNotContain("Atomic.VolatileStore");
    }

    /// <summary>What an expression gives is a value, with no qualifiers (C11 6.3.2.1p2, 6.5.16p3), so nothing about its members is
    /// volatile.</summary>
    [Theory]
    [InlineData("n = (s = t).a;", "n = Atomic.VolatileStore<s>(ref s, t).a;")]
    [InlineData("n = give().a;", "n = give().a;")]
    public void A_member_of_a_value_is_not_volatile(string statement, string expected) => Emit(statement).ShouldContain(expected);

    /// <summary>The qualifiers after a <c>*</c> are the pointer's own (C11 6.7.6.1): here the pointer is volatile, and not what it
    /// points to.</summary>
    [Theory]
    [InlineData("int *volatile r = x; q = r;", "q = (int*)Volatile.Read(ref *(nint*)&r);")]
    [InlineData("int *volatile r = x; r = q;", "Volatile.Write(ref *(nint*)&r, (nint)(q));")]
    [InlineData("int *volatile r = x; *r = 1;", "*(int*)Volatile.Read(ref *(nint*)&r) = 1;")]
    [InlineData("int *const volatile r = x; q = r;", "q = (int*)Volatile.Read(ref *(nint*)&r);")]
    [InlineData("int *volatile *r = &p; *r = x;", "Volatile.Write(ref *(nint*)&*r, (nint)(x));")]
    [InlineData("int **volatile r = 0; *r = x;", "*(int**)Volatile.Read(ref *(nint*)&r) = x;")]
    [InlineData("int (*volatile r)(int) = take; n = r(3);", "n = ((delegate*<int, int>)Volatile.Read(ref *(nint*)&r))(3);")]
    [InlineData("int *volatile r = x; _Static_assert(_Generic(&r, int *volatile *: 1, default: 0), \"\");", "int* r = x;")]
    public void The_qualifier_after_a_star_is_the_pointers(string statement, string expected) => Emit(statement).ShouldContain(expected);

    /// <summary>A pointer at file scope is an <c>nint</c>, because a <c>ref</c> of a pointer cannot be a type argument (CS0306)
    /// and a static field has no address (CS0212); one in a struct there is reached by a pointer to the struct.</summary>
    [Theory]
    [InlineData("gp = x;", "Volatile.Write(ref gp, (nint)(x));")]
    [InlineData("q = gp;", "q = (int*)Volatile.Read(ref gp);")]
    [InlineData("q = gp = x;", "q = (int*)Atomic.VolatileStore<nint>(ref gp, (nint)(x));")]
    [InlineData("q = gp--;", "q = (int*)Atomic.VolatileStore<nint>(ref gp, (nint)((int*)Volatile.Read(ref gp) - 1)) + 1;")]
    [InlineData("h.p = x;", "Unsafe.AsPointer(ref h))->p, (nint)(x));")]
    [InlineData("h.f = take;", "Unsafe.AsPointer(ref h))->f, (nint)(delegate*<int, int>)(&take));")]
    public void A_volatile_pointer_at_file_scope_has_a_slot(string statement, string expected)
    {
        var emitted = Emit(statement);
        emitted.ShouldContain(expected);
        emitted.ShouldContain("public static unsafe nint gp;");
    }
}
