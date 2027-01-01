#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DotCC;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Always-on unit tests for the WebAssembly-text backend (<c>--target=wat</c> /
/// <see cref="Compiler.EmitWat"/>). They assert the SHAPE of the emitted module
/// text — no subprocess, since Process.Start is confined to opt-in oracle modes;
/// actually assembling (wat2wasm) and executing (node) the module is the opt-in
/// <c>WatOracleTests</c> in the functional suite. These cover the milestone-1
/// integer slice and that out-of-slice constructs fail loudly rather than
/// miscompile.
/// </summary>
[Collection("WatBackend")]
public sealed class WatBackendTests
{
    private static string Wat(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, body);
        try { return Compiler.EmitWat(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The body of the emitted function <paramref name="name"/>, one instruction per
    /// line without indentation.</summary>
    private static string Body(string wat, string name)
    {
        var start = wat.IndexOf($"(func ${name} ", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, $"no function ${name} in the module");
        var end = wat.IndexOf("\n  (func ", start, StringComparison.Ordinal);
        return string.Join('\n', wat[start..(end < 0 ? wat.Length : end)].Split('\n').Select(l => l.Trim()));
    }

    [Theory]
    [InlineData("int", "unsigned", "i32.shr_s")]
    [InlineData("int", "unsigned long long", "i32.shr_s")]
    [InlineData("long long", "unsigned", "i64.shr_s")]
    [InlineData("signed char", "unsigned", "i32.shr_s")]
    [InlineData("unsigned", "int", "i32.shr_u")]
    public void A_compound_shift_takes_the_type_of_its_left_operand(string left, string count, string shift)
    {
        // As `x >> n` does (C11 6.5.7p3): the count takes no part, so an unsigned one leaves a
        // signed shift arithmetic (GH #420).
        foreach (var step in new[] { "x >>= n;", "x = x >> n;", "s.m >>= n;" })
        {
            var wat = Wat($"struct S {{ {left} m; }} s;\nint f({left} x, {count} n) {{ {step} return (int)x; }}\nint main(void) {{ return f(1, 1); }}");
            var body = Body(wat, "f");
            body.ShouldContain(shift);
            body.ShouldNotContain(shift.EndsWith('s') ? shift[..^1] + "u" : shift[..^1] + "s");
        }
    }

    [Theory]
    [InlineData("unsigned char", "i32.const 255\ni32.and")]
    [InlineData("signed char", "i32.extend8_s")]
    [InlineData("short", "i32.extend16_s")]
    [InlineData("unsigned short", "i32.const 65535\ni32.and")]
    [InlineData("_Bool", "i32.const 0\ni32.ne")]
    public void An_increment_stores_and_yields_a_value_of_the_operands_type(string type, string narrowed)
    {
        // `++x` is `x += 1`, which converts the sum to the type of x (GH #420). A local and an
        // object in memory step the same way.
        foreach (var step in new[] { "++x", "x++", "++*p", "(*p)++" })
        {
            var wat = Wat($"int f({type} x, {type} *p) {{ return {step}; }}\nint main(void) {{ {type} v = 1; return f(v, &v); }}");
            Body(wat, "f").ShouldContain("i32.const 1\ni32.add\n" + narrowed);
        }
    }

    [Fact]
    public void A_zig_packed_struct_loads_its_fields_from_a_unit_that_holds_their_bits()
    {
        // `b` is bits 3..9 of a two-byte struct: the unit is the two bytes at 0, shifted by 3 and masked to 7 bits (GH #484).
        var wat = WatZig("""
            const P = packed struct { a: u3, b: u7 };
            fn b(p: *P) u7 { return p.b; }
            pub fn main() u8 {
                var v = P{ .a = 5, .b = 100 };
                return b(&v);
            }
            """);
        var body = Body(wat, "b");
        body.ShouldContain("i32.load16_u");
        body.ShouldContain("i32.const 3");
        body.ShouldContain("i32.const 127");
    }

    /// <summary>Emit wat for a Zig translation unit (the <c>.zig</c> extension routes
    /// <see cref="Compiler.EmitWat"/> to the Zig front-end, same shared IR + backend).</summary>
    private static string WatZig(string body)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.zig");
        File.WriteAllText(path, body);
        try { return Compiler.EmitWat(new[] { path }); }
        finally { File.Delete(path); }
    }

    /// <summary>The library's source is C17 whatever the program is: <c>malloc</c>, <c>sin</c> and most of the rest have
    /// <c>inline</c>, which C90 has as a name.</summary>
    [Theory]
    [InlineData("c90")]
    [InlineData("c99")]
    [InlineData("c23")]
    public void The_library_is_the_same_under_every_dialect(string std)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(path, """
            #include <math.h>
            #include <stdlib.h>
            int main(void) { double *p = (double *)malloc(8); *p = sin(0.5); return (int)*p; }
            """);
        try { (Compiler.EmitWat(new[] { path }, dialect: CDialect.Parse(std)) == Compiler.EmitWat(new[] { path })).ShouldBeTrue(); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_program_is_a_wasi_command_its_start_calls_main()
    {
        // The host runs a program through _start, as WASI runs a command: main, then its value
        // to proc_exit (the program uses neither exit nor atexit, so no libc exit comes along).
        var wat = Wat("int main(void){ return 0; }");
        wat.ShouldContain("(module");
        wat.ShouldContain("(func $main (result i32)");
        wat.ShouldContain("(func $_start\n    call $main\n    call $proc_exit\n  )");
        wat.ShouldContain("(export \"_start\" (func $_start))");
        wat.ShouldNotContain("(export \"main\"");
    }

    [Fact]
    public void A_main_that_takes_arguments_gets_them_from_args_get()
    {
        // main(argc, argv): the libc's __dotcc_argc and __dotcc_argv read WASI's args_get.
        var wat = Wat("int main(int argc, char **argv){ return argc + (argv[0] != 0); }");
        wat.ShouldContain("(func $_start\n    call $__dotcc_argc\n    call $__dotcc_argv\n    call $main");
        wat.ShouldContain("\"args_get\"");
        wat.ShouldContain("\"args_sizes_get\"");
    }

    [Fact]
    public void Constructors_run_before_main_by_priority()
    {
        // [[gnu::constructor]] (GCC's attribute, C23's namespaced spelling): _start calls each
        // before main, those with the lower priority first, then the rest in definition order.
        var wat = Wat("int putchar(int);\n"
            + "[[gnu::constructor]] static void late(void) { putchar('L'); }\n"
            + "[[gnu::constructor(101)]] static void early(void) { putchar('E'); }\n"
            + "int main(void){ return 0; }");
        wat.ShouldContain("(func $_start\n    call $early\n    call $late\n    call $main");
    }

    [Fact]
    public void A_constructor_with_empty_parens_takes_the_default_priority()
    {
        // `[[gnu::constructor()]]` is the call form with its optional priority absent:
        // still a constructor, ordered like the bare spelling (after a prioritized one).
        var wat = Wat("int putchar(int);\n"
            + "[[gnu::constructor()]] static void late(void) { putchar('L'); }\n"
            + "[[gnu::constructor(101)]] static void early(void) { putchar('E'); }\n"
            + "int main(void){ return 0; }");
        wat.ShouldContain("(func $_start\n    call $early\n    call $late\n    call $main");
    }

    [Fact]
    public void A_constructor_takes_no_parameters()
    {
        Should.Throw<CompileException>(() => Wat("[[gnu::constructor]] static void f(int x) { (void)x; }\nint main(void){ return 0; }"))
            .Message.ShouldContain("constructor 'f' must take no parameters");
    }

    [Fact]
    public void Exit_and_atexit_are_the_libcs()
    {
        // A program that registers an atexit function ends through the libc's exit, which calls
        // it (and flushes the streams) before proc_exit.
        var wat = Wat("#include <stdlib.h>\nint putchar(int);\nstatic void bye(void) { putchar('B'); }\n"
            + "int main(void){ atexit(bye); return 3; }");
        wat.ShouldContain("(func $atexit ");
        wat.ShouldContain("(func $exit ");
        wat.ShouldContain("call $main\n    call $exit");
    }

    [Fact]
    public void binary_arithmetic_lowers_post_order()
    {
        // 2, then (3 4 mul), then add — operands precede their operator on the stack.
        var wat = Wat("int main(void){ return 2 + 3 * 4; }");
        wat.ShouldContain("i32.const 2");
        wat.ShouldContain("i32.mul");
        wat.ShouldContain("i32.add");
    }

    [Fact]
    public void division_picks_signed_or_unsigned_from_the_operand()
    {
        Wat("int main(void){ int a=7,b=2; return a/b; }").ShouldContain("i32.div_s");
        Wat("int main(void){ unsigned a=7,b=2; return a/b; }").ShouldContain("i32.div_u");
    }

    [Fact]
    public void long_arithmetic_uses_i64_and_casts_back_with_wrap()
    {
        var wat = Wat("int main(void){ long a=5,b=6; return (int)(a*b); }");
        wat.ShouldContain("i64.mul");
        wat.ShouldContain("i32.wrap_i64");
    }

    [Fact]
    public void an_over_int_decimal_literal_is_typed_long()
    {
        // C99 6.4.4.1: a decimal constant that doesn't fit `int` climbs to `long`, so
        // it lowers to i64 — not a too-big `i32.const` (which wat2wasm rejects).
        var wat = Wat("int main(void){ long n = 10000000000; return (int)(n % 7); }");
        wat.ShouldContain("i64.const 10000000000");
        wat.ShouldNotContain("i32.const 10000000000");
    }

    [Fact]
    public void locals_are_declared_before_the_body()
    {
        var wat = Wat("int main(void){ int x = 41; return x + 1; }");
        wat.ShouldContain("(local $x i32)");
        wat.ShouldContain("local.set $x");
        wat.ShouldContain("local.get $x");
    }

    [Fact]
    public void Locals_of_disjoint_blocks_share_a_wasm_local_of_their_type()
    {
        // a and b are never alive at once, so b lives in a's wasm local (GH #276); r's block
        // encloses both, and the long gets an i64 of its own.
        var wat = Wat("int f(int c){ int r=0; if(c){ int a=c*2; r+=a; } else { int b=c+7; long w=b; r+=(int)w; } return r; }\n"
            + "int main(void){ return f(1); }");
        wat.ShouldContain("(local $r i32)\n    (local $a i32)\n    (local $w i64)\n");
        wat.ShouldNotContain("(local $b ");
        System.Text.RegularExpressions.Regex.Count(wat, @"local\.set \$a\n").ShouldBe(2);   // a = c*2, b = c+7
    }

    [Fact]
    public void A_local_holds_its_wasm_local_for_its_whole_block()
    {
        // c's lifetime is its block, entered before a's: a goto over c's declaration still finds
        // c's value, so a may not share it.
        var wat = Wat("int main(void){ int n=0,out=0; { again: { int a=1; if(n) goto use; out+=a; } int c=7;"
            + " use: out=out*10+c; if(n++==0) goto again; } return out; }");
        wat.ShouldContain("(local $c i32)");
        wat.ShouldContain("(local $a i32)");
    }

    [Fact]
    public void for_loop_emits_structured_block_and_loop()
    {
        var wat = Wat("int main(void){ int s=0; for(int i=0;i<3;i++) s+=i; return s; }");
        wat.ShouldContain("block $brk");
        wat.ShouldContain("loop $loop");
        wat.ShouldContain("block $cont");   // continue target / for-post sequencing
        wat.ShouldContain("br_if $brk");
    }

    [Fact]
    public void switch_lowers_to_nested_blocks_with_a_comparison_dispatch()
    {
        // A $swbrk block wraps per-section blocks; the dispatch compares the (cached)
        // subject to each case value and branches into the matching section.
        var wat = Wat("int f(int x){ switch(x){ case 1: return 1; case 2: return 2; default: return 0; } } int main(void){ return f(2); }");
        wat.ShouldContain("block $swbrk");
        wat.ShouldContain("block $sw");
        wat.ShouldContain("i32.eq");
        wat.ShouldContain("br_if $sw");
    }

    [Fact]
    public void break_in_a_switch_targets_the_switch_while_continue_targets_the_loop()
    {
        // A switch nested in a loop: `break` exits the switch ($swbrk), `continue`
        // steps the loop ($cont) — the switch never captures continue.
        var wat = Wat("int main(void){ int t=0; for(int i=0;i<3;i++){ switch(i){ case 0: continue; case 1: break; default: t++; } t+=10; } return t; }");
        wat.ShouldContain("br $swbrk");   // the switch's break
        wat.ShouldContain("br $cont");    // the switch's continue still steps the loop
    }

    [Fact]
    public void goto_using_function_lowers_to_a_cfg_dispatch_loop()
    {
        // A function with a label can't be emitted structurally; it becomes a CFG
        // dispatch loop ($__disp + a br_table on $__lbl).
        var wat = Wat("int f(int x){ int r=0; if(x<0) goto bad; r=x; return r; bad: return -1; } int main(void){ return f(-2); }");
        wat.ShouldContain("loop $__disp");
        wat.ShouldContain("br_table");
        wat.ShouldContain("(local $__lbl i32)");
    }

    [Fact]
    public void goto_free_function_keeps_the_structured_emit()
    {
        // No label -> no dispatch loop; the clean structured control flow is unchanged.
        var wat = Wat("int main(void){ int s=0; for(int i=0;i<3;i++) s+=i; return s; }");
        wat.ShouldNotContain("$__disp");
        wat.ShouldNotContain("$__lbl");
    }

    [Fact]
    public void A_switch_in_a_goto_function_dispatches_through_the_cfg()
    {
        // The subject goes into a local of its own once; a chain of CFG blocks compares it
        // with each case, and the sections fall into each other as C's do.
        var wat = Wat("int f(int x){ int r = 0; if (x < 0) goto neg; switch (x) { case 1: r = 10; case 2: r += 2; break; default: r = 99; } return r; neg: return -1; }\nint main(void){ return f(1); }");
        wat.ShouldContain("(local $__sw0 i32)");
        wat.ShouldContain("local.tee $__sw0");
        wat.ShouldContain("loop $__disp");
    }

    [Fact]
    public void A_value_waiting_in_a_scratch_is_not_overwritten_by_a_nested_one()
    {
        // `log_[li++] = v`: v waits in a scratch while the target's address is computed, and
        // that computation (li++ on a global) needs scratch locals of its own. It gets
        // $__t32_1, not the $__t32 holding v (which it used to overwrite with li).
        var wat = Wat("int log_[4]; int li;\nvoid record(int v){ log_[li++] = v; }\nint main(void){ record(7); return log_[0]; }");
        wat.ShouldContain("(local $__t32 i32)\n    (local $__t32_1 i32)");
        wat.ShouldContain("local.get $v\n    local.set $__t32\n");
    }

    [Fact]
    public void A_comma_operator_discards_all_but_its_last_operand()
    {
        // `(g(&a), g(&a), a * 10)`: each leading operand runs and its value is dropped;
        // a `(void)` cast drops its operand's value too.
        var wat = Wat("int g(int *p){ return ++*p; }\nint main(void){ int a = 1, b; (void)g(&a); b = (g(&a), g(&a), a * 10); return b; }");
        wat.ShouldContain("call $g\n    drop\n    global.get $__sp\n    call $g\n    drop\n    global.get $__sp\n    call $g\n    drop");
    }

    [Fact]
    public void switch_with_a_duffs_device_nested_case_fails_loud()
    {
        // A case label nested inside another statement (Duff's device) is unsupported
        // on wat (as on the C# backend) — fail loud rather than miscompile.
        Should.Throw<CompileException>(() => Wat(
            "int main(void){ int n=4,i=0; switch(n%2){ case 0: do { i++; case 1: i++; } while(--n>0); } return i; }"));
    }

    [Fact]
    public void direct_call_emits_dollar_name_and_param_signature()
    {
        var wat = Wat("int add(int a,int b){ return a+b; } int main(void){ return add(3,4); }");
        wat.ShouldContain("(func $add (param $a i32) (param $b i32) (result i32)");
        wat.ShouldContain("call $add");
    }

    [Fact]
    public void short_circuit_and_lowers_to_value_if()
    {
        Wat("int main(void){ int a=1,b=2; return a && b; }").ShouldContain("if (result i32)");
    }

    [Fact]
    public void block_shadowed_local_is_uniquified()
    {
        // Two C `i`s in nested scopes become distinct flat wasm locals — the wat
        // name legalizer forbids shadowing (flat function locals), so the inner one
        // is renamed.
        var wat = Wat("int main(void){ int i=1; { int i=2; return i; } }");
        wat.ShouldContain("(local $i i32)");
        wat.ShouldContain("(local $i__1 i32)");
    }

    [Fact]
    public void library_call_is_rejected_not_miscompiled()
    {
        // A libc call the wat libc has no source for (system: WASI cannot start a process)
        // fails loudly rather than miscompiling.
        Should.Throw<CompileException>(() => Wat("#include <stdlib.h>\nint main(void){ return system(\"ls\"); }"));
    }

    [Fact]
    public void printf_with_a_string_literal_format_expands_inline()
    {
        // A string-literal printf is expanded at the call site — no $printf function,
        // direct writes for literal runs, a formatting-helper call for the conversion.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"n=%d\\n\", 42); return 0; }");
        wat.ShouldContain("(import \"wasi_snapshot_preview1\" \"fd_write\"");
        wat.ShouldContain("call $__pf_int_s");      // the %d conversion
        wat.ShouldContain("call $__write");         // a literal run
        wat.ShouldNotContain("call $printf");       // not a runtime function
    }

    [Fact]
    public void printf_string_and_char_conversions_reuse_the_io_runtime()
    {
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%s%c\", \"hi\", 33); return 0; }");
        wat.ShouldContain("call $__emit_str");
        wat.ShouldContain("call $__emit_char");
    }

    [Fact]
    public void printf_field_width_passes_the_constant_through_to_the_formatter()
    {
        // Width/precision/flags are compile-time constants from the literal format —
        // resolved here (width 5, zero-pad mode 2) and handed to the formatter.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%05d\", 42); return 0; }");
        wat.ShouldContain("call $__pf_int_s");
        wat.ShouldContain("i32.const 5");   // the width immediate
    }

    [Fact]
    public void printf_h_and_hh_narrow_the_value_in_the_inline_expansion()
    {
        // C converts the promoted argument to short or char before printing it (C11 7.21.6.1p7).
        var signed = Wat("#include <stdio.h>\nint main(void){ int v = 300; printf(\"%hhd\", v); return 0; }");
        Body(signed, "main").ShouldContain("i32.extend8_s");
        var unsigned = Wat("#include <stdio.h>\nint main(void){ int v = -1; printf(\"%hu\", v); return 0; }");
        Body(unsigned, "main").ShouldContain("i32.const 65535");
    }

    [Fact]
    public void sprintf_expands_inline_with_a_buffer_sink()
    {
        // sprintf points the output sink at the destination buffer, runs the shared
        // expansion, then NUL-terminates — no $sprintf runtime function.
        var wat = Wat("#include <stdio.h>\nint main(void){ char b[16]; sprintf(b, \"%d\", 42); return 0; }");
        wat.ShouldContain("global.set $__ob");     // sink aimed at the buffer
        wat.ShouldContain("call $__sink_end");
        wat.ShouldNotContain("call $sprintf");
    }

    [Fact]
    public void fprintf_to_stdout_reuses_the_printf_expansion_at_the_default_fd()
    {
        // fprintf(stdout, …) is the same inline expansion as printf; stdout is the
        // sink's default fd (1), so no $__fd flip is emitted.
        var wat = Wat("#include <stdio.h>\nint main(void){ fprintf(stdout, \"n=%d\\n\", 42); return 0; }");
        wat.ShouldContain("call $__pf_int_s");
        wat.ShouldContain("call $__write");
        wat.ShouldNotContain("call $fprintf");        // not a runtime function
    }

    [Fact]
    public void fprintf_to_stderr_flips_the_sink_fd_to_2_and_restores_it()
    {
        // fprintf(stderr, …) points the sink at fd 2 for the duration of the call,
        // then restores fd 1 (stdout) so later prints are unaffected.
        var wat = Wat("#include <stdio.h>\nint main(void){ fprintf(stderr, \"e=%d\\n\", 7); return 0; }");
        wat.ShouldContain("(global $__fd");           // the selectable output fd
        wat.ShouldContain("i32.const 2");             // stderr fd
        wat.ShouldContain("global.set $__fd");
        wat.ShouldContain("global.get $__fd");        // $__write consults it
    }

    [Fact]
    public void fprintf_to_a_file_goes_through_the_libcs_streams()
    {
        // fopen (musl's, over the libc's open and WASI's path_open) gives a FILE the stdio layer
        // writes through; the program that opens one ends through exit, which flushes it.
        var wat = Wat("#include <stdio.h>\nint main(void){ FILE* f = fopen(\"x\", \"w\"); fprintf(f, \"hi\"); return 0; }");
        wat.ShouldContain("(func $fopen ");
        wat.ShouldContain("(func $open ");
        wat.ShouldContain("\"path_open\"");
        wat.ShouldContain("call $main\n    call $exit");
    }

    [Fact]
    public void zig_std_debug_print_lowers_to_a_void_fprintf_on_stderr()
    {
        // std.debug.print → fprintf(stderr, …), and that fprintf is VOID-typed (unlike
        // C's int fprintf) — so the expansion must route to fd 2 AND leave nothing on
        // the stack (a stray result would unbalance a void statement and the wasm
        // validator would reject the module). Pins the emission; the void stack-balance
        // is exercised at runtime by the libwabt harness.
        var wat = WatZig("const std = @import(\"std\");\npub fn main() void {\n    std.debug.print(\"x={d}\\n\", .{@as(i32, 5)});\n}\n");
        wat.ShouldContain("global.set $__fd");
        wat.ShouldContain("i32.const 2");            // stderr fd
        wat.ShouldContain("call $__pf_int_s");       // the {d} conversion
    }

    [Fact]
    public void printf_with_a_runtime_format_calls_the_libc()
    {
        // Only a string-literal format is expanded at compile time; any other is the libc's
        // printf, which reads it at run time and lays each conversion out through the same
        // formatter (the intrinsics its vsnprintf calls).
        var wat = Wat("#include <stdio.h>\nint main(void){ const char *f = \"%d\\n\"; printf(f, 1); printf(\"%d\\n\", 2); return 0; }");
        wat.ShouldContain("call $printf");
        wat.ShouldContain("(func $vsnprintf");
        wat.ShouldContain("call $__pf_int_s");
    }

    [Fact]
    public void library_units_keep_their_own_statics()
    {
        // musl's strtod.c and strtol.c each define a static strtox, with different signatures:
        // each unit calls its own, as two programs' units would.
        var wat = Wat("#include <stdlib.h>\nint main(void){ return (int)strtod(\"1.5\", 0) + (int)strtol(\"2\", 0, 10); }");
        wat.ShouldContain("(func $strtox ");
        wat.ShouldContain("(func $strtox__2 ");
    }

    [Fact]
    public void a_literal_printf_does_not_bring_the_libc_printf_in()
    {
        // The libc's printf is bound whenever a program calls printf, but a literal format
        // expands inline, so nothing reaches it, nor the stdout object it names, nor the
        // stream functions that object points at.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%d\\n\", 2); return 0; }");
        wat.ShouldNotContain("(func $printf");
        wat.ShouldNotContain("__stdio_write");
        wat.ShouldNotContain("(table");
        wat.ShouldNotContain("fd_seek");
    }

    [Fact]
    public void printf_evaluates_its_arguments_before_it_writes_and_returns_its_count()
    {
        // C evaluates every argument before the call, so what f prints comes first; the
        // expansion holds f's result in a local and returns the bytes it wrote.
        var wat = Wat("#include <stdio.h>\nint f(void){ return printf(\"x\"); }\nint main(void){ return printf(\"a%d\", f()); }");
        var main = wat[wat.IndexOf("(func $main", StringComparison.Ordinal)..];
        main.IndexOf("call $f", StringComparison.Ordinal).ShouldBeLessThan(main.IndexOf("call $__write", StringComparison.Ordinal));
        main.ShouldContain("global.get $__ocount");
    }

    [Fact]
    public void printf_conversions_the_expansion_cannot_lay_out_call_the_libc()
    {
        // A width or precision from an argument (*), %n, and '#' on a d/i/u/c/s conversion
        // (where C gives it no meaning) are the libc printf's to format.
        Wat("#include <stdio.h>\nint main(void){ printf(\"%*d\", 5, 255); return 0; }").ShouldContain("call $printf");
        Wat("#include <stdio.h>\nint main(void){ int n; printf(\"%n\", &n); return 0; }").ShouldContain("call $printf");
        Wat("#include <stdio.h>\nint main(void){ printf(\"%#d\", 255); return 0; }").ShouldContain("call $printf");
    }

    [Fact]
    public void printf_percent_p_routes_to_the_pointer_formatter()
    {
        // %p lowers to the glibc-shaped pointer helper ("(nil)" / "0x"+hex).
        Wat("#include <stdio.h>\nint main(void){ printf(\"%p\", (void*)0); return 0; }").ShouldContain("call $__pf_p");
    }

    [Fact]
    public void printf_uppercase_float_conversions_route_to_the_same_formatters()
    {
        // %E/%F/%G reuse the %e/%f/%g formatters with an extra uppercase flag (the
        // last `i32.const` immediate before the call) selecting 'E' / INF / NAN.
        Wat("#include <stdio.h>\nint main(void){ printf(\"%E\", 1.5); return 0; }").ShouldContain("call $__pf_e");
        Wat("#include <stdio.h>\nint main(void){ printf(\"%G\", 1.5); return 0; }").ShouldContain("call $__pf_g");
        Wat("#include <stdio.h>\nint main(void){ printf(\"%F\", 1.5); return 0; }").ShouldContain("call $__pf_f");
    }

    [Fact]
    public void printf_percent_a_emits_the_hex_float_formatter_without_bignum()
    {
        // %a is an exact IEEE-754 bit-dump, so it routes to $__pf_a and pulls in only
        // the shared field layout — never the %f big-integer block or the %e/%g Dragon.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%a\", 1.5); return 0; }");
        wat.ShouldContain("call $__pf_a");
        wat.ShouldNotContain("call $__dragon");
        wat.ShouldNotContain("call $__bn_mul");
    }

    [Fact]
    public void printf_hash_hex_packs_the_radix_prefix_into_the_sign_slot()
    {
        // %#x packs the "0x" prefix low-byte-first into the same i32 slot $__pf_emit
        // reads a sign from: '0' | ('x' << 8) == 48 | (120 << 8) == 30768. %#X uses
        // 'X' (88) → 48 | (88 << 8) == 22576.
        Wat("#include <stdio.h>\nint main(void){ printf(\"%#x\", 255); return 0; }").ShouldContain("i32.const 30768");
        Wat("#include <stdio.h>\nint main(void){ printf(\"%#X\", 255); return 0; }").ShouldContain("i32.const 22576");
    }

    [Fact]
    public void printf_percent_f_emits_the_float_formatter_and_bignum_block()
    {
        // %f drives the hand-written formatter ($__pf_f) over the big-integer helper
        // block; the value's bits are decomposed (reinterpret) rather than converted
        // through f64, and the limb-count global is declared.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%f\", 1.5); return 0; }");
        wat.ShouldContain("call $__pf_f");
        wat.ShouldContain("(func $__pf_f");
        wat.ShouldContain("(func $__bn_mul");
        wat.ShouldContain("(func $__bn_divmod");
        wat.ShouldContain("(global $__bnlen");
        wat.ShouldContain("i64.reinterpret_f64");
    }

    [Fact]
    public void printf_float_default_precision_is_six()
    {
        // No explicit precision → C's default of 6, passed to the formatter as an immediate.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%f\", 1.5); return 0; }");
        wat.ShouldContain("i32.const 6");
        wat.ShouldContain("call $__pf_f");
    }

    [Fact]
    public void printf_float_runtime_is_emitted_only_on_demand()
    {
        // An integer-only printf pulls in none of the float machinery.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%d\", 42); return 0; }");
        wat.ShouldNotContain("__pf_f");
        wat.ShouldNotContain("__bnlen");
        wat.ShouldNotContain("__bn_mul");
        wat.ShouldNotContain("__dragon");   // (__pf_e is a prefix of __pf_emit, so check $__dragon / $__r_cmp)
        wat.ShouldNotContain("__r_cmp");
    }

    [Fact]
    public void printf_percent_e_and_g_emit_the_dragon_formatter()
    {
        // %e/%g drive the scaled-Dragon digit generator over the region big-integer
        // helpers — a different machine from %f's single-register bignum.
        var e = Wat("#include <stdio.h>\nint main(void){ printf(\"%e\", 1.5); return 0; }");
        e.ShouldContain("call $__pf_e");
        e.ShouldContain("(func $__dragon");
        e.ShouldContain("(func $__r_cmp");
        e.ShouldContain("(func $__r_sub");

        var g = Wat("#include <stdio.h>\nint main(void){ printf(\"%g\", 1.5); return 0; }");
        g.ShouldContain("call $__pf_g");
        g.ShouldContain("(func $__dragon");
    }

    [Fact]
    public void printf_g_precision_zero_is_treated_as_one()
    {
        // C99: a %g precision of 0 is taken as 1 significant digit.
        var wat = Wat("#include <stdio.h>\nint main(void){ printf(\"%.0g\", 1.5); return 0; }");
        wat.ShouldContain("i32.const 1");   // the precision immediate passed to $__pf_g
        wat.ShouldContain("call $__pf_g");
    }

    [Fact]
    public void putchar_emits_the_fd_write_import_and_runtime_function()
    {
        // Byte-level stdout: a WASI fd_write import (exported memory so the host can
        // read the iovec), the call, and the hand-written runtime definition.
        var wat = Wat("#include <stdio.h>\nint main(void){ putchar('A'); return 0; }");
        wat.ShouldContain("(import \"wasi_snapshot_preview1\" \"fd_write\"");
        wat.ShouldContain("(memory (export \"memory\") 1)");
        wat.ShouldContain("call $putchar");
        wat.ShouldContain("(func $putchar (param $c i32) (result i32)");
    }

    [Fact]
    public void puts_emits_an_inline_strlen_loop_and_runtime_function()
    {
        var wat = Wat("#include <stdio.h>\nint main(void){ puts(\"hi\"); return 0; }");
        wat.ShouldContain("(func $puts (param $s i32) (result i32)");
        wat.ShouldContain("loop $scan");      // the inline strlen
        wat.ShouldContain("call $__wasi_fd_write");
    }

    [Fact]
    public void io_runtime_is_emitted_only_on_demand()
    {
        // No I/O → byte-identical plain memory, no import, no runtime functions.
        var wat = Wat("int main(void){ return 7; }");
        wat.ShouldNotContain("fd_write");
        wat.ShouldNotContain("export \"memory\"");
        wat.ShouldContain("(memory 1)");
    }

    [Fact]
    public void a_user_defined_runtime_name_wins_over_the_builtin()
    {
        // The program supplies its own puts → call it directly, no import, no
        // hand-written runtime puts spliced in.
        var wat = Wat("int puts(char *s){ return 0; } int main(void){ return puts(\"x\"); }");
        wat.ShouldNotContain("fd_write");
        wat.ShouldContain("call $puts");
    }

    [Fact]
    public void string_literal_lowers_to_a_data_segment_and_loads_bytes()
    {
        var wat = Wat("int main(void){ char *s = \"hi\"; return s[0]; }");
        wat.ShouldContain("(memory 1)");
        wat.ShouldContain("(data (i32.const 1024)");
        wat.ShouldContain("i32.load8_u");   // a char read: plain char is unsigned
    }

    [Fact]
    public void pointer_index_scales_by_the_element_size()
    {
        // An int* subscript multiplies the index by sizeof(int)=4 before the load.
        var wat = Wat("int at(int *a){ return a[3]; } int main(void){ int a[4] = {0}; return at(a); }");
        wat.ShouldContain("i32.const 4");
        wat.ShouldContain("i32.mul");
        wat.ShouldContain("i32.load");
    }

    [Fact]
    public void address_taken_local_lives_in_the_shadow_stack()
    {
        // &x forces x into a linear-memory frame slot off the $__sp shadow stack;
        // *p = 10 is a store through that address.
        var wat = Wat("int main(void){ int x=5; int *p=&x; *p=10; return x; }");
        wat.ShouldContain("global $__sp");
        wat.ShouldContain("$__fp");      // the saved frame pointer
        wat.ShouldContain("i32.store");
    }

    [Fact]
    public void local_array_is_frame_allocated_and_indexable()
    {
        var wat = Wat("int main(void){ int a[3]; a[0]=7; return a[0]; }");
        wat.ShouldContain("global.get $__sp");
        wat.ShouldContain("i32.store");
        wat.ShouldContain("i32.load");
    }

    [Fact]
    public void a_non_address_taken_scalar_stays_a_fast_wasm_local()
    {
        // No & and not an array → a plain value local, no shadow-stack frame.
        var wat = Wat("int main(void){ int x = 41; return x + 1; }");
        wat.ShouldContain("(local $x i32)");
        wat.ShouldNotContain("$__fp");
    }

    [Fact]
    public void malloc_is_the_libcs_dlmalloc_over_the_runtimes_sbrk()
    {
        // malloc is the wat libc's (dlmalloc, compiled from C) at C's own size_t parameter, so
        // it can sit in a function pointer; it takes its memory through the runtime's sbrk,
        // which moves the break global and grows linear memory. No I/O: the one WASI import is
        // proc_exit, which ends the program with main's value.
        var wat = Wat("#include <stdlib.h>\nint main(void){ int *p = malloc(sizeof(int)); *p = 42; return *p; }");
        wat.ShouldContain("(func $malloc (param $bytes i64) (result i32)");
        wat.ShouldContain("(func $__sbrk (param $inc i32) (result i32)");
        wat.ShouldContain("(global $__hp");
        wat.ShouldContain("memory.grow");
        wat.ShouldContain("call $malloc");
        wat.ShouldNotContain("fd_write");
    }

    [Fact]
    public void free_returns_memory_to_the_libcs_malloc()
    {
        var wat = Wat("#include <stdlib.h>\nint main(void){ int *p = malloc(sizeof(int)); *p = 1; free(p); return 0; }");
        wat.ShouldContain("(func $free (param $mem i32)");
        wat.ShouldContain("call $free");
    }

    [Fact]
    public void calloc_and_realloc_are_built_on_malloc()
    {
        var calloc = Wat("#include <stdlib.h>\nint main(void){ int *a = calloc(4, sizeof(int)); return a[0]; }");
        calloc.ShouldContain("(func $calloc");
        calloc.ShouldContain("(func $malloc");   // calloc bottoms out at malloc
        calloc.ShouldContain("call $malloc");

        var realloc = Wat("#include <stdlib.h>\nint main(void){ int *a = malloc(8); a = realloc(a, 16); return a[0]; }");
        realloc.ShouldContain("(func $realloc");
        realloc.ShouldContain("(func $malloc");
    }

    [Fact]
    public void heap_runtime_is_emitted_only_on_demand()
    {
        // No heap use → no bump-pointer global, no allocator, no memory growth.
        var wat = Wat("int main(void){ return 7; }");
        wat.ShouldNotContain("$__hp");
        wat.ShouldNotContain("$malloc");
        wat.ShouldNotContain("memory.grow");
    }

    [Fact]
    public void a_user_defined_malloc_wins_over_the_bump_allocator()
    {
        // The program supplies its own malloc → call it directly; no bump allocator
        // (no $__hp global, no memory growth).
        var wat = Wat("void *malloc(int n){ return 0; } int main(void){ void *p = malloc(4); return p == 0; }");
        wat.ShouldContain("call $malloc");
        wat.ShouldNotContain("(global $__hp");
        wat.ShouldNotContain("memory.grow");
    }

    // ---- floating point --------------------------------------------------

    [Fact]
    public void double_literal_and_arithmetic_lower_to_f64_ops()
    {
        // A floating literal is an f64.const; arithmetic uses the f64 instruction set;
        // the (int) cast truncates toward zero (saturating, so NaN/overflow can't trap).
        var wat = Wat("int main(void){ return (int)(1.5 + 2.5); }");
        wat.ShouldContain("f64.const 1.5");
        wat.ShouldContain("f64.const 2.5");
        wat.ShouldContain("f64.add");
        wat.ShouldContain("i32.trunc_sat_f64_s");
    }

    [Fact]
    public void float_literal_f_suffix_is_stripped_for_wat()
    {
        // wat carries the float width on the instruction prefix, so the C `f` suffix
        // must be dropped. An f-suffixed literal is float (§6.4.4.2), so it lands as
        // an f32.const promoted to f64 at the double-typed store — clang's lowering.
        var wat = Wat("int main(void){ double x = 1.5f; return (int)x; }");
        wat.ShouldContain("f32.const 1.5");
        wat.ShouldContain("f64.promote_f32");
        wat.ShouldNotContain("1.5f");
    }

    [Fact]
    public void decimal_float_literal_forms_render_as_legal_wat_consts()
    {
        // The C99 decimal-float spellings without two digit runs around the point:
        // a point-free exponent (`1e10`), a leading dot (`.5`), a trailing dot (`1.`),
        // and a dot-before-exponent (`2.e3`). wat's float-const grammar needs a digit
        // before and after every point, so RenderFloatLit splices `0`s as needed —
        // `.5`→`0.5`, `1.`→`1.0`, `2.e3`→`2.0e3` — while `1e10` passes straight through.
        Wat("int main(void){ double a = 1e10;  return (int)(a/1e9); }").ShouldContain("f64.const 1e10");
        Wat("int main(void){ double c = .5;    return (int)(c*10); }").ShouldContain("f64.const 0.5");
        Wat("int main(void){ double d = 1.;    return (int)d; }").ShouldContain("f64.const 1.0");
        Wat("int main(void){ double e = 2.e3;  return (int)e; }").ShouldContain("f64.const 2.0e3");
    }

    [Fact]
    public void point_free_exponent_literal_is_a_float_not_an_int()
    {
        // `1e3` has no decimal point, so the mandatory-exponent FLOAT rule (not NUM)
        // must claim it — it lowers to an f64 const, never an i32 one.
        var wat = Wat("int main(void){ double d = 1e3; return (int)d; }");
        wat.ShouldContain("f64.const 1e3");
        wat.ShouldNotContain("i32.const 1000");
    }

    [Fact]
    public void float_type_uses_f32_storage_and_demotes_the_double_literal()
    {
        // `float` is f32; the double-typed literal demotes on the store into it.
        var wat = Wat("int main(void){ float f = 1.5; return (int)f; }");
        wat.ShouldContain("(local $f f32)");
        wat.ShouldContain("f32.demote_f64");
        wat.ShouldContain("i32.trunc_sat_f32_s");
    }

    [Fact]
    public void int_promotes_to_double_in_a_mixed_expression()
    {
        // The int operand widens to f64 before the f64 add (usual arithmetic).
        var wat = Wat("int main(void){ int n = 3; double d = 2.0; return (int)(d + n); }");
        wat.ShouldContain("f64.convert_i32_s");
        wat.ShouldContain("f64.add");
    }

    [Fact]
    public void float_comparison_has_no_signedness_suffix()
    {
        var wat = Wat("int main(void){ double a = 1.5, b = 2.5; return a < b; }");
        wat.ShouldContain("f64.lt");
        wat.ShouldNotContain("f64.lt_s");
        wat.ShouldNotContain("f64.lt_u");
    }

    [Fact]
    public void float_truthiness_compares_against_zero()
    {
        // A float condition isn't a wasm i32; it reduces to (x != 0).
        var wat = Wat("int main(void){ double d = 3.0; if (d) return 1; return 0; }");
        wat.ShouldContain("f64.const 0");
        wat.ShouldContain("f64.ne");
    }

    [Fact]
    public void float_negation_uses_neg_for_a_correct_signed_zero()
    {
        // `f64.neg` (not `0 - x`, which would turn -0.0 into +0.0).
        var wat = Wat("int main(void){ double d = 1.5; return (int)(-d); }");
        wat.ShouldContain("f64.neg");
    }

    [Fact]
    public void float_memory_lvalue_compound_assign_uses_a_float_scratch()
    {
        // An array element is a memory lvalue; `+=` on a double element
        // read-modify-writes through the address, staging in an f64 scratch (not i32).
        var wat = Wat("int main(void){ double a[2]; a[0] = 1.0; a[0] += 2.5; return (int)a[0]; }");
        wat.ShouldContain("(local $__tf64 f64)");
        wat.ShouldContain("f64.load");
        wat.ShouldContain("f64.add");
        wat.ShouldContain("f64.store");
    }

    [Fact]
    public void mixed_width_integer_op_extends_the_narrower_operand()
    {
        // The IR doesn't pre-coerce binary operands, so the backend widens the int to
        // i64 before the i64 op — without it the stack types wouldn't match.
        var wat = Wat("int main(void){ long a = 5; int b = 3; return (int)(a + b); }");
        wat.ShouldContain("i64.extend_i32_s");
        wat.ShouldContain("i64.add");
    }

    [Fact]
    public void A_struct_lives_in_the_frame_and_its_members_are_offsets()
    {
        // The layout model places the members (int x @0, long y @8, char *n @16; size 24),
        // the one sizeof and offsetof fold from. A struct's value is its address: a brace
        // initializer zeroes the slot then stores each member, an assignment copies bytes.
        var wat = Wat("#include <stddef.h>\nstruct P { int x; long y; char *n; };\n"
            + "int main(void){ struct P p; p.x = 3; p.y = 4; struct P q = { 1, 2, \"hi\" }; p = q; "
            + "return (int)(sizeof(struct P) + offsetof(struct P, n) + p.x + p.y + p.n[1]); }");
        wat.ShouldContain("i64.const 24\n    i64.const 16\n    i64.add");      // sizeof, offsetof
        wat.ShouldContain("global.get $__sp\n    i32.const 8\n    i32.add\n    local.get $__t64\n    i64.store");  // p.y = 4
        wat.ShouldContain("i32.const 0\n    i32.const 24\n    memory.fill");   // q's initializer
        wat.ShouldContain("i32.const 24\n    memory.copy");                      // p = q
    }

    [Fact]
    public void A_global_lives_at_a_fixed_address_and_its_initializer_is_data()
    {
        // C's static storage: a fixed address in the data area (from 1024 up), its constant
        // initializer laid out at compile time as a data segment (memory starts zeroed, so only
        // the bytes that are not zero), and read and written through memory.
        var wat = Wat("int counter = 5;\nint main(void){ counter++; return counter; }");
        wat.ShouldContain("(data (i32.const 1024) \"\\05\")");
        wat.ShouldContain("i32.const 1024\n    i32.load");
        wat.ShouldNotContain("__init_globals");
        wat.ShouldNotContain("local.get $counter");
    }

    [Fact]
    public void A_static_initializer_that_is_not_constant_is_stored_at_start()
    {
        // A value the module cannot compute without running code (GNU C lets a static
        // initializer read another object) stays a store in the start function.
        var wat = Wat("static const int a = 4;\nstatic int b = a * 2;\nint main(void){ return b; }");
        wat.ShouldContain("(start $__init_globals)");
    }

    [Fact]
    public void A_zero_global_needs_no_start_function()
    {
        // Linear memory starts zeroed, as C's static storage does.
        Wat("int z;\nint main(void){ return z; }").ShouldNotContain("__init_globals");
    }

    [Fact]
    public void Data_past_half_the_first_page_moves_the_stack_past_it()
    {
        // 40 KB of globals would run into a stack topped at 64 KB: the stack then starts
        // past the data with 1 MiB of its own, and the memory grows to hold it.
        var wat = Wat("static char big[40000];\nint main(void){ big[39999] = 1; return big[39999]; }");
        wat.ShouldContain("(memory 17)");
        wat.ShouldContain("(global $__sp (mut i32) (i32.const 1089600))");
    }

    [Fact]
    public void A_struct_crosses_a_call_by_value_as_the_address_of_a_copy()
    {
        // clang's wasm32 convention: a struct argument is the address of a copy the caller
        // makes in its frame (the callee may change its parameter), and a struct result goes to
        // a slot of the caller's whose address is a hidden first parameter ($__sret), which the
        // function also returns.
        var wat = Wat("struct P { int x, y; };\nstruct P make(int a){ struct P p = {a, a * 2}; return p; }\n"
            + "int sum(struct P p){ p.x += 100; return p.x + p.y; }\n"
            + "int main(void){ struct P q = make(3); int s = sum(q); return s * 10 + q.x; }");
        wat.ShouldContain("(func $make (param $__sret i32) (param $a i32) (result i32)");
        wat.ShouldContain("(func $sum (param $p i32) (result i32)");
        wat.ShouldContain("local.get $__sret\n    global.get $__sp\n    i32.const 8\n    memory.copy\n    local.get $__sret");
    }

    [Fact]
    public void A_function_pointer_is_a_table_index_called_through_call_indirect()
    {
        // A function used as a value gets a slot in the module's funcref table (from 2: 0 is the
        // null pointer and 1 <signal.h>'s SIG_IGN, which trap when called) and a call through a
        // pointer checks the signature, declared once as a module type. A static pointer to it
        // is its slot, as data.
        var wat = Wat("int add(int a, int b){ return a + b; }\nint (*op)(int, int) = add;\n"
            + "int main(void){ int (*f)(int, int) = &add; return f(2, 3) + op(4, 5); }");
        wat.ShouldContain("(type $__sig0 (func (param i32) (param i32) (result i32)))");
        wat.ShouldContain("(table 3 funcref)");
        wat.ShouldContain("(elem (i32.const 2) func $add)");
        wat.ShouldContain("(data (i32.const 1024) \"\\02\")");
        wat.ShouldContain("call_indirect (type $__sig0)");
    }

    [Fact]
    public void A_libc_function_is_compiled_from_c_only_when_the_program_calls_it()
    {
        // The wat target's libc is C (DotCC.Lib/WatLibc, one function per file) compiled with
        // the program: a called function brings its file, and what that calls, in turn
        // (atoi -> strtol -> __intscan), and nothing else comes along.
        var wat = Wat("#include <stdlib.h>\n#include <string.h>\nint main(void){ return atoi(\"42\") + (int)strlen(\"ab\"); }");
        wat.ShouldContain("(func $atoi ");
        wat.ShouldContain("(func $strtol ");
        wat.ShouldContain("(func $__intscan ");
        wat.ShouldContain("(func $strlen ");
        wat.ShouldNotContain("$strcmp");
        Wat("int main(void){ return 0; }").ShouldNotContain("$strlen");
    }

    [Fact]
    public void Every_file_of_the_library_compiles()
    {
        // One program that needs them all. Where a check refuses one of them, only a program that
        // calls that function would show it otherwise, and most are called in the opt-in oracle
        // alone, or not at all.
        const string prefix = "DotCC.WatLibc.";
        var files = typeof(Compiler).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".c", StringComparison.Ordinal))
            .Select(n => n[prefix.Length..^2]).ToLookup(DefinesFunction);
        var functions = files[true].ToList();
        functions.Count.ShouldBeGreaterThan(300);
        var wat = Wat("#include <stdlib.h>\n"
            + string.Concat(functions.Where(f => f != "malloc").Select(f => $"extern int {f}();\n"))
            + string.Concat(files[false].Select(o => $"extern char {o}[];\n"))
            + "int main(void){ void *volatile p;\n"
            + string.Concat(files.SelectMany(kind => kind).Select(name => $"p = (void *){name};\n")) + "return p == 0; }");
        functions.Except(Regex.Matches(wat, @"^  \(func \$(\S+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value)).ShouldBeEmpty();
    }

    /// <summary>Whether the library's file <paramref name="name"/> defines a function of that name, not an object.</summary>
    private static bool DefinesFunction(string name) =>
        Compiler.WatLibc.Unit(name) is { } source
        && Regex.IsMatch(Encoding.UTF8.GetString(source.Span), $@"^[^#\s][^\n;=]*\b{Regex.Escape(name)}\)?\s*\(", RegexOptions.Multiline);

    [Fact]
    public void A_programs_own_definition_of_a_libc_name_wins()
    {
        // The library's definitions are weak: the program's strlen is the only one, body included.
        var wat = Wat("#include <string.h>\nsize_t strlen(const char *s){ return 7; }\nint main(void){ return (int)strlen(\"ab\"); }");
        wat.ShouldContain("(func $strlen (param $s i32) (result i64)\n    i32.const 7");
        wat.Split("(func $strlen ").Length.ShouldBe(2);
    }

    [Fact]
    public void Bulk_memory_and_exit_are_instructions_not_library_calls()
    {
        // memcpy/memmove are memory.copy, memset memory.fill (each leaving its destination),
        // exit is WASI's proc_exit, abort traps.
        var wat = Wat("#include <string.h>\n#include <stdlib.h>\nint main(void){ char a[8], b[8]; memset(a, 'x', 8); memcpy(b, a, 8); if (b[7] != 'x') abort(); exit(b[0]); }");
        wat.ShouldContain("memory.fill");
        wat.ShouldContain("memory.copy");
        wat.ShouldContain("(import \"wasi_snapshot_preview1\" \"proc_exit\" (func $proc_exit (param i32)))");
        wat.ShouldContain("call $proc_exit\n    unreachable");
        wat.ShouldNotContain("(func $memcpy");
    }

    [Fact]
    public void Assert_tests_its_condition_by_type_and_a_void_conditional_runs_for_effect()
    {
        // assert(d) on a double tests d != 0.0 (an int conversion would fail on 0.5) and traps;
        // a void `?:` is an if/else with no value; sqrt and floor are wasm instructions.
        var wat = Wat("#include <assert.h>\n#include <math.h>\nint n;\nvoid bump(int *p){ *p += 1; }\n"
            + "int main(void){ double d = 0.5; assert(d); n == 0 ? bump(&n) : (void)0; return n * 100 + (int)sqrt(16.0) * 10 + (int)floor(2.7); }");
        wat.ShouldContain("f64.ne\n    i32.eqz\n    if\n      unreachable\n    end");
        wat.ShouldContain("    if\n      i32.const 1024\n      call $bump");
        wat.ShouldContain("f64.sqrt");
        wat.ShouldContain("f64.floor");
        wat.ShouldNotContain("(func $sqrt");
    }

    [Fact]
    public void A_pointer_takes_eight_bytes_in_memory()
    {
        // C's LP64 view (sizeof(void*) == 8, the layout model's) holds on wasm32 too: a
        // pointer in memory is the i32 address zero-extended to eight bytes, so an array of
        // pointers steps by 8 and sizeof agrees with the storage.
        var wat = Wat("int main(void){ char *n[3] = {\"a\", \"bb\", \"ccc\"}; return (int)((char *)&n[1] - (char *)&n[0]) + n[2][1]; }");
        wat.ShouldContain("i64.extend_i32_u i64.store");
        wat.ShouldContain("i64.load i32.wrap_i64");
        wat.ShouldContain("i32.const 8\n");   // the element step
    }

    [Fact]
    public void An_extern_declaration_reaches_the_global_another_unit_defines()
    {
        // `extern int g;` in one unit and `int g = 5;` in another are two symbols with one
        // name: both are the one address in the data area.
        var a = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        var b = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(a, "int g = 5;\nvoid bump(void) { g++; }\n");
        File.WriteAllText(b, "extern int g;\nvoid bump(void);\nint main(void) { bump(); return g; }\n");
        try
        {
            var wat = Compiler.EmitWat(new[] { a, b });
            wat.ShouldContain("(data (i32.const 1024) \"\\05\")");
            wat.ShouldContain("(func $main (result i32)\n    call $bump\n    i32.const 1024\n    i32.load");
        }
        finally { File.Delete(a); File.Delete(b); }
    }

    [Fact]
    public void Two_units_statics_of_one_name_are_two_objects()
    {
        // musl's __sin.c and __sindf.c both define `static const double S1`: each unit reads
        // its own, at its own address (one shared slot made sin() wrong from the 10th digit).
        var a = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        var b = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(a, "static const double K = 1.5;\ndouble fa(void) { return K; }\n");
        File.WriteAllText(b, "static const double K = 2.5;\ndouble fb(void) { return K; }\ndouble fa(void);\nint main(void) { return fa() + fb() > 0; }\n");
        try
        {
            var wat = Compiler.EmitWat(new[] { a, b });
            wat.ShouldContain("(func $fa (result f64)\n    i32.const 1024\n    f64.load");
            wat.ShouldContain("(func $fb (result f64)\n    i32.const 1032\n    f64.load");
        }
        finally { File.Delete(a); File.Delete(b); }
    }

    [Fact]
    public void A_math_function_comes_from_musl_with_the_kernels_it_calls()
    {
        var wat = Wat("#include <math.h>\ndouble f(double x) { return sin(x); }\nint main(void) { return f(0.5) > 0; }");
        wat.ShouldContain("(func $sin ");
        wat.ShouldContain("(func $__sin ");
        wat.ShouldContain("(func $__rem_pio2 ");
        wat.ShouldContain("(func $__rem_pio2_large ");
        wat.ShouldNotContain("(func $exp ");
    }

    [Fact]
    public void A_library_data_object_is_bound_by_its_name()
    {
        // exp reads __exp_data, a table defined by a unit of its own: the library binds that
        // unit for the extern object as it binds a unit for a called function.
        var wat = Wat("#include <math.h>\nint main(void) { return exp(1.0) > 2.0; }");
        wat.ShouldContain("(func $exp ");
        // Its table is data: the first of __exp_data's doubles, invln2N (0x1.71547652b82fep0 * 128).
        wat.ShouldContain("\\fe\\82\\2b\\65\\47\\15\\67\\40");
    }

    [Fact]
    public void The_library_builds_the_same_whatever_the_program_includes()
    {
        // A library unit's includes find the library's headers and dotcc's, never the
        // program's -I directories, so a user libm.h, math.h or features.h cannot reach musl.
        var dir = Directory.CreateTempSubdirectory("dotcc-wat-inc").FullName;
        var src = Path.Combine(dir, "main.c");
        foreach (var h in new[] { "libm.h", "math.h", "features.h", "stdint.h" })
        {
            File.WriteAllText(Path.Combine(dir, h), $"#error the program's {h}\n");
        }
        File.WriteAllText(src, "double cos(double);\nint main(void) { return cos(0.0) == 1.0; }\n");
        try
        {
            var wat = Compiler.EmitWat(new[] { src }, includeDirs: new[] { dir });
            wat.ShouldContain("(func $__cos ");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_float_literal_too_large_for_its_type_is_infinity()
    {
        // musl's INFINITY is 1e5000f; wat's const grammar rejects an out-of-range literal.
        var wat = Wat("float f(void) { return 1e5000f; }\nfloat g(void) { return 1e39f; }\ndouble h(void) { return 1e999; }\nint main(void) { return f() > h(); }");
        wat.ShouldContain("f32.const inf\n");
        wat.ShouldContain("f64.const inf\n");
        wat.ShouldNotContain("1e5000");
        wat.ShouldNotContain("1e39");
    }

    [Fact]
    public void Copysign_and_fabsl_are_single_instructions()
    {
        var wat = Wat("#include <math.h>\ndouble f(double x, double y) { return copysign(x, y) + fabsl(x); }\nfloat g(float x, float y) { return copysignf(x, y); }\nint main(void) { return f(1.0, -2.0) + g(1.0f, -2.0f) < 0; }");
        wat.ShouldContain("f64.copysign");
        wat.ShouldContain("f32.copysign");
        wat.ShouldContain("f64.abs");
        wat.ShouldNotContain("call $copysign");
        wat.ShouldNotContain("call $fabsl");
    }

    [Fact]
    public void An_atomic_read_modify_write_is_a_plain_load_and_store()
    {
        // One thread, unshared memory: atomic_fetch_add loads the old value, stores the sum
        // and yields the old, with no call and no wasm threads instruction.
        var wat = Wat("#include <stdatomic.h>\nint main(void) { atomic_int n = 40; int old = atomic_fetch_add(&n, 2); return old + atomic_load(&n); }");
        wat.ShouldContain("i32.add\n    i32.store");
        wat.ShouldNotContain("call $atomic_");
        wat.ShouldNotContain("atomic.rmw");
    }

    [Fact]
    public void An_atomic_load_yields_the_objects_type_not_an_implicit_int()
    {
        // No header declares the atomic generics; the IR gives atomic_load the object's own
        // type, so a long is read whole rather than narrowed to an int.
        var wat = Wat("#include <stdatomic.h>\nlong f(atomic_long *p) { return atomic_load(p); }\nint main(void) { atomic_long v = 5000000000; return f(&v) == 5000000000; }");
        wat.ShouldContain("(func $f (param $p i32) (result i64)");
        wat.ShouldContain("i64.load\n");
        wat.ShouldNotContain("i32.wrap_i64\n    i64.extend_i32_s");
    }

    [Fact]
    public void An_undefined_wasi_prototype_is_a_wasi_import()
    {
        // __wasi_<name>, declared and never defined, is wasi_snapshot_preview1.<name>, typed
        // by the prototype; the memory it writes into is exported.
        var wat = Wat("int __wasi_clock_time_get(unsigned id, unsigned long precision, unsigned long *time);\n"
            + "int main(void) { unsigned long ns; return __wasi_clock_time_get(0, 1, &ns) == 0 && ns > 0; }");
        wat.ShouldContain("(import \"wasi_snapshot_preview1\" \"clock_time_get\" (func $__wasi_clock_time_get (param i32) (param i64) (param i32) (result i32)))");
        wat.ShouldContain("(memory (export \"memory\")");
        wat.ShouldContain("call $__wasi_clock_time_get");
    }

    [Fact]
    public void Getrandom_fills_from_wasi_random_get()
    {
        // A WASI size is 32 bits: the prototype's `unsigned` makes the import's i32.
        var wat = Wat("#include <sys/random.h>\nint main(void) { unsigned char b[8]; return getrandom(b, sizeof b, 0) == 8; }");
        wat.ShouldContain("(import \"wasi_snapshot_preview1\" \"random_get\" (func $__wasi_random_get (param i32) (param i32) (result i32)))");
    }

    [Fact]
    public void Time_reads_the_wasi_realtime_clock()
    {
        var wat = Wat("#include <time.h>\nint main(void) { return time(0) > 1000000000; }");
        wat.ShouldContain("(func $time ");
        wat.ShouldContain("\"clock_time_get\"");
    }

    [Fact]
    public void A_variadic_function_takes_its_arguments_in_the_callers_buffer()
    {
        // emscripten's ABI: the caller stores each variadic argument, promoted, in an 8-byte
        // slot of a buffer in its frame and passes the buffer's address as a last parameter;
        // va_arg reads the slot the va_list's cursor points at and steps it by 8.
        var wat = Wat("#include <stdarg.h>\nint first(int n, ...) { va_list ap; va_start(ap, n); int v = va_arg(ap, int); va_end(ap); return v; }\n"
            + "int main(void) { char c = 'a'; return first(2, c, 2.5f); }");
        wat.ShouldContain("(func $first (param $n i32) (param $__va i32) (result i32)");
        wat.ShouldContain("local.get $__va\n    i32.store");
        wat.ShouldContain("f64.promote_f32\n    f64.store");
        wat.ShouldContain("i32.const 8\n    i32.add\n    i32.store");
    }

    [Fact]
    public void A_variadic_function_pointer_signature_has_the_buffer_parameter()
    {
        var wat = Wat("int f(int n, ...) { return n; }\nint main(void) { int (*fp)(int, ...) = f; return fp(1, 2); }");
        wat.ShouldContain("(type $__sig0 (func (param i32) (param i32) (result i32)))");
        wat.ShouldContain("call_indirect (type $__sig0)");
    }

    [Fact]
    public void Va_start_outside_a_variadic_function_is_refused()
    {
        Should.Throw<CompileException>(() => Wat("#include <stdarg.h>\nint f(int n) { va_list ap; va_start(ap, n); return 0; }\nint main(void) { return f(1); }"))
            .Message.ShouldContain("va_start used in a function that is not variadic");
    }

    [Fact]
    public void A_setjmp_guard_is_a_try_and_longjmp_a_throw()
    {
        // setjmp fills the jmp_buf with which call of the function it is in and its own number;
        // longjmp throws those and the value (0 made 1); the handler throws on what is for another
        // setjmp and restores the stack pointer the unwound frames left behind.
        var wat = Wat("#include <setjmp.h>\nstatic jmp_buf env;\nstatic void fail(void) { longjmp(env, 0); }\n"
            + "int main(void) { if (setjmp(env) == 0) { fail(); return 1; } return 0; }");
        wat.ShouldContain("(tag $__longjmp (param i64 i32 i32))");
        wat.ShouldContain("local.get $__sjframe\n    i64.store\n    local.get $__taddr\n    i32.const 1\n    i32.store offset=8\n    i32.const 0\n    local.set $__sjval");
        wat.ShouldContain("i32.eqz\n    i32.add\n    throw $__longjmp");
        wat.ShouldContain("catch $__longjmp");
        wat.ShouldContain("rethrow 1");
        wat.ShouldContain("global.set $__sp");
    }

    [Fact]
    public void A_value_keeping_setjmp_reruns_its_region_in_a_loop()
    {
        var wat = Wat("#include <setjmp.h>\n#include <stdio.h>\nstatic jmp_buf env;\n"
            + "int main(void) { int r = setjmp(env); if (r < 3) longjmp(env, r + 1); printf(\"%d\", r); return 0; }");
        wat.ShouldContain("loop $__sj");
        wat.ShouldContain("(local $__sjval i32)");
        wat.ShouldContain("br $__sj");
    }

    [Fact]
    public void A_signed_bit_field_reads_sign_extended_from_its_unit()
    {
        // `int b : 5` at bit 3 of a 4-byte unit: shift its top bit to bit 31, then back.
        var wat = Wat("struct S { unsigned a : 3; int b : 5; };\nint f(struct S *p) { return p->b; }\nint main(void) { struct S s = { 1, -2 }; return f(&s) == -2; }");
        wat.ShouldContain("i32.load\n    i32.const 24\n    i32.shl\n    i32.const 27\n    i32.shr_s");
    }

    [Fact]
    public void A_member_after_a_bit_field_run_is_past_one_unit()
    {
        // `unsigned a : 3, b : 5` share one 4-byte unit, so `c` is at 4 (not at 8, as when
        // each bit-field was counted as a field of its own), as sizeof already had it.
        var wat = Wat("struct S { unsigned a : 3; unsigned b : 5; int c; };\nint f(struct S *p) { return p->c; }\nint main(void) { struct S s = { 1, 2, 3 }; return f(&s); }");
        wat.ShouldContain("(func $f (param $p i32) (result i32)\n    local.get $p\n    i32.const 4\n    i32.add\n    i32.load");
    }

    [Fact]
    public void An_extern_open_array_is_the_address_of_its_definition()
    {
        // `extern int table[];` is typed a pointer, but its storage is the array another unit
        // defines: reading the name gives the array's address, not a pointer loaded from it.
        var a = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        var b = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(a, "extern int table[];\nint *first(void) { return table; }\nint main(void) { return *first(); }\n");
        File.WriteAllText(b, "int table[3] = { 4, 5, 6 };\n");
        try
        {
            var wat = Compiler.EmitWat(new[] { a, b });
            wat.ShouldContain("(func $first (result i32)\n    i32.const 1024\n    return");
        }
        finally { File.Delete(a); File.Delete(b); }
    }

    [Fact]
    public void An_initialized_flexible_array_member_gets_storage_past_the_struct()
    {
        // `{ 3, { 7, 8, 9 } }` for `struct { int n; int items[]; }`: 4 + 3 * 4 bytes, the
        // elements stored from the member's offset.
        var wat = Wat("struct counted { int n; int items[]; };\nstruct counted bag = { 3, { 7, 8, 9 } };\nint other = 1;\nint main(void) { return bag.items[2] + other; }");
        wat.ShouldContain("(data (i32.const 1024) \"\\03\\00\\00\\00\\07\\00\\00\\00\\08\\00\\00\\00\\09\")");
        wat.ShouldContain("(data (i32.const 1040) \"\\01\")");
    }

    [Fact]
    public void A_hole_in_a_static_aggregate_array_stays_zero()
    {
        var wat = Wat("struct meta { int valid; int fmt; };\nstatic const struct meta md[3] = { [2] = { 1, 3 } };\nint main(void) { return md[0].fmt + md[2].fmt; }");
        // md[2] is 16 bytes in; md[0] and md[1] are memory's zeros.
        wat.ShouldContain("(data (i32.const 1040) \"\\01\\00\\00\\00\\03\")");
    }

    [Fact]
    public void A_pointer_compound_assignment_steps_by_elements()
    {
        // `p += n` is `p + n`: n elements, not n bytes (a `char *` hid it, sizeof is 1).
        var wat = Wat("int f(int *p, int n) { p += n; return *p; }\nint main(void) { int a[3] = { 1, 2, 3 }; return f(a, 2); }");
        wat.ShouldContain("local.get $p\n    local.get $n\n    i32.const 4\n    i32.mul\n    i32.add");
    }

    [Fact]
    public void A_complex_product_writes_both_parts_into_a_frame_slot()
    {
        // (a + bi)(c + di): ac - bd and bc + ad, stored at the slot and slot + 8, whose
        // address is the product's value.
        var wat = Wat("#include <complex.h>\ndouble f(double _Complex x, double _Complex y) { return creal(x * y); }\nint main(void) { return (int)f(1.0 + 2.0 * I, 3.0); }");
        wat.ShouldContain("f64.mul\n    f64.sub\n    f64.store");
        wat.ShouldContain("f64.mul\n    f64.add\n    f64.store");
        wat.ShouldContain("(func $creal ");
    }

    [Fact]
    public void A_real_passed_for_a_complex_parameter_gets_a_zero_imaginary_part()
    {
        var wat = Wat("#include <complex.h>\nint main(void) { return (int)creal(2.5); }");
        wat.ShouldContain("f64.const 0\n    f64.store");
    }

    [Fact]
    public void A_threaded_module_shares_its_memory_and_exports_the_thread_entry()
    {
        // wasi-threads: the memory comes from the host, shared; the data segments are passive and
        // only the first instance's start function copies them in; a new thread enters at
        // wasi_thread_start, which points its stack and TLS block at the descriptor.
        var wat = Wat("#include <threads.h>\n#include <stdio.h>\nstatic int work(void *a) { return 7; }\n"
            + "int main(void) { thrd_t t; int r; thrd_create(&t, work, 0); thrd_join(t, &r); printf(\"%d\\n\", r); return 0; }");
        wat.ShouldContain("(import \"wasi\" \"thread-spawn\" (func $__wasi_thread_spawn (param i32) (result i32)))");
        wat.ShouldContain("(import \"env\" \"memory\" (memory 1 16384 shared))");
        wat.ShouldContain("(export \"memory\" (memory 0))");
        wat.ShouldContain("(data $__d0 ");
        wat.ShouldContain("i32.atomic.rmw.cmpxchg\n    i32.eqz\n    if");
        wat.ShouldContain("memory.init $__d0");
        wat.ShouldContain("(export \"wasi_thread_start\" (func $wasi_thread_start))");
        wat.ShouldContain("global.set $__tls");
        wat.ShouldContain("memory.atomic.wait32");
    }

    [Fact]
    public void A_thread_local_lives_in_the_running_threads_block()
    {
        var wat = Wat("#include <threads.h>\nstatic _Thread_local int mine = 5;\nstatic int work(void *a) { return mine; }\n"
            + "int main(void) { thrd_t t; int r; thrd_create(&t, work, 0); thrd_join(t, &r); return r + mine; }");
        wat.ShouldContain("(func $work (param $a i32) (result i32)\n    global.get $__tls\n    i32.const ");
        wat.ShouldContain("i32.atomic.load");   // thrd_join's atomic_load is an atomic instruction now
    }

    /// <summary>An operator on an atomic object is an atomic instruction where there are threads, or a compare-and-swap loop of them,
    /// in front of which the right operand is evaluated once. Two threads' <c>d += 3</c> could lose one of them.</summary>
    [Fact]
    public void An_operator_on_an_atomic_object_is_atomic_in_a_threaded_module()
    {
        var wat = Wat("#include <threads.h>\nstatic _Atomic unsigned char narrow; static _Atomic double d; static int *_Atomic p; static int next(void) { return 3; }\n"
            + "static int work(void *a) { narrow = 5; d += next(); p++; return narrow; }\n"
            + "int main(void) { thrd_t t; int r; thrd_create(&t, work, 0); thrd_join(t, &r); return r; }");
        var work = Body(wat, "work");
        work.ShouldContain("i32.atomic.store8\n");
        work.ShouldContain("i32.atomic.load8_u\n");
        work.Split("loop $__cas\n").Length.ShouldBe(3);
        var sum = work[work.IndexOf("call $next\n", StringComparison.Ordinal)..];
        sum.IndexOf("loop $__cas\n", StringComparison.Ordinal).ShouldBeGreaterThan(0);
        work.Split("call $next\n").Length.ShouldBe(2);
    }

    [Fact]
    public void A_program_without_threads_keeps_its_plain_shape()
    {
        var wat = Wat("#include <stdio.h>\n#include <stdatomic.h>\nint main(void) { atomic_int n = 1; atomic_fetch_add(&n, 1); printf(\"%d\\n\", n); return 0; }");
        wat.ShouldNotContain("$__tls");
        wat.ShouldNotContain("shared");
        wat.ShouldNotContain(".atomic.");
        wat.ShouldContain("(data (i32.const ");
    }

    [Fact]
    public void A_binary_literal_is_written_in_decimal()
    {
        // wat reads decimal and 0x hex, not C23's 0b: wat2wasm rejected `i32.const 0b1011`.
        var wat = Wat("int main(void){ return 0b1011 + 0B1; }");
        wat.ShouldContain("i32.const 11");
        wat.ShouldContain("i32.const 1\n");
        wat.ShouldNotContain("0b");
        wat.ShouldNotContain("0B");
    }

    [Fact]
    public void A_renamed_static_is_called_by_its_emitted_name()
    {
        // A static `helper` in one unit and an external `helper` in another: the static
        // one is renamed out of the way, and its unit's call must reach that body.
        var a = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        var b = Path.Combine(Path.GetTempPath(), $"dotcc-wat-{System.Guid.NewGuid():N}.c");
        File.WriteAllText(a, "static int helper(int x) { return x + 1; }\nint use_static(void) { return helper(10); }\n");
        File.WriteAllText(b, "int helper(int a, int b) { return a * b; }\nint use_static(void);\nint main(void) { return use_static() + helper(6, 7); }\n");
        try
        {
            var wat = Compiler.EmitWat(new[] { a, b });
            wat.ShouldContain("(func $helper__1 (param $x i32) (result i32)");
            wat.ShouldContain("call $helper__1");
            wat.ShouldContain("(func $helper (param $a i32) (param $b i32) (result i32)");
        }
        finally { File.Delete(a); File.Delete(b); }
    }

    [Theory]
    [InlineData("(int){ 5 }")]
    [InlineData("((int){ 5 })")]
    [InlineData("(((double){ 2.5 }))")]
    public void A_scalar_literal_in_parentheses_has_an_address(string literal)
    {
        // GH #466: the address is its frame slot's, as without the parentheses.
        var wat = Wat($"int main(void) {{ void *p = &{literal}; return p == 0; }}");
        Body(wat, "main").ShouldContain("local.get $__fp");
    }

    [Fact]
    public void An_array_literals_elements_get_their_slots()
    {
        // GH #466: a literal, a variadic call and a struct-returning call nested in an array literal.
        var wat = Wat("""
            #include <stdarg.h>
            struct s { int i; };
            static int v(int n, ...) { va_list ap; va_start(ap, n); int r = va_arg(ap, int); va_end(ap); return r; }
            static struct s make(int i) { struct s r = { i }; return r; }
            int main(void) {
                struct s **p = (struct s *[]){ &(struct s){ 1 } };
                int *q = (int[]){ v(1, 2) };
                struct s *m = (struct s[]){ make(7) };
                return p[0]->i + q[0] + m->i;
            }
            """);
        var body = Body(wat, "main");
        body.ShouldContain("call $v");
        // The result's slot is the call's hidden first argument.
        body.ShouldMatch(@"global\.get \$__sp\n(i32\.const \d+\ni32\.add\n)?i32\.const 7\ncall \$make");
    }

    [Theory]
    [InlineData("struct s *p = (struct s[]){ { 1 }, { 2 } };", 8)]
    [InlineData("struct t *p = (struct t[]){ { { 1 }, { 2, 3 } } };", 16)]
    public void The_braced_elements_of_an_array_literal_take_no_slot_of_their_own(string declaration, int frame)
    {
        // They are stored straight into the array's slot, so the frame is the array and the pointer.
        var wat = Wat($"struct s {{ int i; }}; struct t {{ struct s s; int a[2]; }};\nint main(void) {{ {declaration} return p == 0; }}");
        Body(wat, "main").ShouldContain($"i32.const {frame}\ni32.sub");
    }

    private static int Copies(string statements)
    {
        var wat = Wat($"struct s {{ int i; int j; }}; struct a {{ int v[2]; }}; int g(void);\nint g(void) {{ return 1; }}\n"
            + $"void f(struct s *p, int *q, int n) {{ struct s x; {statements} }}\nint main(void) {{ f(0, 0, 0); return 0; }}");
        return Body(wat, "f").Split('\n').Count(l => l == "memory.copy");
    }

    [Theory]
    // A literal something can point at, whose values may read it: built aside, then copied over (GH #472).
    [InlineData("p = &(struct s){ p->i + 1, p->j };", 1)]
    [InlineData("p = &(struct s){ p->j, p->i };", 1)]
    [InlineData("p = &((struct s){ (*p).i });", 1)]
    [InlineData("p = &(struct s){ q[0] };", 1)]
    [InlineData("p = &(struct s){ g() };", 1)]
    [InlineData("q = (struct a){ { q[1], 0 } }.v;", 1)]
    [InlineData("q = (int[]){ q[0] + 1, 2 };", 1)]
    // Constant values, or values that read no memory: stored in place.
    [InlineData("p = &(struct s){ 1, n };", 0)]
    [InlineData("q = (int[]){ 1, n + 1 };", 0)]
    // Nothing points at the literal: the one copy is the assignment's own.
    [InlineData("x = (struct s){ p->i + 1, p->j };", 1)]
    // A declaration is reached again while its object lives only by a goto.
    [InlineData("struct s v = { p->i };", 0)]
    [InlineData("again: ; struct s v = { p->i }; if (n--) goto again;", 1)]
    [InlineData("again: ; struct s v = { n }; if (n--) goto again;", 0)]
    [InlineData("again: ; struct s v = { v.i + 1 }; if (n--) goto again;", 1)]
    [InlineData("again: ; struct s v[2] = { { p->i }, { 2 } }; if (n--) goto again;", 1)]
    public void An_initializer_that_may_read_its_object_is_built_aside(string statements, int copies)
        => Copies(statements).ShouldBe(copies);

    [Fact]
    public void shift_result_keeps_the_left_operand_width()
    {
        // C99 6.5.7: a shift's type is the promoted LEFT operand's, regardless of the
        // count's type. `int << long` stays i32 — the i64 count is wrapped to i32.
        var wat = Wat("int main(void){ int x = 1; long s = 2; return x << s; }");
        wat.ShouldContain("i32.shl");
        wat.ShouldNotContain("i64.shl");
        wat.ShouldContain("i32.wrap_i64");
    }
}
