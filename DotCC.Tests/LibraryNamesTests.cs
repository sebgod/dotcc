#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The back ends lower some calls of the C library by name: <c>printf</c> becomes a chain of calls, <c>atomic_load</c> another
/// method, a <c>malloc</c> that is freed in its function a stack buffer. That is for the library's functions, and a program can
/// have a function or a variable of any of those names (GH #656, <c>IrModule.CallsLibrary</c>). End-to-end in
/// <c>own-library-names/</c> (gcc-matched) and <c>ProgramNamesWinTests</c>.
/// </summary>
[Collection("LibraryNames")]
public sealed class LibraryNamesTests
{
    private static T With<T>(string[] units, Func<string[], T> compile)
    {
        var folder = Directory.CreateTempSubdirectory("dotcc-libnames-").FullName;
        try
        {
            var paths = units.Select((text, i) => Path.Combine(folder, $"{(char)('a' + i)}{(text.StartsWith("//zig", StringComparison.Ordinal) ? ".zig" : ".c")}")).ToArray();
            foreach (var (path, text) in paths.Zip(units)) { File.WriteAllText(path, text); }
            return compile(paths);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>The program's own functions and objects.</summary>
    private static string Program(params string[] units)
    {
        var emitted = With(units, paths => Compiler.EmitCSharp(paths));
        var from = emitted.IndexOf("static class DotCcProgram", StringComparison.Ordinal);
        return emitted[from..emitted.IndexOf("static class Cond", from, StringComparison.Ordinal)];
    }

    private static string Wat(params string[] units) => With(units, paths => Compiler.EmitWat(paths));

    /// <summary>Compile each unit to an object, and link the objects.</summary>
    private static string Link(params string[] units) => With(units, paths => Compiler.LinkObjects(paths.Select(path =>
    {
        var obj = Path.ChangeExtension(path, ".o.cs");
        File.WriteAllText(obj, Compiler.EmitObject(path));
        return obj;
    }).ToList()));

    [Theory]
    [InlineData("printf(41)")]
    [InlineData("fprintf(41)")]
    [InlineData("sprintf(41)")]
    [InlineData("snprintf(41)")]
    [InlineData("swprintf(41)")]
    [InlineData("scanf(41)")]
    [InlineData("sscanf(41)")]
    [InlineData("atomic_load(41)")]
    [InlineData("atomic_is_lock_free(41)")]
    [InlineData("__atomic_load_n(41)")]
    [InlineData("va_start(41)")]
    [InlineData("va_end(41)")]
    [InlineData("setjmp(41)")]
    public void A_function_of_the_program_s_is_called_as_any_other(string call)
    {
        var name = call[..call.IndexOf('(')];
        foreach (var linkage in new[] { "static ", "" })
        {
            Program($"{linkage}int {name}(int x) {{ return x + 1; }} int main(void) {{ return {call}; }}").ShouldContain($"return {call};");
            // Declared first, and defined later or in another unit.
            Program($"{linkage}int {name}(int x); int main(void) {{ return {call}; }} {linkage}int {name}(int x) {{ return x + 1; }}").ShouldContain($"return {call};");
        }
        Program($"int {name}(int x); int main(void) {{ return {call}; }}", $"int {name}(int x) {{ return x + 1; }}").ShouldContain($"return {call};");
        Program($"static int f(int x) {{ return x; }} static int (*{name})(int) = f; int main(void) {{ return {call}; }}").ShouldContain($"return {call};");
        Program($"int f(int (*{name})(int)) {{ return {call}; }} int main(void) {{ return 0; }}").ShouldContain($"return {call};");
    }

    private const string Buffer = "char *p = malloc(4); p[0] = 1; int r = p[0]; free(p); return r;";

    [Theory]
    [InlineData("static void *malloc(unsigned long n) { return 0; } static void free(void *p) { }")]
    [InlineData("void *malloc(unsigned long n) { return 0; } void free(void *p) { }")]
    [InlineData("#include <stdlib.h>\n#undef free\nstatic void release(void *p) { }\n#define free release\n")]
    public void A_buffer_of_the_program_s_own_malloc_is_not_put_on_the_stack(string functions)
        => Program($"{functions} int main(void) {{ {Buffer} }}").ShouldNotContain("stackalloc");

    /// <summary>Whether <c>malloc</c> is the library's is known when all units are.</summary>
    [Fact]
    public void A_malloc_defined_in_a_later_unit_is_the_program_s()
    {
        const string main = "#include <stdlib.h>\nint main(void) { " + Buffer + " }";
        Program(main).ShouldContain("stackalloc");
        Program(main, "void *malloc(unsigned long n) { return 0; } void free(void *p) { }").ShouldNotContain("stackalloc");
        // Another unit's own is no other's.
        Program(main, "static void *malloc(unsigned long n) { return 0; } int f(void) { return malloc(1) != 0; }").ShouldContain("stackalloc");
    }

    /// <summary>One unit's <c>static</c> function leaves the library's to the others.</summary>
    [Fact]
    public void A_unit_with_its_own_printf_leaves_the_library_s_to_the_others()
    {
        const string main = "#include <stdio.h>\nint f(void); int main(void) { return printf(\"%d\", f()); }";
        const string own = "static int printf(int x) { return x; } int f(void) { return printf(1); }";
        var program = Program(main, own);
        program.ShouldContain("return printf(\"%d\\0\"u8).Arg(f()).Done();");
        program.ShouldContain("return printf__1(1);");
        var wat = Wat(main, own);
        wat.ShouldContain("call $printf__1");
        wat.ShouldContain("call $__pf_int_s");
    }

    [Fact]
    public void A_printf_with_other_parameters_is_the_program_s_in_an_object_too()
    {
        const string declared = "void printf(int fd, const char *format, ...); int main(void) { printf(1, \"%d\", 2); return 0; }";
        const string defined = "void printf(int fd, const char *format, ...) { }";
        Program(declared, defined).ShouldContain("printf(1, ");
        var linked = Link(declared, defined);
        linked.ShouldContain("printf(1, ");
        linked.ShouldNotContain(".Arg(2)");
        Link("int atomic_load(int *p); int main(void) { int x = 1; return atomic_load(&x); }", "int atomic_load(int *p) { return *p; }")
            .ShouldContain("return atomic_load(&x);");
    }

    /// <summary>An object is compiled without the others, so what it lowers in place is the library's for good.</summary>
    [Theory]
    [InlineData("#include <stdio.h>\nint main(void) { return printf(\"x\"); }", "int printf(const char *format, ...) { return 0; }", "printf")]
    [InlineData("#include <stdlib.h>\nint main(void) { " + Buffer + " }", "void *malloc(unsigned long n) { return 0; }", "malloc")]
    public void An_object_that_defines_what_another_took_for_the_library_s_does_not_link(string user, string definer, string name)
        => Should.Throw<CompileException>(() => Link(user, definer)).Message
            .ShouldContain($"'b.o.cs' defines '{name}', which 'a.o.cs' takes for the C library's (compile the two in one step)");

    /// <summary>Any other function of the library's that another object defines is that object's, as for a C linker.</summary>
    [Fact]
    public void An_object_s_own_puts_replaces_the_library_s()
    {
        Link("#include <stdio.h>\nint main(void) { return puts(\"x\"); }", "int puts(const char *s) { return 42; }").ShouldContain("static unsafe int puts(byte* s)");
        Link("struct s { int a; }; void *malloc(unsigned long); struct s *f(void) { return malloc(sizeof(struct s)); } int main(void) { return f() != 0; }",
            "void *malloc(unsigned long n) { return 0; }").ShouldContain("malloc(((ulong)(sizeof(s))))");
    }

    /// <summary><c>&lt;dlfcn.h&gt;</c>'s <c>dlsym</c> gives native code, and the program's own what it says.</summary>
    [Fact]
    public void The_program_s_own_dlsym_gives_a_managed_function()
    {
        const string use = "int main(void) { int (*f)(void) = (int (*)(void))dlsym(0, \"x\"); return f(); }";
        Program("static int one(void) { return 1; } static void *dlsym(void *h, const char *n) { return (void *)one; } " + use).ShouldNotContain("unmanaged");
        Program("#include <dlfcn.h>\n" + use).ShouldContain("delegate* unmanaged[Cdecl]<int>");
    }

    /// <summary>The wat target knows <c>stdout</c> and <c>stderr</c> by name, for the library's two objects.</summary>
    [Fact]
    public void A_parameter_named_stderr_is_the_stream_it_is_given()
    {
        var wat = Wat("#include <stdio.h>\nint f(FILE *stderr) { return fprintf(stderr, \"x\"); } int main(void) { return f(stdout); }");
        wat.ShouldContain("call $fprintf");
        Wat("#include <stdio.h>\nint main(void) { return fprintf(stderr, \"x\"); }").ShouldNotContain("call $fprintf");
    }

    /// <summary>After <c>main</c> the library's <c>exit</c> runs, not a function that the program calls so.</summary>
    [Fact]
    public void The_program_ends_without_its_own_exit()
    {
        var wat = Wat("static int n; static void exit(int x) { n = x; } int main(void) { exit(3); return n; }");
        wat.ShouldContain("call $exit");
        wat[wat.IndexOf("(func $_start", StringComparison.Ordinal)..].ShouldNotContain("call $exit");
    }

    [Theory]
    [InlineData("fn printf(x: u8) u8 { return x + 1; } pub fn main() u8 { return printf(41); }", "return printf(41);")]
    [InlineData("fn atomic_load(p: *u8) u8 { return p.*; } pub fn main() u8 { var x: u8 = 4; return atomic_load(&x); }", "return atomic_load(&x);")]
    [InlineData("export fn sprintf(x: c_int) c_int { return x; } pub fn main() u8 { return @intCast(sprintf(41)); }", "sprintf(41)")]
    public void A_zig_function_is_called_as_any_other(string source, string expected) => Program("//zig\n" + source).ShouldContain(expected);
}
