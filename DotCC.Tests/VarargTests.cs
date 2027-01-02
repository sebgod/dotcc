#nullable enable

using System.IO;
using DotCC;
using Shouldly;
using Xunit;
// VaArg/VaList are nested in the Libc CLASS (DotCC.Libc.Libc). From this test's
// namespace (DotCC.Tests), the bare name `Libc` would resolve to the sibling
// NAMESPACE DotCC.Libc, so alias the nested types explicitly.
using VaArg = DotCC.Libc.Libc.VaArg;
using VaList = DotCC.Libc.Libc.VaList;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for variadic-function support (Phase 2 of the Lua port). Covers
/// the <see cref="Libc.VaArg"/>/<see cref="Libc.VaList"/> runtime round-trips
/// and the emit shapes for <c>...</c> params + <c>va_start</c>/<c>va_arg</c>/
/// <c>va_end</c>. The full end-to-end behavior (incl. pointer varargs and
/// forwarding a <c>va_list</c> to another function) is in the <c>varargs/</c>
/// functional fixture.
/// </summary>
[Collection("Vararg")]
public sealed class VarargTests
{
    private static string WriteTemp(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-va-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        return path;
    }

    // ---- runtime: VaArg/VaList ------------------------------------------

    [Fact]
    public void va_arg_reads_back_each_scalar_type()
    {
        // Implicit conversions box each value at the "call site"; the explicit
        // conversions read them back (what `(T)ap.Next()` compiles to).
        var ap = new VaList(new VaArg[] { 42, 3.5, 9_000_000_000L, 7u });
        ((int)ap.Next()).ShouldBe(42);
        ((double)ap.Next()).ShouldBe(3.5);
        ((long)ap.Next()).ShouldBe(9_000_000_000L);
        ((uint)ap.Next()).ShouldBe(7u);
    }

    [Fact]
    public void va_copy_gives_an_independent_cursor()
    {
        // VaList is a value type, so `va_copy(b, a)` (lowered to `b = a`) copies
        // the cursor index; the two then advance independently.
        var a = new VaList(new VaArg[] { 1, 2, 3 });
        ((int)a.Next()).ShouldBe(1);
        var b = a;                       // va_copy at index 1
        ((int)a.Next()).ShouldBe(2);     // a advances to index 2
        ((int)b.Next()).ShouldBe(2);     // b independently re-reads index 1's successor
    }

    // ---- emit shapes -----------------------------------------------------

    [Fact]
    public void variadic_function_emits_params_VaArg_and_va_ops()
    {
        var src = WriteTemp("""
            #include <stdarg.h>
            static int sum(int count, ...) {
                va_list ap;
                va_start(ap, count);
                int total = 0;
                for (int i = 0; i < count; i++) { total += va_arg(ap, int); }
                va_end(ap);
                return total;
            }
            int main(void) { return sum(2, 3, 4); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("params VaArg[] _va");
            emitted.ShouldContain("new VaList(_va)");
            emitted.ShouldContain("(int)(ap.Next())");
            emitted.ShouldContain("ap.End()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void va_arg_of_pointer_type_uses_NextPtr()
    {
        var src = WriteTemp("""
            #include <stdarg.h>
            static char *first(int n, ...) {
                va_list ap;
                va_start(ap, n);
                char *s = va_arg(ap, char *);
                va_end(ap);
                return s;
            }
            int main(void) { return first(1, "x") ? 0 : 1; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // Pointer va_arg goes through NextPtr() + a (byte*) cast.
            emitted.ShouldContain("(byte*)(ap.NextPtr())");
        }
        finally { File.Delete(src); }
    }

    // ---- pointers to variadic functions (GH #462) ------------------------

    /// <summary>The C# of the program <paramref name="body"/>.</summary>
    private static string Emit(string body)
    {
        var src = WriteTemp(body);
        try { return Compiler.EmitCSharp(new[] { src }); }
        finally { File.Delete(src); }
    }

    private const string Sum = "static int sum(int n, ...) { return n; }\n";

    [Fact]
    public void A_pointer_to_a_variadic_function_takes_the_array_as_its_last_parameter()
    {
        var emitted = Emit(Sum + """
            struct ops { int (*run)(int, ...); };
            static struct ops table[] = { { sum } };
            static int (*held)(int, ...) = sum;
            int main(void) { void *p = (void *)held; return ((int (*)(int, ...))p == table[0].run) ? 0 : 1; }
            """);
        emitted.ShouldContain("delegate*<int, VaArg[], int> held");
        emitted.ShouldContain("delegate*<int, VaArg[], int> run;");
        emitted.ShouldContain("(delegate*<int, VaArg[], int>)");
    }

    [Fact]
    public void A_call_through_a_pointer_variable_builds_the_array_of_variadic_arguments()
    {
        var emitted = Emit(Sum + "int main(void) { int (*fp)(int, ...) = sum; return fp(2, 40, 2) + fp(0); }");
        emitted.ShouldContain("fp(2, new VaArg[] { 40, 2 })");
        emitted.ShouldContain("fp(0, System.Array.Empty<VaArg>())");
    }

    [Fact]
    public void A_call_through_any_other_pointer_builds_the_array_too()
    {
        var emitted = Emit(Sum + """
            struct ops { int (*run)(int, ...); };
            int main(void) {
                struct ops s = { sum };
                int (*table[1])(int, ...) = { sum };
                return s.run(1, 7) + table[0](2, 8, 9) + (&sum)(3, 'a') + s.run(0) + (&sum)(4);
            }
            """);
        emitted.ShouldContain("s.run(1, new VaArg[] { 7 })");
        emitted.ShouldContain("table[0](2, new VaArg[] { 8, 9 })");
        emitted.ShouldContain("(&sum))(3, new VaArg[] { 97 })");
        emitted.ShouldContain("s.run(0, System.Array.Empty<VaArg>())");
        emitted.ShouldContain("(&sum))(4, System.Array.Empty<VaArg>())");
    }

    [Fact]
    public void A_direct_variadic_call_keeps_the_params_form()
    {
        var emitted = Emit(Sum + "int main(void) { return sum(2, 40, 2); }");
        emitted.ShouldContain("sum(2, 40, 2)");
        emitted.ShouldNotContain("new VaArg[]");
    }

    [Fact]
    public void A_function_passed_through_a_pointer_as_a_variadic_argument_goes_as_a_void_pointer()
    {
        var emitted = Emit(Sum + """
            static void keep(int n, ...) { }
            struct ops { void (*run)(int, ...); };
            int main(void) {
                void (*fp)(int, ...) = keep;
                struct ops s = { keep };
                fp(1, sum);
                s.run(1, sum);
                return 0;
            }
            """);
        emitted.ShouldContain("fp(1, new VaArg[] { (void*)");
        emitted.ShouldContain("s.run(1, new VaArg[] { (void*)");
    }

    [Fact]
    public void A_pointer_to_printf_takes_its_variadic_shape()
    {
        var emitted = Emit("""
            #include <stdio.h>
            int main(void) {
                int (*out)(const char *, ...) = printf;
                out("%d", 1);
                return printf("%d", 2);
            }
            """);
        emitted.ShouldContain("delegate*<byte*, VaArg[], int> @out = &printf;");
        emitted.ShouldContain("@out(Libc.L(\"%d\\0\"u8), new VaArg[] { 1 })");
        // A direct call is the builder, as before.
        emitted.ShouldContain("printf(\"%d\\0\"u8).Arg(2).Done()");
    }

    [Fact]
    public void A_printf_of_the_program_s_own_is_its_own_value_too()
    {
        var emitted = Emit("""
            static void printf(int fd, const char *format, ...) { }
            int main(void) {
                void (*out)(int, const char *, ...) = printf;
                out(1, "x");
                return 0;
            }
            """);
        emitted.ShouldContain("delegate*<int, byte*, VaArg[], void> @out = &printf;");
        emitted.ShouldContain("static unsafe void printf(int fd, byte* format, params VaArg[] _va)");
    }
}
