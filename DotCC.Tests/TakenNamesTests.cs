#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DotCC.Backends;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// The names that mean something in the C# that dotcc writes around a program (<see cref="EmitHelpers.IsTaken"/>). A program
/// may use every one of them for its own types, functions, variables, fields and labels: they get another name in the C#
/// (GH #644). <c>EmittedCSharpTests</c> compiles and runs such programs.
/// </summary>
[Collection("ZigFrontend")]
public sealed class TakenNamesTests
{
    /// <summary>The types that the runtime declares outside a class, except those with type parameters: a name without type
    /// arguments does not mean one of those. <c>DotCC.Libc</c> is the source that every emitted program ends with.</summary>
    private static readonly IReadOnlyList<string> RuntimeTypes = typeof(DotCC.Libc.CBool).Assembly.GetTypes()
        .Where(t => !t.IsNested && t.Namespace == "DotCC.Libc" && !t.IsGenericType && !t.Name.Contains('<'))
        .Select(t => t.Name).Order(StringComparer.Ordinal).ToList();

    /// <summary>What a type has from <see cref="object"/>, as its own code sees it.</summary>
    private static readonly IReadOnlyList<string> ObjectMembers = typeof(object)
        .GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        .Where(m => m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly).Select(m => m.Name).Distinct().ToList();

    [Fact]
    public void The_taken_names_are_the_runtime_s_types_object_s_members_and_a_few_more()
    {
        RuntimeTypes.ShouldContain("Libc");
        ObjectMembers.ShouldContain("GetType");
        EmitHelpers.TakenNames.Except(RuntimeTypes).Except(ObjectMembers).Order(StringComparer.Ordinal).ShouldBe(
        [
            "Cond", "DotCC", "LongJmpToken", "Program", "System", "VaArg", "VaList", "_", "_va", "nameof",
        ]);
        RuntimeTypes.Concat(ObjectMembers).Except(EmitHelpers.TakenNames).ShouldBeEmpty();
    }

    /// <summary>Every name that a program can have in C# is one that no other name becomes.</summary>
    [Fact]
    public void Every_taken_name_becomes_another_one()
    {
        foreach (var name in EmitHelpers.TakenNames.Append("DotCcProgram").Append("DotCcAnythingElse"))
        {
            EmitHelpers.Id(name).ShouldBe("__dotcc_id_" + name);
            CSharpTarget.TypeName(name).ShouldBe("__dotcc_tag_" + name);
        }
        foreach (var name in new[] { "Path", "File", "Math", "Thread", "Slice", "ZigList", "Console", "system", "cond", "L" })
        {
            EmitHelpers.Id(name).ShouldBe(name);
            CSharpTarget.TypeName(name).ShouldBe(name);
        }
    }

    [Fact]
    public void A_c_program_may_use_them_for_everything_it_names()
    {
        var cs = Emit(".c", """
            struct Unit { int GetType; };
            union Alignment { int i; };
            enum Libc { ToString = 7 };
            typedef struct { int v; } Atomic;
            int System = 1;
            static int Cond(int DotCC) { return DotCC + System; }
            int main(void) {
                struct Unit u = { 42 }; union Alignment a = { 1 }; enum Libc l = ToString; Atomic t = { 3 };
                int Program = Cond(u.GetType);
                if (Program == 0) { goto Equals; }
            Equals:
                return Program + a.i + l + t.v;
            }
            """);
        foreach (var expected in new[]
        {
            "struct __dotcc_tag_Unit\n", "public int __dotcc_id_GetType;", "struct __dotcc_tag_Alignment\n", "enum __dotcc_tag_Libc",
            "__dotcc_id_ToString = 7", "struct __dotcc_tag_Atomic\n", "public static int __dotcc_id_System = 1;",
            "internal static int __dotcc_id_Cond(int __dotcc_id_DotCC)", "int __dotcc_id_Program = ", "goto __dotcc_id_Equals;",
        })
        {
            cs.ShouldContain(expected);
        }
    }

    [Fact]
    public void So_may_a_zig_program()
    {
        var cs = Emit(".zig", """
            const Allocator = struct { Equals: u8 };
            const Unit = enum { head, Finalize };
            var System: u8 = 1;
            fn Cond(Libc: u8) u8 { return Libc + System; }
            pub fn main() u8 {
                const a: Allocator = .{ .Equals = 42 };
                const Atomic: Unit = .Finalize;
                return if (Atomic == .Finalize) Cond(a.Equals) else 1;
            }
            """);
        foreach (var expected in new[]
        {
            "struct __dotcc_tag_Allocator\n", "public byte __dotcc_id_Equals;", "enum __dotcc_tag_Unit", "__dotcc_id_Finalize",
            "public static byte __dotcc_id_System = ", "__dotcc_id_Cond(byte __dotcc_id_Libc)", "__dotcc_id_Atomic",
        })
        {
            cs.ShouldContain(expected);
        }
    }

    /// <summary>A library exports a function under the name its source gives it.</summary>
    [Fact]
    public void An_exported_function_keeps_its_name()
        => Emit(".c", "int Cond(int System) { return System; }", library: true).ShouldContain(
            "EntryPoint = \"Cond\", CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]\n"
            + "    public static unsafe int __dotcc_id_Cond(int __dotcc_id_System) => DotCcLib.__dotcc_id_Cond(__dotcc_id_System);");

    /// <summary>The runtime's types with type parameters, .NET's types and the runtime's functions leave their names to the
    /// program.</summary>
    [Fact]
    public void Every_other_name_stays_as_it_is()
    {
        Emit(".c", """
            struct Path { int File; }; struct Slice { int v; };
            int Math(int Console) { return Console; }
            int main(void) { struct Path p = { 42 }; struct Slice s = { 0 }; return Math(p.File) + s.v; }
            """).ShouldSatisfyAllConditions(
            cs => cs.ShouldContain("struct Path\n"),
            cs => cs.ShouldContain("public int File;"),
            cs => cs.ShouldContain("struct Slice\n"),
            cs => cs.ShouldContain("internal static int Math(int Console)"));
    }

    private static string Emit(string extension, string source, bool library = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotcc-taken-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, source);
        try { return Compiler.EmitCSharp([path], emit: library ? EmitMode.SharedLib : EmitMode.File).ReplaceLineEndings("\n"); }
        finally { File.Delete(path); }
    }
}
