#nullable enable

using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Library-level unit tests for <see cref="Compiler"/>. Each test writes a
/// short C snippet to a temp file, drives <see cref="Compiler.EmitCSharp"/>
/// in-process, and asserts on the returned C# string. No subprocesses.
/// </summary>
[Collection("Compiler")]
public sealed partial class CompilerTests
{
    private static string WriteTemp(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-unit-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        return path;
    }

    [Fact]
    public void EmitCSharp_minimal_main_emits_unsafe_int_main()
    {
        var src = WriteTemp("""
            int main() { return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });

            emitted.ShouldContain("static int main()");
            emitted.ShouldContain("return 0;");
            // file-based program header so the result is `dotnet run --file`-able
            emitted.ShouldStartWith("#:property AllowUnsafeBlocks=true");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_csproj_mode_omits_file_directive()
    {
        var src = WriteTemp("int main() { return 0; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Csproj);
            emitted.ShouldNotContain("#:property");
        }
        finally { File.Delete(src); }
    }

    /// <summary>What dotcc writes into a program names .NET in full, so the program imports the runtime and nothing else: any
    /// type of .NET could mean the same as a name of the program, and there are thousands (GH #644).</summary>
    [Theory]
    [InlineData(EmitMode.File)]
    [InlineData(EmitMode.Csproj)]
    [InlineData(EmitMode.SharedLib)]
    public void EmitCSharp_imports_nothing_of_NET_around_a_program(EmitMode mode)
    {
        var src = WriteTemp("static int twice(int x) { return 2 * x; }\nint main(void) { return twice(21); }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src }, emit: mode).ReplaceLineEndings("\n");
            // The SDK imports some for a file-based program, but not for a project.
            if (mode == EmitMode.File) { emitted.ShouldStartWith("#:property AllowUnsafeBlocks=true\n#:property ImplicitUsings=disable\n"); }
            var program = emitted[..emitted.IndexOf("\nnamespace DotCC.Libc\n", StringComparison.Ordinal)];
            Regex.Matches(program, @"^\s*using (?!(?:static )?DotCc)([^;]*);", RegexOptions.Multiline).Select(m => m.Groups[1].Value)
                .ShouldBe(["DotCC.Libc", "static DotCC.Libc.Libc"]);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_printf_with_a_literal_format_is_safe_csharp()
    {
        // The literal format goes over as its `"…\0"u8` span (Libc.printf(ReadOnlySpan<byte>)), so a function whose
        // only pointer was its printf format needs no unsafe context.
        var src = WriteTemp("""
            #include <stdio.h>
            int main(void) { printf("%d!\n", 6); return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("internal static int main()");
            emitted.ShouldContain("printf(\"%d!\\n\\0\"u8).Arg(6).Done()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_printf_with_a_literal_string_argument_is_safe_csharp()
    {
        // A string literal passed to printf goes over as its span too (PrintfBuilder.Arg(ReadOnlySpan<byte>)).
        var src = WriteTemp("""
            #include <stdio.h>
            int main(void) { printf("%s=%d\n", "x", 1); return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("internal static int main()");
            emitted.ShouldContain("printf(\"%s=%d\\n\\0\"u8).Arg(\"x\\0\"u8).Arg(1).Done()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Types_and_the_globals_class_are_never_unsafe_only_their_members_are()
    {
        // No type-level `unsafe`: a struct's pointer field and fixed buffer are `unsafe` members of a plain struct, and a
        // global is `unsafe` only when its type or initializer is (`int limit = 5;` is not).
        var src = WriteTemp("""
            struct node { int value; struct node *next; char tag[4]; };
            int limit = 5;
            int *cursor;
            const char *name = "n";
            int main(void) { struct node n = { 1, 0, "ab" }; cursor = &n.value; return limit - *cursor - 4; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldNotContain("unsafe struct node");
            emitted.ShouldContain("struct node\n{\n    public int value;\n    public unsafe node* next;\n    public unsafe fixed byte tag[4];");
            emitted.ShouldContain("static class DotCcGlobals\n");
            emitted.ShouldContain("public static int limit = 5;");
            emitted.ShouldContain("public static unsafe int* cursor;");
            emitted.ShouldContain("public static unsafe byte* name = ");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_struct_value_with_pointer_fields_is_safe_to_pass_and_read_its_plain_members()
    {
        // Safe C# may hold, copy, pass and return a struct value whatever its fields; only reading the pointer or the
        // fixed buffer needs an unsafe context.
        var src = WriteTemp("""
            struct node { int value; struct node *next; char tag[4]; };
            int value_of(struct node n) { return n.value; }
            struct node same(struct node n) { struct node m = n; return m; }
            int has_next(struct node n) { return n.next != 0; }
            int main(void) { struct node n = { 3 }; return value_of(same(n)) + has_next(n); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation);
            emitted.ShouldContain("internal static int value_of(node n)");
            emitted.ShouldContain("internal static node same(node n)");
            emitted.ShouldContain("internal static unsafe int has_next(node n)");
            emitted.ShouldContain("internal static int main()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_call_to_a_function_only_declared_keeps_unsafe()
    {
        // `add` has a prototype and no body: with `-l` it binds to a `delegate* unmanaged` field of DotCcImports, whose
        // call needs an unsafe context, so its caller stays `unsafe` even over plain ints.
        var src = WriteTemp("""
            int add(int, int);
            int main(void) { return add(2, 3); }
            """);
        try
        {
            Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation).ShouldContain("internal static unsafe int main()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void A_function_over_plain_values_is_safe_csharp()
    {
        // `unsafe` only where C# needs it: a function over scalars and pointer-free structs is a plain static method,
        // and the program class itself is not unsafe; a string literal, a pointer or an address keeps `unsafe`.
        var src = WriteTemp("""
            #include <stdio.h>
            struct pair { int a, b; };
            int factorial(int n) { return n <= 1 ? 1 : n * factorial(n - 1); }
            int sum(struct pair p) { return p.a + p.b; }
            int first(int *xs) { return xs[0]; }
            int main(void) {
                struct pair p = { 2, 3 };
                int xs[1] = { 7 };
                printf("%d %d %d\n", factorial(5), sum(p), first(xs));
                return 0;
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("static class DotCcProgram\n");
            emitted.ShouldContain("internal static int factorial(int n)");
            emitted.ShouldContain("internal static int sum(pair p)");
            emitted.ShouldContain("internal static unsafe int first(int* xs)");
            emitted.ShouldContain("internal static unsafe int main()");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_translation_mode_is_only_what_the_input_became()
    {
        // The web sandbox's "C# (translated)" tab: the program's functions, types, typedef aliases and globals, without
        // the shell, the entry or the embedded runtime that make up most of the full file.
        var src = WriteTemp("""
            typedef struct { int x; } Point;
            int counter = 3;
            int bump(Point p) { return p.x + counter++; }
            int main() { Point p = { 4 }; return bump(p); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src }, emit: EmitMode.Translation);
            emitted.ShouldStartWith("static class DotCcProgram");
            emitted.ShouldContain("struct Point");
            emitted.ShouldContain("internal static int bump(");
            emitted.ShouldContain("static class DotCcGlobals");
            emitted.ShouldNotContain("#:property");
            emitted.ShouldNotContain("using static DotCC.Libc.Libc;");
            emitted.ShouldNotContain("__DotCcEntry");
            emitted.ShouldNotContain("class Libc");
            emitted.ShouldNotContain("class Cond");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_throws_on_parse_error()
    {
        var src = WriteTemp("int main() { return }"); // missing operand
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("parse failed");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_lowers_int128_to_System_Int128_and_UInt128()
    {
        // Milestone ß ("sharp-s"): the GCC __int128 extension → C# System.Int128 /
        // System.UInt128. `signed`/`unsigned` compose via the existing TypeSpecs.
        var src = WriteTemp("""
            __int128 s; unsigned __int128 u; signed __int128 ss;
            int main() { return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("System.Int128 s");
            emitted.ShouldContain("System.UInt128 u");
            emitted.ShouldContain("System.Int128 ss");  // `signed __int128` is still Int128
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_rejects_int128_combined_with_long()
    {
        // __int128 takes signed/unsigned only — no size modifiers (like `int` can't be `long int128`).
        var src = WriteTemp("long __int128 x; int main() { return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("__int128");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void EmitCSharp_folds_relational_and_logical_const_exprs_in_an_enum_initializer()
    {
        // Milestone T: the unified comptime interpreter folds relational / logical / ternary
        // operators in a constant-expression position. dotcc's older integer-only ConstEval
        // returned null for these, so an enum value using one was rejected as "non-constant".
        var src = WriteTemp("""
            enum E { GT = (3 > 2), LOG = (0 || 2) * 3, TERN = (GT ? 7 : 9) };
            int main(void) { return 0; }
            """);
        try
        {
            // Previously this threw "non-constant enum initializer"; now it folds (GT=1, LOG=3, TERN=7).
            Compiler.EmitCSharp(new[] { src });
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Duffs_device_parses_and_emits_structure()
    {
        // The legendary loop-unrolling trick. Case labels are interleaved
        // into a do-while body inside a switch — `case 7: case 6: …` mixed
        // with code that pre-C99 compilers happily accept. dotcc's grammar
        // handles it (case/default are statement-level labels that can
        // appear anywhere in a switch body).
        //
        // Important: the emit is structurally faithful but C# REJECTS it
        // — both because C# requires case labels at the top of the switch
        // (not inside nested blocks) AND because C# forbids implicit case
        // fall-through (CS0163). Translating Duff's device to runnable C#
        // requires a flat-switch-with-goto-case transformation, which is
        // a known limitation. This test pins down the grammar/emit half:
        // dotcc parses and emits without throwing.
        var src = WriteTemp("""
            void duff_copy(int* dst, int* src, int count) {
                int n = (count + 7) / 8;
                switch (count % 8) {
                case 0: do { *dst = *src; dst = dst + 1; src = src + 1;
                case 7:      *dst = *src; dst = dst + 1; src = src + 1;
                case 6:      *dst = *src; dst = dst + 1; src = src + 1;
                case 5:      *dst = *src; dst = dst + 1; src = src + 1;
                case 4:      *dst = *src; dst = dst + 1; src = src + 1;
                case 3:      *dst = *src; dst = dst + 1; src = src + 1;
                case 2:      *dst = *src; dst = dst + 1; src = src + 1;
                case 1:      *dst = *src; dst = dst + 1; src = src + 1;
                        } while (--n > 0);
                }
            }
            int main() { return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // Structural assertions — confirms the case-labels-inside-do-while
            // shape made it through parse + emit intact.
            emitted.ShouldContain("switch (count % 8)");
            emitted.ShouldContain("case 0:");
            emitted.ShouldContain("case 7:");
            emitted.ShouldContain("case 1:");
            emitted.ShouldContain("do");
            emitted.ShouldContain("while (--n > 0);");
        }
        finally { File.Delete(src); }
    }

    // ---- Negative tests: invalid programs must be REJECTED ---------------
    // Each verifies that semantically-invalid C — well-formed at the parse
    // level but contradictory at the type-resolution level — fails with a
    // CompileException naming the actual user-typed keywords.

    [Fact]
    public void Conflicting_signedness_throws()
    {
        var src = WriteTemp("int main() { signed unsigned int x = 0; return x; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("cannot combine `signed` and `unsigned`");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Duplicate_unsigned_throws()
    {
        var src = WriteTemp("int main() { unsigned unsigned int x = 0; return x; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("duplicate `unsigned`");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Multiple_base_types_throws()
    {
        var src = WriteTemp("int main() { int float x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("multiple base types");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Conflicting_size_modifiers_throws()
    {
        var src = WriteTemp("int main() { short long x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("cannot combine `short` and `long`");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Triple_long_throws()
    {
        var src = WriteTemp("int main() { long long long x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("more than two `long`");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Bool_combined_with_other_specifier_throws()
    {
        var src = WriteTemp("int main() { unsigned _Bool x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("`_Bool` cannot be combined");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Long_double_lowers_to_double()
    {
        // `long double` → C# `double` (the CLI's widest IEEE float), mirroring
        // `long long` → `long`. A documented narrowing vs. wider native ABIs.
        var src = WriteTemp("int main() { long double x = 1.5; return (int)x; }");
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("double x = 1.5;");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Long_long_double_is_rejected()
    {
        // C allows only a single `long` on `double`; `long long double` is invalid.
        var src = WriteTemp("int main() { long long double x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("`long long double` is not a valid type");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Short_double_is_rejected()
    {
        var src = WriteTemp("int main() { short double x = 0; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("`double` cannot take sign or `short` modifiers");
        }
        finally { File.Delete(src); }
    }

    // ---- char array initialized from a string literal -------------------

    [Fact]
    public void Char_array_string_init_emits_mutable_byte_copy()
    {
        var src = WriteTemp("int main() { char s[] = \"hi\"; s[0] = 'H'; return s[0]; }");
        try
        {
            // mutable stackalloc copy: 'h','i',NUL
            Compiler.EmitCSharp(new[] { src }).ShouldContain("stackalloc byte[]{ 104, 105, 0 }");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Char_array_string_init_sized_zero_pads()
    {
        var src = WriteTemp("int main() { char buf[5] = \"hi\"; return buf[4]; }");
        try
        {
            // size 5: 'h','i',NUL, then zero-padded to 5
            Compiler.EmitCSharp(new[] { src }).ShouldContain("stackalloc byte[]{ 104, 105, 0, 0, 0 }");
        }
        finally { File.Delete(src); }
    }

    // ---- auto (C23 inference + pre-C23 storage class) -------------------

    [Fact]
    public void Auto_type_inference_lowers_to_var()
    {
        // The typed IR resolves `auto` to the concrete inferred type rather than
        // emitting `var`. `auto x = 5` → `int x = 5`; `auto y = 3.14` → `double y = 3.14`.
        var src = WriteTemp("int main() { auto x = 5; auto y = 3.14; return x; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int x = 5");
            emitted.ShouldContain("double y = 3.14");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Auto_storage_class_is_dropped()
    {
        // Pre-C23 `auto int x` — redundant storage class, dropped → `int x`.
        var src = WriteTemp("int main() { auto int z = 7; return z; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int z = 7");
            emitted.ShouldNotContain("var z");   // not the inference form
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Auto_inference_gated_as_c23_under_pedantic()
    {
        var src = WriteTemp("int main() { auto x = 5; return x; }");
        try
        {
            Should.Throw<CompileException>(() =>
                Compiler.EmitCSharp(new[] { src }, dialect: CDialect.Parse("c17"), warnings: WarningFlags.Default | WarningFlags.PedanticErrors))
                .Message.ShouldContain("`auto` type inference");
        }
        finally { File.Delete(src); }
    }

    // ---- restrict (and qualifier after *) -------------------------------

    [Fact]
    public void Restrict_qualifier_is_dropped_after_star()
    {
        var src = WriteTemp("""
            void copy(int *restrict dst, const int *restrict src, int n) {
                for (int i = 0; i < n; i++) dst[i] = src[i];
            }
            int main() { return 0; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // Both restrict qualifiers dropped; `const int *restrict` → `int*`.
            emitted.ShouldContain("void copy(int* dst, int* src, int n)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Const_after_star_parses_and_drops()
    {
        var src = WriteTemp("int main() { int x = 1; int * const p = &x; return *p; }");
        try
        {
            // The typed IR emits the initializer without an extra paren layer.
            Compiler.EmitCSharp(new[] { src }).ShouldContain("int* p = &x");
        }
        finally { File.Delete(src); }
    }

    // ---- function-pointer declarator + unnamed params ------------------

    [Fact]
    public void Fnptr_local_declarator_lowers_to_delegate_ptr()
    {
        // `int (*op)(int, int) = add;` → `delegate*<int, int, int> op = &add;`
        // (return type last in C#; bare function name gets the C# `&`).
        var src = WriteTemp("""
            int add(int a, int b) { return a + b; }
            int main() { int (*op)(int, int) = add; return op(2, 3); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("delegate*<int, int, int> op = &add");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Fnptr_parameter_lowers_to_delegate_ptr_and_decays_bare_arg()
    {
        var src = WriteTemp("""
            int add(int a, int b) { return a + b; }
            int apply(int (*op)(int, int), int x, int y) { return op(x, y); }
            int main() { return apply(add, 2, 3); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // fn-ptr param → delegate*; the pointed-to type's params don't leak
            emitted.ShouldContain("apply(delegate*<int, int, int> op, int x, int y)");
            // bare function-name arg decays to its address
            emitted.ShouldContain("apply(&add, 2, 3)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Unnamed_parameters_are_synthesized()
    {
        // C allows abstract (unnamed) params; C# needs names — synthesize them.
        var src = WriteTemp("""
            int f(int, int) { return 0; }
            int main() { return f(1, 2); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int f(int _p");   // synthesized param names
        }
        finally { File.Delete(src); }
    }

    // ---- bit-fields -----------------------------------------------------

    [Fact]
    public void Bitfield_packs_same_size_fields_into_one_unit()
    {
        var src = WriteTemp("""
            struct Flags { unsigned ready : 1; unsigned : 2; unsigned mode : 3; };
            int main() { struct Flags f; f.ready = 1; f.mode = 5; return f.mode; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // Both same-size named bit-fields share ONE backing field (`__bf0`):
            // packed MSVC-style so sizeof + offsets match C.
            emitted.ShouldContain("private uint __bf0;");
            emitted.ShouldNotContain("__bf1");               // everything fits in one unit
            emitted.ShouldContain("public uint ready {");
            emitted.ShouldContain("& 1u");                   // 1-bit field mask
            emitted.ShouldContain("public uint mode {");
            emitted.ShouldContain("& 7u");                   // 3-bit field mask
            // The anonymous `: 2;` padding shifts `mode` to bit 3 (no member emitted).
            emitted.ShouldContain("(__bf0 >> 3)");
            emitted.ShouldNotContain("public uint  {");
            emitted.ShouldNotContain("public uint  ;");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Bitfield_starts_new_unit_when_field_does_not_fit()
    {
        // a:20 + b:20 = 40 bits > 32, so `b` can't share the first uint — it gets
        // a second storage unit (MSVC: no straddling), making sizeof 8.
        var src = WriteTemp("""
            struct Wide { unsigned a : 20; unsigned b : 20; };
            int main() { struct Wide w; w.a = 1; w.b = 2; return (int)sizeof(struct Wide); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("private uint __bf0;");
            emitted.ShouldContain("private uint __bf1;");    // b spills into a fresh unit
            emitted.ShouldContain("(__bf1 >> 0)");           // b lives at offset 0 of unit 1
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Bitfield_signed_field_sign_extends_on_read()
    {
        var src = WriteTemp("""
            struct S { int delta : 4; };
            int main() { struct S s; s.delta = 13; return s.delta; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // A signed bit-field reads back through an arithmetic shift pair that
            // sign-extends the 4-bit value through int (so 0b1101 reads as -3).
            emitted.ShouldContain("private uint __bf0;");
            emitted.ShouldContain("public int delta {");
            emitted.ShouldContain("<< 28) >> 28");           // sign-extend a 4-bit field in int
        }
        finally { File.Delete(src); }
    }

    [Theory]
    [InlineData("int r = (s.a = 77);", "int r = (int)((uint)(((uint)(s.a = 77) & 31u)));")]
    [InlineData("int r = (s.a += 40u);", "int r = (int)((uint)(((uint)(s.a += 40u) & 31u)));")]
    [InlineData("int r = ++s.d;", "int r = (int)(((int)((uint)(++s.d) & 15u) << 28) >> 28);")]
    // The old value is the field's already, and so is a _Bool or a value of a field as wide as its type.
    [InlineData("int r = s.d++;", "int r = s.d++;")]
    [InlineData("unsigned r = (s.full = 7u);", "uint r = s.full = 7u;")]
    // Nobody reads the value.
    [InlineData("s.a = 77; (void)(++s.d);", "s.a = 77;")]
    [InlineData("for (s.a = 0; s.d; s.d--, (++s.a)) ;", "for (s.a = 0; s.d != 0; s.d--, ++s.a)")]
    public void Bitfield_assignment_has_the_value_the_field_then_holds(string statement, string expected)
    {
        // C11 6.5.16p3 (GH #451). C# yields what it hands the property, before the setter cuts it.
        var src = WriteTemp($$"""
            struct S { int d : 4; unsigned a : 5; unsigned full : 32; };
            void f(struct S s) { {{statement}} }
            int main() { return 0; }
            """);
        try { Compiler.EmitCSharp(new[] { src }).ShouldContain(expected); }
        finally { File.Delete(src); }
    }

    [Theory]
    [InlineData("return v->a - 10 < 0;", "(int)v->a - 10 < 0")]
    [InlineData("return -(v->a) < 0;", "-(int)v->a < 0")]
    [InlineData("return (v->a = 4) - 10 < 0;", "(int)(uint)(((uint)(v->a = 4) & 31u)) - 10 < 0")]
    [InlineData("v->a /= n; return 0;", "v->a = (uint)((int)v->a / n);")]
    [InlineData("switch (v->a) { case -1: return 1; } return 0;", "switch ((int)v->a)")]
    // Its declared type holds more than an int does, or promotes to int already.
    [InlineData("return v->full - 10 < 0;", "v->full - (uint)(10) < (uint)(0)")]
    [InlineData("return v->s - 10 < 0;", "v->s - 10 < 0")]
    // Neither a store nor a test depends on it.
    [InlineData("n = v->a; return v->a && n;", "n = (int)(v->a);")]
    [InlineData("v->a += n; return 0;", "v->a += (uint)(n);")]
    public void Bitfield_narrower_than_int_is_an_int_operand(string statement, string expected)
    {
        // C11 6.3.1.1p2 (GH #456): whatever type the field was declared with.
        var src = WriteTemp($$"""
            struct V { unsigned a : 5; unsigned full : 32; short s : 7; };
            int f(struct V *v, int n) { {{statement}} }
            int main() { return 0; }
            """);
        try { Compiler.EmitCSharp(new[] { src }).ShouldContain(expected); }
        finally { File.Delete(src); }
    }

    [Theory]
    // Reached again in the same call: the storage is the function's, and an initializer is stored on every pass.
    [InlineData("while (n--) { int a[4]; use(a); }", "int* a = __arr0;")]
    [InlineData("do { int a[4] = { n, 2 }; use(a); } while (n--);", "int* a = Libc.FillArray<int>(__arr0, 4, [n, 2]);")]
    [InlineData("for (; n; n--) { int a[4] = {}; use(a); }", "int* a = Libc.FillArray<int>(__arr0, 4, []);")]
    [InlineData("again:; { int a[4]; use(a); } if (n--) goto again;", "int* a = __arr0;")]
    [InlineData("for (; n; n--) use((int[4]){ n });", "use(Libc.FillArray<int>(__arr0, 4, [n]));")]
    // No statement can go before a loop's condition or into one arm of a conditional.
    [InlineData("while (use((int[4]){ n })) n--;", "while (use(Libc.FillArray<int>(__arr0, 4, [n])) != 0)")]
    [InlineData("n = n ? use((int[4]){ n++ }) : 0;", "use(Libc.FillArray<int>(__arr0, 4, [n++]))")]
    public void Array_whose_declaration_may_run_again_takes_its_storage_once(string statements, string expected)
    {
        // GH #455: a stackalloc takes new stack every time it runs.
        var emitted = EmitArrayUse(statements);
        emitted.ShouldMatch(@"f\(int n\)\s*\{\s*int\* __arr0 = stackalloc int\[4\];");
        emitted.ShouldContain(expected);
    }

    [Theory]
    [InlineData("int a[4]; use(a);", "int* a = stackalloc int[4];")]
    [InlineData("int a[2] = { n, 2 }; if (n) goto done; use(a); done:;", "int* a = stackalloc int[]{ n, 2 };")]
    [InlineData("use((int[]){ n, 2 });", "int* __cl0 = stackalloc int[]{ n, 2 };")]
    public void Array_declared_once_per_call_stays_where_it_is(string statements, string expected)
    {
        var emitted = EmitArrayUse(statements);
        emitted.ShouldContain(expected);
        emitted.ShouldNotContain("__arr0");
    }

    [Fact]
    public void Variable_length_array_in_a_loop_reuses_its_storage()
    {
        // GH #455: new stack only when this pass needs more than any before it, and then at least twice as much.
        var emitted = EmitArrayUse("while (n--) { int a[n]; use(a); }");
        emitted.ShouldContain("if (__arr0_n > __arr0_room)");
        emitted.ShouldContain("__arr0_room = System.Math.Max(__arr0_n, 2 * __arr0_room);");
        emitted.ShouldContain("int* a = __arr0;");
    }

    /// <summary>The C# for a function <c>f(int n)</c> of <paramref name="statements"/>, which may pass an array to
    /// <c>use</c>.</summary>
    private static string EmitArrayUse(string statements)
    {
        var src = WriteTemp($$"""
            int use(int *p) { return p[0]; }
            void f(int n) { {{statements}} }
            int main() { return 0; }
            """);
        try { return Compiler.EmitCSharp(new[] { src }, dialect: CDialect.Parse("c23")); }
        finally { File.Delete(src); }
    }

    [Theory]
    [InlineData("return a->u - 10 > 0;", "a->u - (uint)(10) > (uint)(0)")]
    [InlineData("return a->d;", "return (int)(a->d);")]
    [InlineData("return a->lo;", ".lo;")]
    [InlineData("const char *s = a->u ? \"text\" : 0; return s != 0;", "? Libc.L(\"text\\0\"u8) : null")]
    [InlineData("return sizeof(a->u ? \"text\" : \"other\");", "return (int)(((ulong)(sizeof(byte*))));")]
    public void Array_used_as_a_value_is_a_pointer_to_its_element(string statement, string expected)
    {
        // C11 6.3.2.1p3. The field of an array's `->` had been typed int, and one of an anonymous member not found.
        var src = WriteTemp($$"""
            struct D { double d; unsigned u; union { int lo; float f; }; };
            int f(void) { struct D a[2] = { { 1.5, 3 } }; {{statement}} }
            int main() { return 0; }
            """);
        try { Compiler.EmitCSharp(new[] { src }).ShouldContain(expected); }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Bitfield_declarator_lists_pack_like_separate_declarations()
    {
        // GH #241: bit-fields are declarators, so a member declaration lists
        // several (CPython's `signed int A: 1, B:2, C:3, D:2;`), mixes them with
        // ordinary and pointer declarators, and carries unnamed padding.
        var src = WriteTemp("""
            struct F { signed int A: 1, B: 2, C: 3, D: 2; };
            struct M { unsigned lo: 4, : 4, hi: 4; int count, *where; };
            int main() { struct F f; f.C = -3; struct M m; m.hi = 5; return f.C + m.hi; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("public int A {");
            emitted.ShouldContain("public int D {");
            emitted.ShouldNotContain("__bf1");              // F's 8 bits and M's 12 share one unit each
            emitted.ShouldContain("public uint hi {");
            emitted.ShouldContain("(__bf0 >> 8)");           // hi sits after lo and the 4-bit padding
            emitted.ShouldContain("public int count;");
            emitted.ShouldContain("public unsafe int* where;");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Bitfield_outside_a_struct_is_an_error()
    {
        var src = WriteTemp("int f(void) { int x : 3; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("bit-field 'x' outside a struct or union");
        }
        finally { File.Delete(src); }
    }

    // ---- nested-brace aggregate initializers ----------------------------

    [Fact]
    public void Nested_array_init_flattens_with_zero_fill()
    {
        var src = WriteTemp("int main() { int part[2][3] = {{1},{4,5}}; return part[1][2]; }");
        try
        {
            // partial nested → per-row zero-fill: {1,0,0, 4,5,0}
            Compiler.EmitCSharp(new[] { src }).ShouldContain("stackalloc int[]{ 1, 0, 0, 4, 5, 0 }");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Flat_init_of_multidim_array_works()
    {
        // brace elision: a flat list fills row-major.
        var src = WriteTemp("int main() { int m[2][3] = {1,2,3,4,5,6}; return m[1][2]; }");
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("stackalloc int[]{ 1, 2, 3, 4, 5, 6 }");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Struct_array_init_maps_each_group_to_new_struct()
    {
        var src = WriteTemp("""
            struct P { int x; int y; };
            int main() { struct P pts[2] = {{10,20},{30,40}}; return pts[1].x; }
            """);
        try
        {
            Compiler.EmitCSharp(new[] { src })
                .ShouldContain("stackalloc P[]{ new P { x = 10, y = 20 }, new P { x = 30, y = 40 } }");
        }
        finally { File.Delete(src); }
    }

    // ---- pointer-to-array declarator ------------------------------------

    [Fact]
    public void Ptr_to_array_lowers_to_flat_pointer_with_stride()
    {
        var src = WriteTemp("""
            int main() {
                int a[2][3];
                int (*p)[3] = a;
                return p[1][2];
            }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int* p = a");          // flat pointer
            emitted.ShouldContain("(p + 1 * 3)[2]");      // strides by the array size
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Ptr_to_array_sizeof_is_pointer_size()
    {
        var src = WriteTemp("int main() { int a[2][3]; int (*p)[3] = a; return (int)sizeof(p); }");
        try
        {
            // pointer, not array → sizeof(int*); deref decays to the base pointer
            Compiler.EmitCSharp(new[] { src }).ShouldContain("sizeof(int*)");
        }
        finally { File.Delete(src); }
    }

    // ---- multi-dimensional arrays ---------------------------------------

    [Fact]
    public void Multidim_array_flattens_to_one_stackalloc()
    {
        var src = WriteTemp("int main() { int a[2][3]; a[0][0] = 1; return a[0][0]; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("int* a = stackalloc int[6]");   // 2*3 flattened
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Multidim_subscript_uses_flat_pointer_arithmetic()
    {
        // a[i][j] → (a + i*stride)[j], stride = inner dimension.
        var src = WriteTemp("int main() { int a[2][3]; int i=1,j=2; return a[i][j]; }");
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("(a + i * 3)[j]");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Multidim_array_needs_constant_dimensions()
    {
        var src = WriteTemp("int main() { int n = 3; int a[2][n]; a[0][0]=1; return 0; }");
        try
        {
            Should.Throw<CompileException>(() => Compiler.EmitCSharp(new[] { src }))
                .Message.ShouldContain("non-constant dimension");
        }
        finally { File.Delete(src); }
    }

    // ---- string / char escapes + adjacent concatenation ----------------

    [Fact]
    public void Octal_and_hex_char_escapes_decode_to_byte_value()
    {
        // The typed IR assigns the decoded value directly to the `byte` local;
        // no redundant `(byte)` cast is needed at the initializer.
        var src = WriteTemp("int main() { char a = '\\033'; char b = '\\x41'; return a + b; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("byte a = 27");   // \033 octal decoded
            emitted.ShouldContain("byte b = 65");   // \x41 hex decoded
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Adjacent_string_literals_concatenate()
    {
        var src = WriteTemp("""
            int puts(char *s);
            int main() { char *s = "Hello, " "world" "!"; return puts(s); }
            """);
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("L(\"Hello, world!\\0\"u8)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Octal_string_escapes_emit_greedy_safe_hex()
    {
        // C# u8 has no octal escape, and its \x is greedy — so octal escapes
        // become \-delimited \xHH (each followed by the next \x, never a digit).
        var src = WriteTemp("int puts(char*s); int main() { return puts(\"\\063\\064\\065\"); }");
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("L(\"\\x33\\x34\\x35\\0\"u8)");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void High_byte_string_escape_lowers_to_byte_array()
    {
        // A decoded escape byte > 0x7F can't be one byte in a C# u8 literal (C#
        // UTF-8-encodes \x80+ into two bytes), so dotcc emits the string as a
        // constant byte-array preserving the exact C bytes. Roslyn RVA-optimizes
        // `new byte[]{consts}` in ReadOnlySpan position, so L() still pins a
        // fixed-address pointer. Mixed escape + ASCII, NUL-terminated. (`Z`
        // separates the escape from ASCII: C's `\x` is greedy and would fold a
        // trailing hex digit into the escape, so a non-hex char is used here.)
        var src = WriteTemp("int puts(char*s); int main() { return puts(\"\\xffZ\"); }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("L(new byte[]{ 0xFF, 0x5A, 0 })");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Octal_high_byte_string_escape_lowers_to_byte_array()
    {
        // `\377` (octal 255) is also > 0x7F — same byte-array lowering.
        var src = WriteTemp("int puts(char*s); int main() { return puts(\"\\377\"); }");
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("L(new byte[]{ 0xFF, 0 })");
        }
        finally { File.Delete(src); }
    }

    // ---- extern -----------------------------------------------------------

    [Fact]
    public void Extern_variable_declaration_emits_no_field()
    {
        // `extern int x;` declares without defining — no storage emitted. The
        // real definition (`int x = 5;`) emits the single field.
        var src = WriteTemp("""
            extern int x;
            int x = 5;
            int main() { return x; }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // exactly one field for x (from the definition, not the extern decl)
            var fieldCount = emitted.Split("public static int x").Length - 1;
            fieldCount.ShouldBe(1);
            emitted.ShouldContain("int x = 5");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Extern_function_prototype_emits_nothing()
    {
        // `extern int f(int);` is a prototype — emits nothing (C# methods hoist).
        var src = WriteTemp("""
            extern int f(int x);
            int f(int x) { return x + 1; }
            int main() { return f(41); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("static int f(int x)");
            // only one definition of f, not a stray prototype artifact
            (emitted.Split("int f(int x)").Length - 1).ShouldBe(1);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Extern_function_definition_emits_the_function()
    {
        // `extern T f(...) { ... }` — extern is the default function linkage, so
        // this is a normal definition.
        var src = WriteTemp("""
            extern int twice(int x) { return x * 2; }
            int main() { return twice(21); }
            """);
        try
        {
            Compiler.EmitCSharp(new[] { src }).ShouldContain("static int twice(int x)");
        }
        finally { File.Delete(src); }
    }

    // ---- comma operator -------------------------------------------------

    [Fact]
    public void Comma_operator_value_form_lowers_to_tuple()
    {
        // The typed IR LIFTS value-context comma operators to sequential
        // statements rather than emitting a C# tuple. `int x = (a=1, b=2, a+b)`
        // lowers to: `a = 1;` / `b = 2;` / `int x = a + b;` — the last operand
        // becomes the actual initializer.
        var src = WriteTemp("int main() { int a=0,b=0; int x = (a = 1, b = 2, a + b); return x; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            // Side-effect subexpressions lifted to statements:
            emitted.ShouldContain("a = 1;");
            emitted.ShouldContain("b = 2;");
            // The final value forms the initializer:
            emitted.ShouldContain("int x = a + b;");
            // Tuple form never produced:
            emitted.ShouldNotContain(".Item3");
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Comma_operator_statement_form_splits_into_statements()
    {
        // `a = 1, b = 2;` (result discarded) → two sequential statements.
        var src = WriteTemp("int main() { int a=0,b=0; a = 1, b = 2; return a + b; }");
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("a = 1;");
            emitted.ShouldContain("b = 2;");
            emitted.ShouldNotContain(".Item2");   // not the tuple form in stmt position
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void Call_argument_commas_stay_separators()
    {
        // A comma in a call argument list is a separator, NOT the comma
        // operator — `f(a, b)` is two args, no tuple.
        var src = WriteTemp("""
            int add(int x, int y) { return x + y; }
            int main() { return add(2, 3); }
            """);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { src });
            emitted.ShouldContain("add(2, 3)");
            emitted.ShouldNotContain(".Item2");
        }
        finally { File.Delete(src); }
    }

}
