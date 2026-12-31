#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// Library-mode (<c>-shared</c>) end-to-end tests: drives
/// <c>Compiler.EmitCSharp(emit: EmitMode.SharedLib)</c> on an inline C string,
/// compiles the result with Roslyn as a <c>DynamicallyLinkedLibrary</c>,
/// loads the assembly, and reflects on the metadata to verify:
/// <list type="bullet">
///   <item>Non-static C functions show up under <c>DotCcExports</c>
///     with the <c>[UnmanagedCallersOnly]</c> attribute and the expected
///     <c>EntryPoint</c> name.</item>
///   <item><c>static</c> C functions are NOT exported.</item>
///   <item>Calls between user functions inside <c>DotCcLib</c> are direct
///     method calls (no function-pointer dance needed).</item>
/// </list>
/// We don't run the actual NativeAOT publish here — that's a 30+ second
/// pipeline step. These tests only verify that the C# emit shape is
/// well-formed and the metadata matches what NativeAOT will export.
/// </summary>
public sealed class LibraryModeTests
{
    /// <summary>GH #253: an emitted library takes a file-scope static's address with
    /// <c>Unsafe.AsPointer(ref staticField)</c>, sound only while the static cannot move.
    /// <see cref="CompileLibrary"/> must therefore load non-collectibly (a collectible
    /// load context keeps statics in a movable array), and the address must survive a
    /// compacting GC.</summary>
    [Fact]
    public unsafe void A_static_objects_address_survives_a_compacting_gc()
    {
        var tempC = Path.GetTempFileName() + ".c";
        File.WriteAllText(tempC, """
            struct pair { long a; long b; };
            static struct pair g = { 1, 2 };
            long *where(void) { return &g.b; }
            """);
        try
        {
            var program = Compiler.EmitCSharp(new[] { tempC }, includeDirs: null, defines: null, emit: EmitMode.SharedLib);
            var asm = CompileLibrary(program);
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm).ShouldNotBeNull().IsCollectible.ShouldBeFalse();

            var where = (delegate*<long*>)asm.GetType("DotCcUser.DotCcLib", throwOnError: true).ShouldNotBeNull()
                .GetMethod("where", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).ShouldNotBeNull()
                .MethodHandle.GetFunctionPointer();
            var before = where();
            (*before).ShouldBe(2L);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            ((nint)where()).ShouldBe((nint)before);
            (*before).ShouldBe(2L);
        }
        finally
        {
            File.Delete(tempC);
        }
    }

    [Fact]
    public void Lib_mode_emits_unmanagedcallersonly_for_extern_functions()
    {
        var tempC = Path.GetTempFileName() + ".c";
        File.WriteAllText(tempC, """
            int add(int a, int b) { return a + b; }
            double scale(double v, double k) { return v * k; }

            static int helper(int x) { return x * 2; }

            int double_it(int x) { return helper(x); }
            """);
        try
        {
            var program = Compiler.EmitCSharp(
                new[] { tempC },
                includeDirs: null,
                defines: null,
                emit: EmitMode.SharedLib);

            // Quick textual sanity checks before doing the heavier Roslyn compile.
            program.ShouldContain("internal static class DotCcLib");
            program.ShouldContain("public static class DotCcExports");
            program.ShouldContain("[System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"add\"");
            program.ShouldContain("[System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"scale\"");
            program.ShouldContain("[System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = \"double_it\"");
            // helper is `static` — internal linkage, no export.
            program.ShouldNotContain("EntryPoint = \"helper\"");

            // Compile as a library and reflect.
            var asm = CompileLibrary(program);

            var exports = asm.GetType("DotCcExports", throwOnError: true)!;
            var dotCcLib = asm.GetType("DotCcUser.DotCcLib", throwOnError: true)!;

            // Each export should have UnmanagedCallersOnly with EntryPoint == name.
            AssertExport(exports, name: "add", expectedParamCount: 2);
            AssertExport(exports, name: "scale", expectedParamCount: 2);
            AssertExport(exports, name: "double_it", expectedParamCount: 1);

            // helper should be present in DotCcLib but absent from DotCcExports.
            dotCcLib.GetMethod("helper", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .ShouldNotBeNull();
            exports.GetMethod("helper", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .ShouldBeNull();
        }
        finally
        {
            File.Delete(tempC);
        }
    }

    /// <summary>The exports are public methods, so every type of the program that a signature names is public too (GH #658):
    /// a struct by address and by value, an enum, a union, one that is only declared. Called as a C program does, through the
    /// native entry points.</summary>
    [Fact]
    public unsafe void An_exported_function_may_have_any_type_of_the_program_in_its_signature()
    {
        var tempC = Path.GetTempFileName() + ".c";
        File.WriteAllText(tempC, """
            struct pair { int a, b; };
            struct pairs { struct pair p[2]; struct pair *last; };
            struct opaque;
            union word { int i; float f; };
            enum color { RED, GREEN };
            int sum(const struct pair *p) { return p->a + p->b; }
            struct pair swapped(struct pair p) { return (struct pair){ p.b, p.a }; }
            struct pair *second(struct pairs *ps) { ps->last = &ps->p[1]; return ps->last; }
            enum color other(enum color c) { return c == RED ? GREEN : RED; }
            int bits(union word w) { return w.i; }
            int known(struct opaque *o) { return o != 0; }
            int apply(int (*f)(const struct pair *), const struct pair *p) { return f(p); }
            """);
        try
        {
            var exports = CompileLibrary(Compiler.EmitCSharp([tempC], emit: EmitMode.SharedLib)).GetType("DotCcExports", throwOnError: true).ShouldNotBeNull();
            nint Entry(string name) => exports.GetMethod(name, BindingFlags.Static | BindingFlags.Public).ShouldNotBeNull().MethodHandle.GetFunctionPointer();

            // Two ints fill a register as one long does.
            var pairs = stackalloc int[6] { 1, 2, 3, 4, 0, 0 };
            ((delegate* unmanaged<int*, int>)Entry("sum"))(pairs).ShouldBe(3);
            ((delegate* unmanaged<long, long>)Entry("swapped"))(5 | 6L << 32).ShouldBe(6 | 5L << 32);
            (((delegate* unmanaged<int*, int*>)Entry("second"))(pairs) == pairs + 2).ShouldBeTrue();
            ((delegate* unmanaged<int, int>)Entry("other"))(0).ShouldBe(1);
            ((delegate* unmanaged<int, int>)Entry("bits"))(42).ShouldBe(42);
            ((delegate* unmanaged<nint, int>)Entry("known"))(8).ShouldBe(1);
        }
        finally
        {
            File.Delete(tempC);
        }
    }

    [Fact]
    public void Lib_mode_does_not_require_main()
    {
        var tempC = Path.GetTempFileName() + ".c";
        File.WriteAllText(tempC, "int foo(int x) { return x + 1; }");
        try
        {
            // Should NOT throw "no `main` function defined" in library mode.
            var program = Compiler.EmitCSharp(
                new[] { tempC },
                includeDirs: null,
                defines: null,
                emit: EmitMode.SharedLib);
            program.ShouldContain("EntryPoint = \"foo\"");
        }
        finally
        {
            File.Delete(tempC);
        }
    }

    [Fact]
    public void Lib_mode_global_initializer_can_name_a_library_function()
    {
        // A file-scope function-pointer table (a Python PyMethodDef array, Lua's
        // luaL_Reg) is a DotCcGlobals initializer naming DotCcLib methods; it only
        // binds if the library shell surfaces DotCcLib by bare name.
        var tempC = Path.GetTempFileName() + ".c";
        File.WriteAllText(tempC, """
            static int twice(int x) { return 2 * x; }
            static int square(int x) { return x * x; }
            typedef int (*unop)(int);
            static unop table[] = { twice, square };
            int apply(int i, int v) { return table[i](v); }
            """);
        try
        {
            var program = Compiler.EmitCSharp(
                new[] { tempC },
                includeDirs: null,
                defines: null,
                emit: EmitMode.SharedLib);
            var asm = CompileLibrary(program);
            var apply = asm.GetType("DotCcUser.DotCcLib", throwOnError: true).ShouldNotBeNull()
                .GetMethod("apply", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).ShouldNotBeNull();
            apply.Invoke(null, new object[] { 1, 7 }).ShouldBe(49);
        }
        finally
        {
            File.Delete(tempC);
        }
    }

    internal static Assembly CompileLibrary(string csharpSource)
        => CompileLibrary(csharpSource, "DotCCLibTest_" + Guid.NewGuid().ToString("N"),
                          new AssemblyLoadContext($"dotcc-lib-{Guid.NewGuid():N}", isCollectible: false)).Assembly;

    /// <summary>Compile a library named <paramref name="assemblyName"/> into
    /// <paramref name="loadContext"/>: the loaded assembly, and a reference to its image, for a
    /// program that links against it.</summary>
    internal static (Assembly Assembly, MetadataReference Reference) CompileLibrary(
        string csharpSource, string assemblyName, AssemblyLoadContext loadContext)
    {
        // NON-collectible on purpose, for the reason FixtureRunner gives (GH #253): an
        // emitted library takes the address of a file-scope static through
        // `Unsafe.AsPointer(ref staticField)` (`PyModule_Create(&spammodule)`), which is
        // only sound in non-moving storage. A collectible ALC keeps statics in a movable
        // managed array, so a GC inside the callee (PyModule_Create2 allocates before it
        // reads `m_slots`) can relocate the struct and leave the pointer reading whatever
        // moved in: the shim then saw a non-null `m_slots` on a module that has none.
        var image = CompileImage(csharpSource, assemblyName);
        return (EmittedCSharp.Load(image, loadContext), MetadataReference.CreateFromImage(image));
    }

    /// <summary>Compile a library named <paramref name="assemblyName"/> against
    /// <paramref name="extraReferences"/> (the managed libraries it links) to its image, without
    /// loading it: for a library a program loads itself, through <c>dlopen</c>.</summary>
    internal static byte[] CompileImage(
        string csharpSource, string assemblyName, IReadOnlyList<MetadataReference>? extraReferences = null) =>
        EmittedCSharp.CompileLibrary(csharpSource, assemblyName, extraReferences ?? []);

    private static void AssertExport(Type exportsType, string name, int expectedParamCount)
    {
        var method = exportsType.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        method.ShouldNotBeNull($"DotCcExports.{name} should exist");
        method!.GetParameters().Length.ShouldBe(expectedParamCount);

        // UnmanagedCallersOnly is the marker NativeAOT picks up.
        var attr = method.GetCustomAttributes()
            .FirstOrDefault(a => a.GetType().FullName == "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute");
        attr.ShouldNotBeNull($"DotCcExports.{name} should have [UnmanagedCallersOnly]");

        // Verify the EntryPoint property matches the C-source function name.
        var entryPoint = (string?)attr!.GetType()
            .GetField("EntryPoint")!
            .GetValue(attr);
        entryPoint.ShouldBe(name);
    }
}
