#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.FunctionalTests;

/// <summary>
/// End-to-end runs of zig <c>unreachable</c> standing where a value may (GH #480): after <c>orelse</c>, in an arm of a
/// value <c>if</c> / <c>switch</c> / <c>catch</c>, as a value loop's <c>else</c>, at a slice sink and as a call argument.
/// The emitted program is compiled and run in-process (<see cref="FixtureRunner"/>), so no zig is needed; the emit pins
/// alone do not prove that the C# compiles. Every program returns 42, as zig does (the same programs are the
/// <c>unreachable_value_*</c> rows of <see cref="ZigOracleTests"/>). The same holds for the other optionals <c>orelse</c>
/// takes (<see cref="ZigOrElseOptionalPrograms"/>): a chain and an optional function pointer, under <c>orelse</c> and a
/// payload capture, each call running once. And for the variants of a tagged union (a value <c>switch</c> over one,
/// GH #492, and a <c>void</c> variant, GH #497: <see cref="ZigUnionVariantPrograms"/>), each program with its own exit
/// code. And for a value that is one of several strings or arrays (GH #513, <see cref="ZigPeerTypePrograms"/>), or beside a
/// <c>null</c>, an optional or an error (GH #515, #516, #534, <see cref="ZigPeerOptionalPrograms"/>). And for the type that a
/// value has, and what a place takes of another one (GH #508, #535, #541, #542, #553, #583, <see cref="ZigPlacePrograms"/>). And
/// for what a loop does every turn (GH #414, <see cref="ZigLoopStepPrograms"/>), and when two values are the same (GH #562,
/// <see cref="ZigExpectEqualPrograms"/>). And for what an optional holds as a place (GH #560, <see cref="ZigPayloadPrograms"/>),
/// what <c>comptime</c> calls (GH #601, #606, <see cref="ZigComptimeRunPrograms"/>), an array in a tuple (GH #607,
/// <see cref="ZigTuplePrograms"/>), and the order in which things happen (GH #620, #621, #628, <see cref="ZigOrderPrograms"/>).
/// </summary>
public class ZigOptionalRunTests
{
    private static (string stdout, string stderr, int exit) Run(string source, bool onThisThread = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-zigopt-{Guid.NewGuid():N}.zig");
        File.WriteAllText(path, source);
        try
        {
            var cs = Compiler.EmitCSharp(new[] { path }, emit: EmitMode.File);
            if (onThisThread)
            {
                // The program runs `main` on a thread of its own, where a trap ends the process (as a zig panic does),
                // so a test that expects one runs the entry on the calling thread.
                cs.ShouldContain("__dotccThread.Start();");
                cs = cs.Replace("__dotccThread.Start();", "__DotCcEntry();").Replace("__dotccThread.Join();", "");
            }
            return FixtureRunner.CompileAndRunCapturingStreams(cs, Array.Empty<string>());
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [MemberData(nameof(ZigOrElseOptionalPrograms.All), MemberType = typeof(ZigOrElseOptionalPrograms))]
    public void A_program_with_orelse_over_an_optional_chain_or_function_pointer_returns_42(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(42);
    }

    [Theory]
    [MemberData(nameof(ZigUnreachableValuePrograms.All), MemberType = typeof(ZigUnreachableValuePrograms))]
    public void A_program_with_unreachable_as_a_value_returns_42(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(42);
    }

    [Theory]
    [MemberData(nameof(ZigUnionVariantPrograms.All), MemberType = typeof(ZigUnionVariantPrograms))]
    public void A_program_over_the_variants_of_a_tagged_union_returns_what_zig_returns(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(exit);
    }

    [Theory]
    [MemberData(nameof(ZigPeerTypePrograms.All), MemberType = typeof(ZigPeerTypePrograms))]
    public void A_value_that_is_one_of_several_strings_or_arrays_has_the_text_and_length_that_zig_gives_it(string name, string source, int exit)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(exit);
    }

    [Theory]
    [MemberData(nameof(ZigPeerOptionalPrograms.All), MemberType = typeof(ZigPeerOptionalPrograms))]
    public void A_value_beside_a_null_an_optional_or_an_error_has_the_type_and_value_that_zig_gives_it(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigPlacePrograms.All), MemberType = typeof(ZigPlacePrograms))]
    public void A_value_has_the_type_that_zig_gives_it_and_goes_where_zig_takes_it(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigLoopStepPrograms.All), MemberType = typeof(ZigLoopStepPrograms))]
    public void A_loop_evaluates_its_condition_and_its_continue_expression_every_turn(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigExpectEqualPrograms.All), MemberType = typeof(ZigExpectEqualPrograms))]
    public void Two_values_are_the_same_when_zig_says_so(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigPayloadPrograms.All), MemberType = typeof(ZigPayloadPrograms))]
    public void What_an_optional_or_a_tuple_holds_is_a_place(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigComptimeRunPrograms.All), MemberType = typeof(ZigComptimeRunPrograms))]
    public void A_function_does_the_same_at_compile_time_as_when_it_runs(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigOrderPrograms.All), MemberType = typeof(ZigOrderPrograms))]
    public void Everything_happens_once_and_when_zig_does_it(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigTuplePrograms.All), MemberType = typeof(ZigTuplePrograms))]
    public void An_array_in_a_tuple_lies_there(string name, string source)
    {
        name.ShouldNotBeNullOrEmpty();
        Run(source).exit.ShouldBe(200);
    }

    [Theory]
    [MemberData(nameof(ZigStringElementPrograms.All), MemberType = typeof(ZigStringElementPrograms))]
    public void An_element_of_a_known_string_is_a_u8_wherever_it_is_used(string name, string source, int exit, string output)
    {
        name.ShouldNotBeNullOrEmpty();
        var run = Run(source);
        run.exit.ShouldBe(exit);
        // `std.debug.print` writes to stderr.
        run.stderr.ReplaceLineEndings("\n").TrimEnd('\n').ShouldBe(output);
    }

    // Not an oracle row: `**` is in zig 0.16.0, but later versions of zig have removed it.
    [Fact]
    public void An_element_of_a_repeated_string_is_a_u8()
        => Run("""
            pub fn main() u8 {
                const s = "ab" ** 3;
                var i: usize = 1;
                _ = &i;
                const e = ("ab" ** 3)[1];
                if (e != 'b' or s[2] != 'a' or s[i] != 'b' or s[6] != 0 or @TypeOf(s[i]) != u8) return 1;
                return 42;
            }
            """).exit.ShouldBe(42);

    // Not an oracle row: `**` is in zig 0.16.0, but later versions of zig have removed it.
    [Fact]
    public void An_array_of_text_repeated_is_an_array_with_its_sentinel()
        => Run("""
            const x: [2:0]u8 = "ab".*;
            const H = struct { t: [4:0]u8, u: [4]u8, b: u8 };
            fn last(v: [4:0]u8) u8 { return v[3]; }
            fn plain(v: [4]u8) u8 { return v[3]; }
            pub fn main() u8 {
                if (last(x ** 2) != 'b' or last("ab".* ** 2) != 'b' or plain(x ** 2) != 'b') return 1;
                const h = H{ .t = x ** 2, .u = x ** 2, .b = 9 };
                var i = x ** 2;
                i[0] = 'q';
                var end: usize = 4;
                _ = &end;
                if (h.t[end] != 0 or h.t[2] != 'a' or h.u[3] != 'b' or h.b != 9 or i[1] != 'b' or i[end] != 0) return 2;
                return 42;
            }
            """).exit.ShouldBe(42);

    [Fact]
    public void Orelse_unreachable_over_null_throws()
    {
        Should.Throw<UnreachableException>(() => Run(
            "fn o() ?u8 { return null; }\n" +
            "pub fn main() u8 { return o() orelse unreachable; }\n", onThisThread: true));
    }

    [Fact]
    public void An_unreachable_call_argument_that_is_reached_throws()
    {
        Should.Throw<UnreachableException>(() => Run(
            "fn twice(x: u8) u8 { return x * 2; }\n" +
            "pub fn main() u8 { var k: u8 = 0; _ = &k; if (k == 0) return twice(unreachable); return 1; }\n", onThisThread: true));
    }
}
