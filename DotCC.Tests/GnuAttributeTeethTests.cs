#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// What the GNU attributes do: the ones with a lowering act, in both the
/// <c>__attribute__((x))</c> and the <c>[[gnu::x]]</c> spelling, the ones that would change
/// what a program does and have none warn, and the hints are silent. End to end in the
/// <c>gnu-attribute-effects/</c> fixture.
/// </summary>
[Collection("Console")]
public sealed class GnuAttributeTeethTests
{
    private const string Suppressed = "#pragma warning disable CS0168, CS0219";

    /// <summary>The program's own part of the emitted C#, and what went to stderr.</summary>
    private static (string Cs, string Stderr) Emit(string body, WarningFlags warnings = WarningFlags.Default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-attrteeth-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        var prior = Console.Error;
        var sw = new StringWriter();
        Console.SetError(sw);
        try
        {
            var emitted = Compiler.EmitCSharp(new[] { path }, warnings: warnings);
            var at = emitted.IndexOf("// ---- Embedded DotCC.Libc runtime", StringComparison.Ordinal);
            return (at < 0 ? emitted : emitted[..at], sw.ToString());
        }
        finally { Console.SetError(prior); File.Delete(path); }
    }

    private static int Count(string text, string part) => Regex.Count(text, Regex.Escape(part));

    [Theory]
    [InlineData("__attribute__((deprecated)) void f(void) { }")]
    [InlineData("__attribute__((__deprecated__)) void f(void) { }")]
    [InlineData("[[gnu::deprecated]] void f(void) { }")]
    [InlineData("void f(void) __attribute__((deprecated)); void f(void) { }")]
    [InlineData("void __attribute__((deprecated)) f(void) { }")]
    [InlineData("void (__attribute__((deprecated)) f)(void) { }")]
    [InlineData("int * __attribute__((deprecated)) f(void) { return 0; }")]
    public void Deprecated_gives_obsolete(string function)
    {
        var (cs, _) = Emit(function + "\nint main(void) { return 0; }");
        cs.ShouldContain("[System.Obsolete]");
    }

    [Theory]
    [InlineData("__attribute__((deprecated(\"old\")))")]
    [InlineData("[[gnu::deprecated(\"old\")]]")]
    public void Deprecated_keeps_its_message(string spelling)
    {
        var (cs, _) = Emit($"{spelling} void f(void) {{ }}\nint main(void) {{ return 0; }}");
        cs.ShouldContain("[System.Obsolete(\"old\")]");
    }

    [Theory]
    [InlineData("__attribute__((warn_unused_result)) int f(void)")]
    [InlineData("__attribute__((__warn_unused_result__)) int f(void)")]
    [InlineData("[[gnu::warn_unused_result]] int f(void)")]
    public void Warn_unused_result_warns_about_a_discarded_result(string signature)
    {
        var (_, stderr) = Emit($"{signature} {{ return 1; }}\nint main(void) {{ f(); return 0; }}");
        stderr.ShouldContain("ignoring return value of 'f' declared with attribute 'warn_unused_result'");
    }

    [Fact]
    public void Warn_unused_result_after_a_declarator_reaches_the_definition()
    {
        var (_, stderr) = Emit("""
            int f(void) __attribute__((warn_unused_result));
            int f(void) { return 1; }
            int main(void) { f(); return 0; }
            """);
        stderr.ShouldContain("warn_unused_result");
    }

    [Theory]
    [InlineData("__attribute__((constructor))", "__attribute__((constructor(101)))")]
    [InlineData("__attribute__((__constructor__))", "__attribute__((__constructor__(101)))")]
    [InlineData("[[gnu::constructor]]", "[[gnu::constructor(101)]]")]
    public void A_constructor_runs_before_main_by_priority(string plain, string prioritized)
    {
        var (cs, _) = Emit($$"""
            {{plain}} static void later(void) { }
            {{prioritized}} static void sooner(void) { }
            int main(void) { return 0; }
            """);
        Regex.IsMatch(cs, @"sooner\(\);\s+(DotCcProgram\.)?later\(\);").ShouldBeTrue(cs);
    }

    [Theory]
    [InlineData("static void c(void) __attribute__((constructor)); static void c(void) { }")]
    [InlineData("static void c(void) { } static void c(void) __attribute__((constructor));")]
    public void A_prototypes_constructor_reaches_the_definition(string declarations)
    {
        var (cs, _) = Emit(declarations + "\nint main(void) { return 0; }");
        Regex.IsMatch(cs, @"\bc\(\);").ShouldBeTrue(cs);
    }

    [Theory]
    [InlineData("int x __attribute__((unused)) = 1;")]
    [InlineData("int x __attribute__((__unused__)) = 1;")]
    [InlineData("__attribute__((unused)) int x = 1;")]
    [InlineData("int __attribute__((unused)) x = 1;")]
    [InlineData("[[gnu::unused]] int x = 1;")]
    [InlineData("int y = 0, x __attribute__((unused)) = 1;")]
    public void Unused_on_a_local_suppresses_the_unused_warning(string declaration)
    {
        var (cs, _) = Emit($"int main(void) {{ {declaration} return 0; }}");
        cs.ShouldContain(Suppressed);
    }

    [Theory]
    [InlineData("int f(int a __attribute__((unused))) { return 0; }")]
    [InlineData("__attribute__((unused)) static int f(void) { return 0; }")]
    [InlineData("static int g __attribute__((unused)) = 1; int f(void) { return 0; }")]
    public void Unused_elsewhere_changes_nothing(string declaration)
    {
        var (cs, stderr) = Emit(declaration + "\nint main(void) { return 0; }");
        cs.ShouldNotContain(Suppressed);
        stderr.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("__attribute__((fallthrough));")]
    [InlineData("__attribute__((__fallthrough__));")]
    [InlineData("[[gnu::fallthrough]];")]
    public void Fallthrough_satisfies_the_implicit_fallthrough_warning(string marker)
    {
        var (_, stderr) = Emit($$"""
            int main(void) {
                int n = 0;
                switch (n) {
                case 0: n++; {{marker}}
                case 1: n++; break;
                }
                return n;
            }
            """, WarningFlags.Default | WarningFlags.ImplicitFallthrough);
        stderr.ShouldNotContain("fall through");
    }

    [Theory]
    [InlineData("typedef unsigned int u __attribute__((mode(DI)));", "mode")]
    [InlineData("typedef int v __attribute__((vector_size(16)));", "vector_size")]
    [InlineData("void c(int *p) { } int f(void) { int x __attribute__((cleanup(c))) = 0; return x; }", "cleanup")]
    [InlineData("__attribute__((destructor)) static void d(void) { }", "destructor")]
    [InlineData("void g(void) { } void a(void) __attribute__((alias(\"g\")));", "alias")]
    [InlineData("static void r(void) { } void i(void) __attribute__((ifunc(\"r\")));", "ifunc")]
    [InlineData("static void w(void) __attribute__((weakref(\"g\")));", "weakref")]
    [InlineData("__attribute__((__weak__)) int w(void) { return 0; }", "weak")]
    [InlineData("union __attribute__((transparent_union)) U { int i; };", "transparent_union")]
    [InlineData("struct S { int i; } __attribute__((scalar_storage_order(\"big-endian\")));", "scalar_storage_order")]
    [InlineData("[[gnu::weak]] int w(void) { return 0; }", "weak")]
    [InlineData("int f(void) { [[gnu::mode(DI)]] int x = 0; return x; }", "mode")]
    public void An_attribute_without_a_lowering_warns_once_per_use(string declaration, string name)
    {
        var (_, stderr) = Emit(declaration + "\nint main(void) { return 0; }");
        Count(stderr, $"'{name}' attribute directive ignored").ShouldBe(1, stderr);
    }

    [Fact]
    public void Each_use_warns()
    {
        var (_, stderr) = Emit("""
            struct __attribute__((transparent_union)) S { int a __attribute__((mode(SI))), b __attribute__((mode(SI))); };
            int main(void) { return 0; }
            """);
        Count(stderr, "'mode' attribute directive ignored").ShouldBe(2, stderr);
        Count(stderr, "'transparent_union' attribute directive ignored").ShouldBe(1, stderr);
    }

    [Theory]
    [InlineData("noinline")]
    [InlineData("format(printf, 1, 2)")]
    [InlineData("nonnull")]
    [InlineData("pure")]
    [InlineData("const")]
    [InlineData("section(\"x\")")]
    [InlineData("visibility(\"hidden\")")]
    [InlineData("cold, hot, used, malloc, nothrow")]
    public void A_hint_is_silent(string attribute)
    {
        var (_, stderr) = Emit($$"""
            __attribute__(({{attribute}})) int f(const char *s, ...) { return s != 0; }
            int main(void) { return f("x") == 0; }
            """);
        stderr.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("[[gnu::noreturn]]")]
    [InlineData("[[gnu::__noreturn__]]")]
    public void Gnu_noreturn_in_brackets_marks_the_function_under_c23(string spelling)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-attrteeth-{Guid.NewGuid():N}.c");
        File.WriteAllText(path, $"{spelling} void die(void) {{ for (;;) {{ }} }}\nint main(void) {{ return 0; }}");
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, dialect: CDialect.Parse("c23"));
            cs.ShouldContain("[System.Diagnostics.CodeAnalysis.DoesNotReturn]");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("[[maybe_unused]] int x = 1;")]
    [InlineData("[[vendor::mode(DI)]] int x = 1;")]
    public void Standard_and_other_vendors_attributes_are_not_gnu_ones(string declaration)
    {
        var (_, stderr) = Emit($"int main(void) {{ {declaration} return 0; }}");
        stderr.ShouldBeEmpty();
    }
}
