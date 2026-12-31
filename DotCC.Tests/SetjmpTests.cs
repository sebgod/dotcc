#nullable enable

using System;
using System.IO;
using System.Linq;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// A <c>setjmp</c> returns again after each <c>longjmp</c> to its buffer, as long as its function runs (C11 7.13.2.1p2), so what can
/// run after it has to be in the <c>try</c>: the rest of its statement list, or of the function (GH #662). End to end in the
/// <c>setjmp-*</c> fixtures.
/// </summary>
[Collection("Setjmp")]
public sealed class SetjmpTests
{
    private const string Head = "#include <setjmp.h>\n#include <stdio.h>\n#include <stdlib.h>\nstatic jmp_buf b, c;\nvoid work(void);\n";

    private static T Compiled<T>(string body, Func<string, T> compile)
    {
        var src = Path.Combine(Path.GetTempPath(), $"dotcc-sj-{Guid.NewGuid():N}.c");
        File.WriteAllText(src, Head + body);
        try { return compile(src); }
        finally { File.Delete(src); }
    }

    /// <summary>The C# of the function <c>f</c>, without its indentation.</summary>
    private static string F(string body)
    {
        var emitted = Compiled(body + "\nint main(void) { return 0; }\n", src => Compiler.EmitCSharp(new[] { src }));
        var from = emitted.IndexOf(" f(", StringComparison.Ordinal);
        var to = emitted.IndexOf(" main(", from, StringComparison.Ordinal);
        return string.Join("\n", emitted[from..to].Split('\n').Select(l => l.Trim()));
    }

    /// <summary>What the <c>try</c> of the one region in <paramref name="function"/> holds.</summary>
    private static string InTry(string function)
    {
        function.Split("\ntry\n").Length.ShouldBe(2, function);
        var from = function.IndexOf("\ntry\n", StringComparison.Ordinal);
        return function[from..function.IndexOf("\ncatch (Libc.LongJmpException __jmp)", from, StringComparison.Ordinal)];
    }

    private static string Wat(string body) => Compiled(body, src => Compiler.EmitWat(new[] { src }));

    [Fact]
    public void What_follows_the_handler_is_in_the_try()
    {
        var f = F("int f(void) { if (setjmp(b)) { return 42; } work(); return 1; }");
        f.ShouldContain("""
            long __sjframe = Libc.__setjmp_frame();
            int __sjval = Libc.setjmp(b, __sjframe, 1);
            __setjmp_1:
            try
            {
            if (__sjval != 0)
            {
            return 42;
            }
            work();
            return 1;
            }
            catch (Libc.LongJmpException __jmp) when (__jmp.Frame == __sjframe && __jmp.Point == 1)
            {
            __sjval = __jmp.Value;
            goto __setjmp_1;
            }
            """.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("if (setjmp(b) == 0) { work(); }", "if (__sjval == 0)")]
    [InlineData("if (0 != setjmp(b)) puts(\"back\"); else work();", "if (0 != __sjval)")]
    [InlineData("if (!setjmp(b)) work();", "if (__sjval == 0)")]
    [InlineData("if (setjmp(b) >= 3) return 3;", "if (__sjval >= 3)")]
    [InlineData("int r; if ((r = setjmp(b)) != 0) return r;", "if ((r = __sjval) != 0)")]
    [InlineData("if (setjmp(b) && rand()) return 3;", "if (__sjval != 0 && rand() != 0)")]
    [InlineData("int r = setjmp(b); if (r) return r;", "int r = __sjval;")]
    [InlineData("unsigned char r = setjmp(b); if (r) return r;", "byte r = (byte)(__sjval);")]
    [InlineData("int r; r = setjmp(b);", "r = __sjval;")]
    [InlineData("struct { int code; } s; s.code = setjmp(b);", "s.code = __sjval;")]
    [InlineData("switch (setjmp(b)) { case 0: work(); break; default: return 5; }", "switch (__sjval)")]
    public void A_statement_reads_the_value_in_place_of_the_call(string statement, string emitted)
    {
        var body = InTry(F("int f(void) { " + statement + " work(); return 1; }"));
        body.ShouldContain(emitted);
        body.ShouldEndWith("work();\nreturn 1;\n}");
        body.ShouldNotContain("setjmp(b");
    }

    [Fact]
    public void A_statement_of_its_own_only_marks_the_place()
        => InTry(F("int f(void) { setjmp(b); work(); (void)setjmp(b); return 1; }").Split("__setjmp_2:")[0] + "\ncatch (Libc.LongJmpException __jmp)")
            .ShouldContain("work();");

    [Fact]
    public void A_variable_declared_before_it_is_not_initialized_again()
    {
        var f = F("int f(void) { int a = rand(), r = setjmp(b), z = r + 1; work(); return a + z; }");
        f.IndexOf("int a = rand();", StringComparison.Ordinal).ShouldBeLessThan(f.IndexOf("try", StringComparison.Ordinal), f);
        InTry(f).ShouldContain("int r = __sjval, z = r + 1;");
    }

    [Fact]
    public void A_loop_keeps_its_try_when_nothing_else_can_jump()
    {
        // printf cannot call longjmp, so nothing comes back once an iteration has ended.
        var f = F("void f(void) { for (int i = 0; i < 3; i++) { if (setjmp(b)) { continue; } work(); } printf(\"done\"); }");
        f.IndexOf("for (", StringComparison.Ordinal).ShouldBeLessThan(f.IndexOf("try", StringComparison.Ordinal), f);
        f.ShouldNotContain("__sjpoint");
        InTry(f).ShouldNotContain("done");
    }

    [Theory]
    [InlineData("{ if (setjmp(b)) { return; } } work();")]
    [InlineData("do { if (setjmp(b)) return; } while (0); work();")]
    [InlineData("while (rand() && (work(), 1)) { if (setjmp(b)) break; }")]
    [InlineData("for (int i = 0; i < 3; work()) { if (setjmp(b)) return; }")]
    [InlineData("if (rand()) { if (setjmp(b)) return; } qsort(b, 0, 1, (int (*)(const void *, const void *))work);")]
    [InlineData("if (rand()) { if (setjmp(b)) return; } raise(2);")]
    public void What_can_jump_after_its_statements_brings_the_function_into_the_try(string statements)
    {
        var f = F("#include <signal.h>\nvoid f(void) { " + statements + " }");
        f.ShouldContain("int __sjpoint = 0;");
        InTry(f).ShouldStartWith("\ntry\n{\nif (__sjpoint == 1)\ngoto __setjmp_1;");
        f.ShouldContain("when (__jmp.Frame == __sjframe)\n{\n__sjval = __jmp.Value;\n__sjpoint = __jmp.Point;\ngoto __setjmp_0;");
    }

    [Fact]
    public void Two_in_a_row_share_a_try()
    {
        // The work before the second may jump to it again after a longjmp to the first.
        var f = F("void f(void) { if (setjmp(b)) puts(\"b\"); work(); if (setjmp(c)) puts(\"c\"); work(); }");
        f.ShouldContain("int __sjval = Libc.setjmp(b, __sjframe, 1);");
        var body = InTry(f);
        body.ShouldStartWith("\ntry\n{\nif (__sjpoint == 2)\ngoto __setjmp_2;\nif (__sjval != 0)");
        body.ShouldContain("__sjval = Libc.setjmp(c, __sjframe, 2);\n__setjmp_2:");
    }

    [Fact]
    public void One_in_the_other_s_statement_has_a_try_of_its_own()
    {
        var f = F("void f(void) { if (setjmp(b) == 0) { if (setjmp(c) == 0) work(); else puts(\"c\"); } else puts(\"b\"); }");
        f.Split("\ntry\n").Length.ShouldBe(3, f);
        f.ShouldContain("__jmp.Point == 1");
        f.ShouldContain("__jmp.Point == 2");
    }

    [Fact]
    public void A_goto_over_it_is_in_the_try_with_its_label()
    {
        var body = InTry(F("int f(int x) { if (x) goto fail; if (setjmp(b)) goto fail; work(); return 0; fail: return -1; }"));
        body.ShouldContain("if (x != 0)\ngoto fail;");
        body.ShouldContain("fail:");
    }

    [Theory]
    [InlineData("while (setjmp(b) != 0) { rand(); }", "if (__sjval == 0)")]
    [InlineData("for (; setjmp(b) < 3; ) { rand(); }", "if (!(__sjval < 3))")]
    [InlineData("do { rand(); } while (setjmp(b));", "if (__sjval == 0)")]
    public void A_loop_tests_it_in_its_body(string loop, string test)
        => InTry(F("void f(void) { " + loop + " }")).ShouldContain(test + "\nbreak;");

    [Fact]
    public void A_variable_length_array_is_found_again()
    {
        var f = F("int f(int n) { if (n) { int a[n]; a[0] = 5; if (setjmp(b)) return a[0]; work(); } work(); return 0; }");
        var pointer = f.IndexOf("int* a", StringComparison.Ordinal);
        pointer.ShouldBeInRange(0, f.IndexOf("try", StringComparison.Ordinal), f);
        InTry(f).ShouldNotContain("int* a");
    }

    [Theory]
    [InlineData("int f(int x) { return x; } void g(void) { f(setjmp(b)); }")]
    [InlineData("int f(void) { return setjmp(b); }")]
    [InlineData("int f(int x) { if (x && setjmp(b)) return 1; return 0; }")]
    [InlineData("int f(void) { if (setjmp(b) == rand()) return 1; return 0; }")]
    [InlineData("void f(int *p) { *p++ = setjmp(b); }")]
    [InlineData("void f(int x) { do { if (x) continue; } while (setjmp(b)); }")]
    public void Where_more_is_under_way_it_is_refused(string function)
        => Should.Throw<CompileException>(() => F(function)).Message.ShouldContain("this use of setjmp is not supported");

    [Theory]
    [InlineData("int (*f)(jmp_buf) = setjmp;")]
    [InlineData("int f(void) { return &setjmp != 0; }")]
    public void It_is_no_value(string declaration)
        => Should.Throw<CompileException>(() => F(declaration)).Message.ShouldContain("it can only be called");

    [Fact]
    public void In_wasm_too_what_follows_the_handler_is_in_the_try()
    {
        var wat = Wat("void work(void) { longjmp(b, 1); } int main(void) { if (setjmp(b)) { return 42; } work(); return 1; }");
        var main = wat[wat.IndexOf("(func $main", StringComparison.Ordinal)..];
        var handler = main.IndexOf("catch $__longjmp", StringComparison.Ordinal);
        main.IndexOf("loop $__sj1", StringComparison.Ordinal).ShouldBeInRange(0, handler);
        main.IndexOf("call $work", StringComparison.Ordinal).ShouldBeInRange(0, handler);
    }

    [Fact]
    public void In_wasm_a_flow_graph_has_one_try_around_it()
    {
        var wat = Wat("void work(void) { longjmp(b, 1); } int main(void) { { int x = 1; if (setjmp(b)) { return x; } } { int y = 2; if (y) work(); } return 1; }");
        var main = wat[wat.IndexOf("(func $main", StringComparison.Ordinal)..];
        main.Split("catch $__longjmp").Length.ShouldBe(2);
        main.IndexOf("loop $__sj\n", StringComparison.Ordinal).ShouldBeLessThan(main.IndexOf("loop $__disp", StringComparison.Ordinal));
        // Control can come back into the first block after the second one ran, so x and y cannot share a local.
        main.ShouldContain("(local $x i32)");
        main.ShouldContain("(local $y i32)");
    }
}
