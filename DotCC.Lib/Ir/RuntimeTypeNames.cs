#nullable enable

using System.Collections.Generic;

namespace DotCC.Ir;

/// <summary>The types that the runtime (<c>DotCC.Libc</c>) provides and the IR refers to by name (<see cref="CType.Named"/>).
/// A program may declare a type of any name, so what dotcc brings in itself has names that no program declares: zig's are no
/// identifiers, and C reserves those that begin with two underscores. A C <c>struct Alignment</c> beside zig's
/// <c>std.mem.Alignment</c> stays another type that way. How a target spells them is its own business
/// (<c>CSharpTarget.TypeName</c>).</summary>
internal static class RuntimeTypeNames
{
    /// <summary>The empty struct that stands for zig's <c>void</c> as data.</summary>
    internal const string Unit = "dotcc.Unit";

    /// <summary>zig's fixed-buffer allocator, the second concrete allocator.</summary>
    internal const string FixedBufferAllocator = "std.heap.FixedBufferAllocator";

    /// <summary>zig's arena, the third concrete allocator (Milestone U).</summary>
    internal const string ArenaAllocator = "std.heap.ArenaAllocator";

    /// <summary>The table of functions <c>{ alloc, resize, remap, free }</c> that a <c>std.mem.Allocator</c> made by the program
    /// carries by value (Milestone W, part 1b).</summary>
    internal const string AllocatorVTable = "std.mem.Allocator.VTable";

    /// <summary>zig's alignment, which goes through the functions of that table.</summary>
    internal const string Alignment = "std.mem.Alignment";

    /// <summary>What <c>&lt;stdarg.h&gt;</c> makes C's <c>va_list</c> of, by the name gcc and clang give it.</summary>
    internal const string VaList = "__builtin_va_list";

    /// <summary>What <c>&lt;setjmp.h&gt;</c> makes C's <c>jmp_buf</c> of.</summary>
    internal const string JmpBuf = "__dotcc_jmp_buf";

    /// <summary>The C aggregates the runtime OWNS: C# structs nested in <c>Libc</c> (<c>Libc.tm</c>,
    /// <c>Libc.div_t</c>, ...) that the runtime's own functions take and return. The synthetic headers
    /// declare their bodies so the IR knows every field's type and the layout model covers them
    /// (<c>sizeof</c>, <c>offsetof</c>, initializers), but the backend emits no C# struct for one defined
    /// there: the bare name keeps resolving to the runtime's type through <c>using static DotCC.Libc.Libc;</c>.
    /// <para>Kept in sync with the runtime by <c>RuntimeOwnedAggregateTests</c>, which checks each header
    /// body against the nested C# type field by field, offset by offset.</para></summary>
    private static readonly HashSet<string> RuntimeOwned = new(System.StringComparer.Ordinal)
    {
        "tm", "timespec", "lconv", "div_t", "ldiv_t", "lldiv_t", "imaxdiv_t",
    };

    /// <summary>The runtime-owned aggregate set, for the sync test.</summary>
    internal static IReadOnlyCollection<string> RuntimeOwnedAggregates => RuntimeOwned;

    /// <summary>True when <paramref name="name"/> is an aggregate the runtime supplies as a type nested in
    /// <c>Libc</c>, whose body a synthetic header declares for the IR only.</summary>
    internal static bool IsRuntimeOwnedAggregate(string name) => RuntimeOwned.Contains(name);

    /// <summary>True when the C name <paramref name="name"/> is, in the IR, a type that the runtime supplies: one of those, or a
    /// typedef's name that the headers leave to it (<c>FILE</c>). A type of the program's own goes by another name.</summary>
    internal static bool IsRuntimes(string name)
        => RuntimeOwned.Contains(name) || System.Array.IndexOf(Compiler.PredefinedTypeNames, name) >= 0;
}
