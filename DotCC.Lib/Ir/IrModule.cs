#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

/// <summary>The FRONT-END-NEUTRAL typed IR module — what every front-end builds into and every backend
/// reads. It owns the program's output (<see cref="Functions"/>, <see cref="Globals"/>, the emitted
/// aggregate and enum definitions, <see cref="Diagnostics"/>, the Zig test manifest and error-code table),
/// the aggregate / enum REGISTRIES with their compile-time layout model (<see cref="SizeOfConst"/>,
/// <see cref="AlignOfConst"/>, <see cref="OffsetOfConstPath"/>, field types), and the comptime
/// interpreter (<see cref="ConstEval"/>, in <c>IrModule.Comptime.cs</c>).
/// <para>It knows nothing of any source language. The C front-end's binder is <see cref="IrBuilder"/>,
/// which builds into one of these (<see cref="IrBuilder.Module"/>); the Zig front-end's is
/// <c>ZigLowering</c>, a peer that holds one directly. Until the 2026-09 architecture review these were
/// one class — the C binder and the neutral IR were the same <c>IrBuilder</c>, so a second front-end
/// reached the IR through "internal shims" into the C binder's own tables.</para></summary>
internal sealed partial class IrModule
{
    // Struct/union name → its fields, so member access can resolve a field's
    // type. Keyed by the canonical (tag, or anonymous-typedef alias) name.
    internal Dictionary<string, List<StructField>> StructFields { get; } = new(StringComparer.Ordinal);
    // Whether each registered aggregate is a union — drives the compile-time layout
    // model (offsetof folding) and is set alongside every StructFields entry.
    internal Dictionary<string, bool> StructIsUnion { get; } = new(StringComparer.Ordinal);
    // Zig `packed struct`s (and no C aggregate, whose `packed` is in StructGnu): a struct among them is laid out as its
    // backing integer, its fields taking their bits from bit 0 with no gaps (see PlacePacked), and the C# backend emits it
    // so (GH #484).
    internal HashSet<string> PackedStructs { get; } = new(StringComparer.Ordinal);
    // C aggregates defined under `#pragma pack(N)`: name → N, the cap on every
    // member's alignment and on the aggregate's own, as the emitted
    // [StructLayout(Pack = N)] has it. Absent for natural alignment.
    internal Dictionary<string, int> StructPack { get; } = new(StringComparer.Ordinal);
    // C aggregates carrying GNU `packed` / `aligned(N)` of their own (a member's are on its
    // StructField). Absent for neither.
    internal Dictionary<string, GnuLayout> StructGnu { get; } = new(StringComparer.Ordinal);
    // Enum tag → its resolved CType.Enum, so `enum Tag` as a type resolves to the
    // real enum (not plain int). Anonymous-but-typedef'd enums are reached through
    // _typedefs instead (the alias maps to the same CType.Enum).
    internal Dictionary<string, CType.Enum> EnumTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>The types that C files declare at file scope by a name that others of these have too (<see cref="ProgramTypes"/>),
    /// with that C name. To C they can be compatible, as a <c>struct state</c> that one file defines and another only points
    /// to is, so a value of one can turn up where another is wanted.</summary>
    internal Dictionary<string, string> FileTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/>, what two files say of one thing, have in the same place two
    /// types that go together in C and that C# keeps apart: two that C calls by one name (<see cref="FileTypes"/>), or an enum and
    /// an integer (C11 6.7.2.2p4).</summary>
    internal bool DifferByFile(CType a, CType b) => !ReferenceEquals(a, b) && (a.Unqualified, b.Unqualified) switch
    {
        (CType.Pointer p, CType.Pointer q) => DifferByFile(p.Pointee, q.Pointee),
        (CType.Array p, CType.Array q) => DifferByFile(p.Element, q.Element),
        (CType.Func f, CType.Func g) => DifferByFile(f.Return, g.Return) || f.Params.Zip(g.Params).Any(p => DifferByFile(p.First, p.Second)),
        (CType.Named m, CType.Named n) => AreFileTypes(m.Name, n.Name),
        (CType.Enum m, CType.Enum n) => AreFileTypes(m.Name, n.Name),
        (CType.Enum, CType.Prim { Integer: true }) or (CType.Prim { Integer: true }, CType.Enum) => true,
        _ => false,
    };

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are two types that C calls by one name.</summary>
    private bool AreFileTypes(string a, string b) =>
        a != b && FileTypes.TryGetValue(a, out var name) && FileTypes.TryGetValue(b, out var other) && name == other;

    internal HashSet<string> EmittedTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>True when this module is one translation unit compiled to an object
    /// (<c>--emit=obj</c>). Its types are shared with every unit it links with, so each
    /// renders in full rather than trimmed to what this unit's own code uses.</summary>
    public bool IsObject { get; set; }

    /// <summary>
    /// Settle the names of what only one unit can name (<see cref="Symbol.IsTuLocal"/>), once every unit is bound. In C each unit
    /// has its own <c>static int count</c>; the emitted program has all its functions and objects in one place, where they need a
    /// name each. What has external linkage keeps its own, whether a unit defines it or only calls it (the library's
    /// <c>printf</c>, a function in another object). The first unit-local one of a name has it, if that is free; any other gets
    /// <c>name__2</c>, <c>name__3</c> and on, by its place among them. In an object (<paramref name="objectKey"/>) every one gets
    /// the unit's key too, since the objects it is linked with have theirs. Every reference holds the symbol, so it prints the new
    /// name.
    /// </summary>
    internal void LinkNames(string? objectKey)
    {
        var defined = Functions.Select(f => f.Sym).Concat(Globals.Select(g => g.Sym)).ToList();
        var named = defined.Concat(_referencedOutside).Concat(_references.Values.SelectMany(targets => targets));
        var taken = new HashSet<string>(named.Where(s => !s.IsTuLocal).Select(s => s.TargetName), StringComparer.Ordinal);
        taken.UnionWith(UnresolvedNames);
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sym in defined.Where(s => s.IsTuLocal))
        {
            var name = sym.TargetName;
            var place = places[name] = places.GetValueOrDefault(name) + 1;
            if (taken.Add(name)) { continue; }
            string other;
            do { other = $"{name}__{place++}"; }
            while (BlockNames.Contains(other) || !taken.Add(other));   // a local of that name would hide it
            sym.TargetName = other;
        }
        if (objectKey is not null)
        {
            foreach (var sym in defined.Where(s => s.IsTuLocal)) { sym.TargetName += "__" + objectKey; }
        }
        _ownFunctions = Functions.Select(f => f.Sym).Where(f => !f.IsTuLocal && !LibraryFunctions.Contains(f.Name)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The functions with external linkage that the program defines itself, by name (<see cref="LinkNames"/>).</summary>
    private HashSet<string> _ownFunctions = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="c"/> calls the C library's function of that name. A back end lowers some of those its own
    /// way (<c>printf</c>, <c>atomic_load</c>, a <c>malloc</c> it can keep on the stack), and a program may have a function or a
    /// variable of any such name, which is called as every other one is (GH #656).</summary>
    internal bool CallsLibrary(Call c)
    {
        if (c.CalleeSym is not { } callee) { return !_ownFunctions.Contains(c.Callee); }
        if (callee.IsCompilersOwn) { return true; }
        if (callee.Kind != SymKind.Func || callee.IsTuLocal || _ownFunctions.Contains(callee.Name)) { return false; }
        // Defined in no unit of this module, it can be another object's, if no header of the library declares it.
        return callee.FromSystemHeader || callee.Type.Unqualified is not CType.Func declared || CanBeLibrarys(callee.Name, declared);
    }

    /// <summary>The library's functions that a call was lowered of in place, so that the program must not turn out to have its own
    /// (<c>printf</c>, or a <c>malloc</c> that became a stack buffer). Only an object leaves that open: the linker sees to it.</summary>
    internal SortedSet<string> LibraryCallsInPlace { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the library's function <paramref name="name"/> can have the type that a program's own declaration gives
    /// it. <c>void printf(int fd, const char *format, ...)</c> is another <c>printf</c>, and what the library has only as a macro
    /// (<c>atomic_load</c>, <c>va_start</c>) no program declares unless it has its own.</summary>
    private static bool CanBeLibrarys(string name, CType.Func declared)
    {
        if (name.StartsWith("atomic_", StringComparison.Ordinal) || name.StartsWith("__atomic_", StringComparison.Ordinal)
            || name is "va_start" or "va_end" or "va_copy")
        {
            return false;
        }
        // `int printf();` says nothing of its parameters.
        return PrintfFormat.Parameters(name) is not { } fixedCount || declared is { Variadic: false, Params.Count: 0 }
            || declared.Variadic && declared.Params.Count == fixedCount && declared.Params[^1].Unqualified is CType.Pointer;
    }

    /// <summary>How many of <see cref="Functions"/>, the first of them, are those of C units.</summary>
    internal int CFunctionCount { get; set; }

    /// <summary>The names that the program uses without a symbol: a function no unit declares (<c>atomic_load</c>, which no header
    /// has a prototype for, and C90's implicit declarations) or a zig <c>extern fn</c>.</summary>
    internal HashSet<string> UnresolvedNames { get; } = new(StringComparer.Ordinal);

    /// <summary>The emitted names of every function's parameters and locals (<see cref="SymbolTable"/>).</summary>
    internal HashSet<string> BlockNames { get; } = new(StringComparer.Ordinal);

    /// <summary>The optional pieces of the runtime the program links, by the synthetic headers
    /// its units included (see <see cref="RuntimePieces"/>): <c>&lt;Python.h&gt;</c> brings the abi3
    /// shim, <c>&lt;pthread.h&gt;</c> or <c>&lt;sched.h&gt;</c> the POSIX threads. A program that
    /// defines those names itself instead (CPython, whose own headers shadow the synthetic
    /// <c>&lt;Python.h&gt;</c> and which stubs pthreads out on WASI-like targets) gets neither.</summary>
    public RuntimePieces RuntimePieces { get; set; }

    /// <summary>The struct and union tags the program's own sources name. One never completed is
    /// only ever pointed at (C11 6.7.2.3: an incomplete type), and the backend gives it an empty
    /// placeholder so the pointers have a type, unless it is in <see cref="RuntimeTags"/>.</summary>
    public HashSet<string> DeclaredTags { get; } = new(StringComparer.Ordinal);

    /// <summary>The tags a synthetic header names: <c>struct tm</c>, <c>struct stat</c> and the
    /// like are body-less there because the runtime supplies them as C# types.</summary>
    public HashSet<string> RuntimeTags { get; } = new(StringComparer.Ordinal);

    /// <summary>The functions a library unit defined (see <see cref="IrBuilder.AddUnit(Item, string, bool)"/>):
    /// the program defines none of them itself, so a backend may still lower a call to one
    /// its own way (the wat target expands a <c>printf</c> with a literal format inline) and
    /// keep the library's for the calls it cannot.</summary>
    public HashSet<string> LibraryFunctions { get; } = new(StringComparer.Ordinal);

    /// <summary>The file-scope objects (and function-scope statics) a library unit defined: a
    /// backend may leave out one nothing it emits reaches, as it does a library function.</summary>
    public HashSet<Symbol> LibraryGlobals { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The functions defined <c>[[gnu::constructor]]</c>, in the order they were defined:
    /// the program runs them before <c>main</c>, those with the lower
    /// <see cref="Symbol.ConstructorPriority"/> first (see <see cref="ConstructorsInOrder"/>).</summary>
    public List<Symbol> Constructors { get; } = new();

    /// <summary><see cref="Constructors"/> in the order they run: by priority, and in definition
    /// order among equals.</summary>
    public IEnumerable<Symbol> ConstructorsInOrder => Constructors.OrderBy(s => s.ConstructorPriority ?? DefaultConstructorPriority);

    /// <summary>The priority of a constructor that gives none (GCC's: after every one that does).</summary>
    public const int DefaultConstructorPriority = 65536;

    public List<FuncDef> Functions { get; } = new();
    public List<GlobalVar> Globals { get; } = new();
    public List<StructTypeDef> Types { get; } = new();
    public List<EnumTypeDef> Enums { get; } = new();
    public List<Diagnostic> Diagnostics { get; } = new();

    /// <summary>Zig test-mode manifest: each <c>test "name" {}</c> block, lowered to a runnable
    /// <c>anyerror!void</c> function that is recorded in <see cref="Functions"/> like any other,
    /// paired with its display name (in source order). Populated ONLY when the Zig front-end runs
    /// in test mode (<c>dotcc zig test</c>); empty otherwise. The backend hands it to the shell so
    /// the emitted program's entry point runs each test and reports pass/fail instead of calling
    /// <c>main</c>.</summary>
    public List<(string Name, Symbol Sym)> Tests { get; } = new();

    /// <summary>The Zig front-end's flat error set: each <c>error.Foo</c> name → its stable
    /// <c>ushort</c> code (1-based). Populated by <c>ZigFrontend.AddUnits</c> after lowering all
    /// units; consumed by the backend to emit the <c>__zigErrorName</c> code→name table that
    /// backs <c>@errorName</c> (Milestone X, part 1). Null/empty for a C-only program or a Zig
    /// program that never names an error.</summary>
    public IReadOnlyDictionary<string, int>? ZigErrorCodes { get; set; }

    /// <summary>C import-mode analysis results (<c>-l</c>): prototype-only functions a native library must
    /// resolve, and extern DATA referenced but defined nowhere. Computed by the C front-end from its own
    /// binding state and published here (<see cref="IrBuilder.Finish"/>) so the emit pass
    /// reads them off the module; empty for a Zig-only program.</summary>
    public IReadOnlyDictionary<string, Symbol> ProtoOnlyReferenced { get; internal set; } = new Dictionary<string, Symbol>(StringComparer.Ordinal);

    /// <summary>See <see cref="ProtoOnlyReferenced"/>.</summary>
    public IReadOnlyList<string> ExternDataReferenced { get; internal set; } = Array.Empty<string>();

    /// <summary>The extern objects a builtin header declares (<c>errno</c>), which the runtime provides;
    /// the import-mode warning for <see cref="ExternDataReferenced"/> skips them.</summary>
    public IReadOnlySet<string> ExternDataFromSystemHeader { get; internal set; } = new HashSet<string>(StringComparer.Ordinal);

    // ---- the compile-time layout model -------------------------------------

    /// <summary>The constant byte size of a type, from the layout model, so an array bound over it is exact.
    /// (<see cref="CType.SizeOf"/> alone is 0 for a struct, and so for an array of them.) Null for a type the model has
    /// no fields for, or an array of one: its size is not known here, which is not the same as 0. GNU's
    /// <c>sizeof(void)</c> is 1, where a zig <c>void</c> field takes no room.</summary>
    internal long? SizeOfConst(CType t)
    {
        var element = t.Unqualified is CType.Array a ? a.FlatElement.Unqualified : t.Unqualified;
        return element is CType.Named n && !StructFields.ContainsKey(n.Name) && !OpaqueObjects.ContainsKey(n.Name) && n.Name != RuntimeTypeNames.Unit ? null
            : t.Unqualified is CType.VoidType ? t.SizeOf
            : Layout(t).Size;
    }

    /// <summary>Whether a value of type <paramref name="t"/> has size zero: <c>void</c>, the runtime's <c>Unit</c>, zig's
    /// <c>u0</c> and an enum whose tag it is, an array of length 0 or of such elements, and a tuple, a registered struct or union with nothing but such fields. A name the
    /// model has no fields for (an opaque or incomplete type) is not. This is the one rule (GH #483) for which fields take
    /// no storage in the emitted program. C's <c>sizeof(void)</c> stays 1 (<see cref="SizeOfConst"/>).</summary>
    internal bool IsZeroSize(CType t) => t.Unqualified switch
    {
        CType.VoidType => true,
        CType.Prim { Integer: true, Bits: 0 } => true,
        CType.Enum e => IsZeroSize(e.Underlying),
        CType.Array a => ArrayCount(a) == 0 || IsZeroSize(a.FlatElement),
        CType.Tuple tuple => tuple.Elements.All(IsZeroSize),
        CType.Named n => StructFields.TryGetValue(n.Name, out var fields)
            ? fields.All(f => IsZeroSize(f.Type))
            : n.Name == RuntimeTypeNames.Unit,
        _ => false,
    };

    /// <summary>The number of innermost elements of an array type (0 for an unsized one).</summary>
    private static int ArrayCount(CType.Array a)
    {
        var count = 1;
        for (CType c = a; c is CType.Array ca; c = ca.Element) { count *= ca.Slots ?? 0; }
        return count;
    }

    // ---- compile-time C-ABI layout (for offsetof / sizeof folding) --------
    // The .NET blittable layout dotcc emits (sequential structs, explicit unions,
    // natural alignment on this LP64 target) matches the C ABI for the types it
    // models, so size/offset can be computed at compile time — which an array bound
    // like `char padding[offsetof(T, m)]` requires (Lua's alignment-union trick).

    /// <summary>The ABI alignment (in bytes) of a type — the comptime value of Zig's
    /// <c>@alignOf(T)</c> (Milestone T, part 4). A pure compile-time constant on this LP64 target, so
    /// the Zig front-end folds it straight to a literal; surfaced here because <see cref="Layout"/> is
    /// private and the layout model (natural alignment, struct = max field alignment) lives in this
    /// type.</summary>
    internal int AlignOfConst(CType t) => Layout(t).Align;

    /// <summary>The (size, alignment) of the objects a header names and the target's runtime
    /// defines, which have no fields here: the C# runtime's <c>&lt;threads.h&gt;</c> handles (one
    /// <c>int</c> each, <c>Libc.mtx_t</c> and its siblings) unless the target gives its own
    /// (<see cref="DotCC.Backends.WatBackend.RuntimeObjects"/>). Only C# sizes a <c>va_list</c>, which holds
    /// a managed reference.</summary>
    internal IReadOnlyDictionary<string, (int Size, int Align)> OpaqueObjects { get; set; } = CSharpRuntimeObjects;

    private static readonly Dictionary<string, (int Size, int Align)> CSharpRuntimeObjects = new(StringComparer.Ordinal)
    {
        ["thrd_t"] = (4, 4), ["mtx_t"] = (4, 4), ["cnd_t"] = (4, 4), ["tss_t"] = (4, 4),
    };

    /// <summary>The first type the fields hold by value that the model has no layout for, or null.
    /// Offsets and sizes computed past such a field are wrong.</summary>
    internal string? UnsizedTypeIn(IReadOnlyList<StructField> fields)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? Walk(IReadOnlyList<StructField> held)
        {
            foreach (var f in held)
            {
                if (ByValue(f.Type) is not CType.Named n) { continue; }
                if (!StructFields.TryGetValue(n.Name, out var inner))
                {
                    if (OpaqueObjects.ContainsKey(n.Name)) { continue; }
                    return n.Name;
                }
                if (seen.Add(n.Name) && Walk(inner) is { } found) { return found; }
            }
            return null;
        }
        return Walk(fields);
    }

    /// <summary>Whether <c>packed</c> or <c>aligned</c> is in a struct or union held by value in
    /// <paramref name="type"/>, at any depth.</summary>
    internal bool HoldsGnuLayout(CType type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool Walk(CType t) =>
            ByValue(t) is CType.Named n && seen.Add(n.Name)
            && (StructGnu.ContainsKey(n.Name)
                || StructFields.TryGetValue(n.Name, out var fields) && fields.Exists(f => f.Packed || f.Align > 0 || Walk(f.Type)));
        return Walk(type);
    }

    /// <summary>The type an object of <paramref name="t"/> holds: an array's element, else itself.</summary>
    private static CType ByValue(CType t) => t.Unqualified is CType.Array a ? a.FlatElement.Unqualified : t.Unqualified;

    /// <summary>The (size, alignment) in bytes of a type under the C ABI / .NET
    /// blittable layout.</summary>
    private (int Size, int Align) Layout(CType t)
    {
        switch (t.Unqualified)
        {
            // zig's `u0` takes no room, though the C# byte that carries its value does.
            case CType.Prim { Integer: true, Bits: 0 }: return (0, 1);
            case CType.Prim p: return (p.Bytes, p.Bytes);
            case CType.Pointer or CType.Func: return (8, 8);
            case CType.Array a:
            {
                var (es, ea) = Layout(a.FlatElement);
                var count = 1;
                for (CType c = a; c is CType.Array ca; c = ca.Element) { count *= ca.Slots ?? 0; }
                return (es * count, ea);
            }
            case CType.Named n when !StructFields.ContainsKey(n.Name) && OpaqueObjects.TryGetValue(n.Name, out var opaque):
                return opaque;
            case CType.Named n: return LayoutAggregate(n.Name);
            // An enum is laid out as its underlying integer (a C# enum field is).
            case CType.Enum e: return Layout(e.Underlying);
            // _Float128 wraps a UInt128, which .NET aligns to 16 on x64, as gcc does.
            case CType.Float128Type: return (16, 16);
            // double _Complex: two doubles, the real part first (C11 6.2.5p13).
            case CType.ComplexType: return (16, 8);
            // zig's `void` and an enum literal's type take no room.
            case CType.VoidType or CType.EnumLiteral: return (0, 1);
            // Vector128<T> and its siblings are aligned to their size; a comparison's lane mask is a `ulong`.
            case CType.Vector v: return (v.SizeOf, v.SizeOf);
            // Nullable<T>: a flag, then the value. Over a payload of size zero the runtime's ZeroOptional<T>: the flag
            // alone, as zig has it (GH #483).
            case CType.Optional o: return IsZeroSize(o.Inner) ? (1, 1) : Sequence([(1, 1), Layout(o.Inner)]);
            // ErrUnion<T>: the error code, then the payload (an integer for a pointer). Over a payload of size zero
            // ZeroErrUnion<T>: the code alone.
            case CType.ErrorUnion eu:
                return IsZeroSize(eu.Payload) ? (2, 2) : Sequence([(2, 2), Layout(eu.Payload)]);
            // A tuple's fields go by descending alignment, so only its end is padded. An element of size zero is not in the
            // emitted ValueTuple, which has no way to take its alignment either: zig gives `struct { [0]u64, u8 }` size 1 too, but alignment 8.
            case CType.Tuple tuple:
                return Sequence(tuple.Elements.Where(e => !IsZeroSize(e)).Select(Layout).OrderByDescending(e => e.Align));
            // The runtime's own values: an error code, and the pointer-sized words of a slice, a list or an allocator.
            default: return (t.SizeOf, Math.Min(8, t.SizeOf));
        }
    }

    /// <summary>The (size, alignment) of values laid out one after another, each at its own alignment and the whole
    /// rounded up to the largest.</summary>
    private static (int Size, int Align) Sequence(IEnumerable<(int Size, int Align)> parts)
    {
        int size = 0, align = 1;
        foreach (var (partSize, partAlign) in parts)
        {
            size = RoundUp(size, partAlign) + partSize;
            align = Math.Max(align, partAlign);
        }
        return (RoundUp(size, align), align);
    }

    /// <summary>The (size, alignment) of a registered struct/union (see <see cref="Place"/>).</summary>
    private (int Size, int Align) LayoutAggregate(string name) => Place(name, places: null);

    /// <summary>
    /// Lay out a registered struct/union, the one walk behind <c>sizeof</c> and <c>offsetof</c>.
    /// A struct's fields go in order, each aligned up to its own alignment; a union's all sit at
    /// 0. A field's alignment is its type's, 1 when the field or its aggregate is packed, raised
    /// to its own <c>aligned(N)</c>, then capped by <c>#pragma pack</c>. The aggregate's is its
    /// fields' largest, raised to its own <c>aligned(N)</c>, and the size rounds up to it.
    /// Consecutive bit-fields share a storage unit of their type's size while they fit, as the C#
    /// backend packs them (CSharpBackend.PackBitFieldRun): zig's <c>packed struct(u8) { a: bool, … }</c>
    /// is ONE byte (task #156), not one per field, and so is C's <c>unsigned a : 3, b : 5;</c> unit.
    /// A zero-width one closes the unit, as does one with an alignment of its own.
    /// </summary>
    /// <param name="name">The aggregate.</param>
    /// <param name="places">Receives each field's place, in declaration order; null to size only.</param>
    private (int Size, int Align) Place(string name, List<FieldPlace>? places)
    {
        if (!StructFields.TryGetValue(name, out var fields)) { return (0, 1); } // opaque/unknown
        var isUnion = StructIsUnion.GetValueOrDefault(name);
        if (!isUnion && PackedStructs.Contains(name)) { return PlacePacked(name, fields, places); }
        var gnu = StructGnu.GetValueOrDefault(name);
        var packed = PackedStructs.Contains(name) || gnu.Packed;   // no inter-field padding
        var cap = StructPack.GetValueOrDefault(name);   // #pragma pack(N): no alignment beyond N
        int align = 1, size = 0, off = 0, unitOff = 0, unitBytes = -1, unitUsed = 0;
        foreach (var f in fields)
        {
            // Once for both: a second walk here would double at each level of nesting.
            var (fs, natural) = Layout(f.Type);
            var fa = FieldAlign(f, natural, packed, cap);
            if (!isUnion && f.BitWidth is { } width)
            {
                if (width == 0)
                {
                    unitBytes = -1;
                    places?.Add(new FieldPlace(f, off, 0, 0));
                    continue;
                }
                if (f.Align == 0 && unitBytes == fs && unitUsed + width <= fs * 8)
                {
                    places?.Add(new FieldPlace(f, unitOff, unitUsed, fs));
                    unitUsed += width;
                    continue;
                }
                off = RoundUp(off, fa);
                unitOff = off;
                unitBytes = fs;
                unitUsed = width;
                places?.Add(new FieldPlace(f, off, 0, fs));
                off += fs;
            }
            else if (isUnion)
            {
                places?.Add(new FieldPlace(f, 0, 0, f.IsBitField ? fs : 0));
                if (fs > size) { size = fs; }
            }
            else
            {
                if (!LeavesBitUnitOpen(f)) { unitBytes = -1; }
                off = RoundUp(off, fa);
                places?.Add(new FieldPlace(f, off, 0, 0));
                off += fs;
            }
            if (fa > align) { align = fa; }
        }
        align = Math.Max(align, gnu.Align);
        return (RoundUp(isUnion ? size : off, align), align);
    }

    /// <summary>The alignment of the field <paramref name="f"/>, whose type has the alignment <paramref name="natural"/>, in an
    /// aggregate that is <paramref name="packed"/> or not, with the <paramref name="cap"/> of <c>#pragma pack</c> or 0 (see
    /// <see cref="Place"/>).</summary>
    private static int FieldAlign(StructField f, int natural, bool packed, int cap)
    {
        var align = Math.Max(packed || f.Packed ? 1 : natural, f.Align);
        return cap > 0 ? Math.Min(align, cap) : align;
    }

    /// <summary>The alignment of the field that the member access <paramref name="m"/> names, or null when unknown.</summary>
    internal int? AlignOfMember(Member m) => MemberOwner(m) is { } owner && FieldOf(m) is { } field
        ? FieldAlign(field, Layout(field.Type).Align, PackedStructs.Contains(owner.Name) || StructGnu.GetValueOrDefault(owner.Name).Packed, StructPack.GetValueOrDefault(owner.Name))
        : null;

    /// <summary>
    /// Lay out a zig <c>packed struct</c> (GH #484): its fields take their bits in order from bit 0, with no gaps, and it
    /// has the size and alignment of the integer as wide as their total. Past 128 bits, which no integer here holds, the
    /// alignment is 16 and the size rounds up to it. A field that starts on a byte and fills its type is placed as any
    /// field is. Any other one is placed as a bit-field of its width: in a storage unit of 1, 2, 4 or 8 bytes inside the
    /// struct that holds all its bits, or, where it needs more, in none (<see cref="FieldPlace.UnitBytes"/> 0).
    /// </summary>
    private (int Size, int Align) PlacePacked(string name, List<StructField> fields, List<FieldPlace>? places)
    {
        var widths = new int[fields.Count];
        var total = 0;
        for (var i = 0; i < fields.Count; i++)
        {
            widths[i] = PackedBitsOf(fields[i].Type, name, fields[i].Name);
            total += widths[i];
        }
        var size = total == 0 ? 0 : ((CType.Prim)CType.IntegerOf(total, signed: false)).Bytes;
        var align = Math.Clamp(size, 1, 16);
        if (places is null) { return (size, align); }
        var bit = 0;
        for (var i = 0; i < fields.Count; i++)
        {
            var (f, width) = (fields[i], widths[i]);
            var at = bit / 8;
            var within = bit % 8;
            bit += width;
            if (width == 0 || within == 0 && width == Layout(f.Type).Size * 8)
            {
                places.Add(new FieldPlace(f, at, 0, 0));
                continue;
            }
            var unit = (within + width) switch { <= 8 => 1, <= 16 => 2, <= 32 => 4, <= 64 => 8, _ => 0 };
            // A unit that would reach past the struct starts earlier instead.
            var start = unit > 0 && at + unit > size ? size - unit : at;
            places.Add(new FieldPlace(f with { BitWidth = width }, start, within + (at - start) * 8, unit));
        }
        return (size, align);
    }

    /// <summary>The bits a field of type <paramref name="type"/> takes in a zig <c>packed struct</c>: an integer's, float's
    /// or enum tag's width, 1 for a <c>bool</c>, 64 for a pointer, a nested packed struct's total, a packed union's widest
    /// field and none for a type of size zero. Any other type has no bit layout and is refused.</summary>
    private int PackedBitsOf(CType type, string owner, string field)
    {
        if (IsZeroSize(type)) { return 0; }
        switch (type.Unqualified)
        {
            case CType.Prim { Name: "_Bool" }: return 1;
            case CType.Prim { IsComptimeInt: false } p: return p.Bits;
            case CType.Enum e: return PackedBitsOf(e.Underlying, owner, field);
            case CType.Pointer or CType.Func: return 64;
            case CType.Float128Type: return 128;
            case CType.Named n when StructFields.TryGetValue(n.Name, out var inner):
                if (StructIsUnion.GetValueOrDefault(n.Name))
                {
                    return inner.Count == 0 ? 0 : inner.Max(f => PackedBitsOf(f.Type, n.Name, f.Name));
                }
                if (PackedStructs.Contains(n.Name)) { return inner.Sum(f => PackedBitsOf(f.Type, n.Name, f.Name)); }
                break;
        }
        throw new IrUnsupportedException(
            $"zig: the field '{field}' of packed struct '{owner}' is a {type.Describe()}, which has no bit layout: a packed "
            + "struct holds integers, bools, enums, floats, pointers and other packed structs and unions");
    }

    /// <summary>The <c>@bitSizeOf</c> of the zig <c>packed struct</c> <paramref name="name"/>, the sum of its fields' bits,
    /// or null when it is no packed struct.</summary>
    internal int? PackedBitSize(string name) =>
        IsPackedStruct(name) && StructFields.TryGetValue(name, out var fields)
            ? fields.Sum(f => PackedBitsOf(f.Type, name, f.Name))
            : null;

    /// <summary>Whether <paramref name="name"/> is a zig <c>packed struct</c>, not a packed union.</summary>
    internal bool IsPackedStruct(string name) => PackedStructs.Contains(name) && !StructIsUnion.GetValueOrDefault(name);

    /// <summary>
    /// The layout gcc gives a packed struct or union with bit-fields in it: gcc packs the bits of
    /// a packed one across storage units, where dotcc keeps each in a whole unit of its type.
    /// Returns gcc's size when any named member lands elsewhere or the size differs, else null.
    /// </summary>
    internal int? GccSizeIfBitFieldsDiffer(string name)
    {
        if (!StructFields.TryGetValue(name, out var fields)) { return null; }
        var gnu = StructGnu.GetValueOrDefault(name);
        if (!fields.Exists(f => f.IsBitField && (gnu.Packed || f.Packed))) { return null; }
        var ours = new List<FieldPlace>(fields.Count);
        var (size, _) = Place(name, ours);
        var isUnion = StructIsUnion.GetValueOrDefault(name);
        var cap = StructPack.GetValueOrDefault(name);
        long bit = 0, end = 0;
        var align = Math.Max(1, gnu.Align);
        var differs = false;
        for (var i = 0; i < fields.Count; i++)
        {
            var f = fields[i];
            var (fs, fa) = Layout(f.Type);
            var packed = gnu.Packed || f.Packed;
            var typeAlign = fa;
            if (packed) { fa = 1; }
            if (f.Align > fa) { fa = f.Align; }
            if (cap > 0 && fa > cap) { fa = cap; }
            if (isUnion) { bit = 0; }
            long at;
            if (f.BitWidth is { } width)
            {
                if (width == 0)
                {
                    bit = RoundUpBits(bit, typeAlign * 8);
                    end = Math.Max(end, bit); // a trailing one still sizes the struct
                    continue;
                }
                if (f.Align > 0) { bit = RoundUpBits(bit, fa * 8); }
                else if (!packed && bit / (fs * 8) != (bit + width - 1) / (fs * 8)) { bit = RoundUpBits(bit, typeAlign * 8); }
                at = bit;
                bit += width;
            }
            else
            {
                bit = RoundUpBits(bit, fa * 8L);
                at = bit;
                bit += fs * 8L;
            }
            end = Math.Max(end, bit);
            if (f.Name.Length == 0) { continue; }
            align = Math.Max(align, fa);
            if (at != ours[i].Offset * 8L + ours[i].BitOffset) { differs = true; }
        }
        var gccSize = RoundUp((int)((end + 7) / 8), align);
        return differs || gccSize != size ? gccSize : null;
    }

    private static long RoundUpBits(long v, long align) => align <= 1 ? v : (v + align - 1) / align * align;

    /// <summary>The byte offset of a (possibly nested) member-designator within
    /// struct <paramref name="structName"/> — per-level offsets summed, each
    /// intermediate level resolved through its member's type. Null if any level
    /// isn't modelled.</summary>
    internal int? OffsetOfConstPath(string structName, IReadOnlyList<string> path)
    {
        var total = 0;
        var current = structName;
        for (var i = 0; i < path.Count; i++)
        {
            var seg = path[i];
            if (OffsetOfConst(current, seg) is not { } off
                || !StructFields.TryGetValue(current, out var fields)) { return null; }
            total += off;
            if (i == path.Count - 1) { break; }   // final segment — no deeper level to name
            CType? segType = null;
            foreach (var f in fields)
            {
                if (f.Name == seg) { segType = f.Type; break; }
            }
            if ((segType?.Unqualified as CType.Named)?.Name is not { } next) { return null; }
            current = next;
        }
        return total;
    }

    /// <summary>The byte offset of <paramref name="member"/> within struct
    /// <paramref name="structName"/> (0 for any union member), or null if unknown. For a
    /// bit-field, the offset of its storage unit, and for a field of a zig packed struct the byte its first bit is
    /// in.</summary>
    internal int? OffsetOfConst(string structName, string member) =>
        FieldPlaceOf(structName, member) is { } place
            ? place.Offset + (IsPackedStruct(structName) ? place.BitOffset / 8 : 0)
            : null;

    /// <summary>Where one field of a struct or union lives in the layout model: the byte
    /// <see cref="Offset"/> of the field, or, for a bit-field, of the storage unit it shares
    /// (<see cref="UnitBytes"/> wide, its declared type's size), with its lowest bit at
    /// <see cref="BitOffset"/> within the unit, the first field of a unit taking the low bits.</summary>
    internal readonly record struct FieldPlace(StructField Field, int Offset, int BitOffset, int UnitBytes);

    /// <summary>The place of <paramref name="member"/> in <paramref name="structName"/>, or
    /// null when either is unknown.</summary>
    internal FieldPlace? FieldPlaceOf(string structName, string member)
    {
        if (FieldPlaces(structName) is not { } places) { return null; }
        foreach (var p in places)
        {
            if (p.Field.Name == member) { return p; }
        }
        return null;
    }

    /// <summary>The struct or union the member access <paramref name="m"/> reads from, or null when its base has no such
    /// type.</summary>
    internal static CType.Named? MemberOwner(Member m)
    {
        var owner = m.Arrow
            ? m.Base.Type.Unqualified switch
            {
                CType.Pointer p => p.Pointee,
                CType.Array a => a.Element,
                var other => other,
            }
            : m.Base is VarRef { Sym.Type: var symType } && symType.Unqualified is CType.Named ? symType : m.Base.Type;
        return owner.Unqualified as CType.Named;
    }

    /// <summary>The declaration of the field the member access <paramref name="m"/> names, or null when unknown.</summary>
    internal StructField? FieldOf(Member m)
    {
        if (MemberOwner(m) is not { } owner || StructFieldsOf(owner.Name) is not { } fields) { return null; }
        foreach (var f in fields)
        {
            if (f.Name == m.Field) { return f; }
        }
        return null;
    }

    /// <summary>The bit-field whose value the C expression <paramref name="e"/> has: one it reads, or one it has just stored
    /// to. Null for any other expression.</summary>
    private StructField? BitFieldValueOf(CExpr e) => e switch
    {
        Paren p => BitFieldValueOf(p.Inner),
        Member m => FieldOf(m) is { IsBitField: true } field ? field : null,
        Assign a => BitFieldValueOf(a.Target),
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } u => BitFieldValueOf(u.Operand),
        CommaOp { Items: [.., var last] } => BitFieldValueOf(last),
        _ => null,
    };

    /// <summary>The type C's integer promotions give the bit-field value <paramref name="e"/> where its declared type alone
    /// would give another: <c>int</c> when that holds every value of the field's width, whatever type the field was declared
    /// with (C11 6.3.1.1p2), and <c>unsigned int</c> for a 32-bit field of a wider unsigned type, as gcc and clang have it.
    /// Null for any other expression.</summary>
    internal CType? PromotedBitField(CExpr e)
    {
        if (BitFieldValueOf(e) is not { BitWidth: { } width } field
            || CType.IntegerPromote(field.Type).Unqualified is not CType.Prim { Integer: true } declared)
        {
            return null;
        }
        var promoted = width < 32 || width == 32 && declared.Signed ? CType.Int : width == 32 ? CType.UInt : declared;
        return promoted.Equals(declared) ? null : promoted;
    }

    /// <summary>An operand of a C operator that promotes it, as an expression whose type is the promoted one whenever the
    /// type it was declared with does not say so (<see cref="PromotedBitField"/>).</summary>
    internal CExpr Promoted(CExpr e) => PromotedBitField(e) is { } type ? new Cast(type, e) { Type = type, Pos = e.Pos } : e;

    /// <summary>Every field's place in <paramref name="structName"/> (see <see cref="Place"/>): a
    /// union's every field at 0, and for a bit-field the offset of its storage unit. Null when
    /// unknown.</summary>
    internal IReadOnlyList<FieldPlace>? FieldPlaces(string structName)
    {
        if (!StructFields.TryGetValue(structName, out var fields)) { return null; }
        var places = new List<FieldPlace>(fields.Count);
        Place(structName, places);
        return places;
    }

    /// <summary>Whether <paramref name="f"/> stands between bit-fields without ending their run: a field of size zero
    /// that is not itself a bit-field, as zig's <c>packed struct { a: u3, z: u0, b: u5 }</c> is one byte (GH #483). A
    /// zero-length array is a C member and ends the run.</summary>
    internal bool LeavesBitUnitOpen(StructField f) =>
        !f.IsBitField && f.Type.Unqualified is not CType.Array && IsZeroSize(f.Type);

    private static int RoundUp(int v, int align) => align <= 1 ? v : (v + align - 1) / align * align;

    // ---- shared aggregate API for a second frontend (Zig) -----------------
    // The struct/enum field tables (StructFields / StructIsUnion / EnumTypes) are
    // private to the C build, but the registries they feed (Types / Enums) and the
    // layout/field-type model are frontend-neutral. These `internal` shims let the Zig
    // frontend register the SAME def records and resolve field types through the SAME
    // tables — no duplication, no behavior change for C, AOT-clean. The first shared-code
    // addition since the IFrontend seam (Zig Milestone D); see ZigLowering.

    /// <summary>Register a Zig struct/union under <paramref name="name"/>: add it to the
    /// emitted <see cref="Types"/> list AND the field/union layout tables so member access
    /// and <c>sizeof</c>/<c>offsetof</c> resolve through the same compile-time model the C
    /// frontend uses. Idempotent on the name — a second registration of the SAME shape is ignored,
    /// but one that would silently REDEFINE an existing aggregate (same name, different fields or
    /// union-ness) throws: the emitted C# has one type per name, so the second definition would be
    /// dropped and every use of it would read the first one's layout. An imported Zig module's containers
    /// are registered under module-qualified names (<c>fmt__Options</c>), so two modules no longer meet
    /// here; what remains is two C translation units defining a different <c>struct</c> of one tag, or a
    /// name clash no qualification covers — a loud error beats a silent miscompile.</summary>
    internal void RegisterStructType(string name, List<StructField> fields, bool isUnion, AggregateLayout layout = AggregateLayout.Default)
    {
        if (StructFields.TryGetValue(name, out var already)
            && (isUnion != StructIsUnion[name] || !already.SequenceEqual(fields)))
        {
            throw new IrUnsupportedException(
                $"two different aggregates are both named '{name}' — the emitted C# can only carry one, so the "
                + "second definition would be silently dropped (C: two translation units defining a different "
                + $"`struct {name}`)");
        }
        if (EmittedTypes.Add(name))
        {
            StructFields[name] = fields;
            StructIsUnion[name] = isUnion;
            if (layout == AggregateLayout.Packed) { PackedStructs.Add(name); }
            Types.Add(new StructTypeDef(name, fields, isUnion, layout));
        }
    }

    /// <summary>The aggregates a lazily prepared Zig module registered (std, a sibling file), which the backend emits
    /// only when the program reaches them (task #194). zig analyses a declaration only when something references it, so
    /// std.Deque's test-only <c>FuzzAllocator</c> (a field of type <c>*std.testing.Smith</c>) must not bring std.Build,
    /// os.windows and dwarf into the program; a C or root-unit aggregate is always emitted.</summary>
    internal HashSet<string> PrunableTypes { get; } = new(System.StringComparer.Ordinal);

    /// <summary>The statics the Zig binder made for compile-time constants something takes the address of: an
    /// <c>&amp;.{ … }</c> literal, a container or module const (GH #163). Two things set them apart from a global the
    /// program declares. Most are read only while lowering (a <c>builtin.cpu.has(…)</c> that folds), so a backend emits
    /// one only when something it emits names it. And their values depend on no runtime state, so they are initialized
    /// before every other global, whose initializer may call a function that reads one.</summary>
    internal HashSet<Symbol> ConstStatics { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The error each zig <c>const</c> that names one holds (<c>const ex: E = error.X;</c>), by its name: a prong of a
    /// switch written as the constant is that error.</summary>
    internal Dictionary<Symbol, string> ZigErrorConsts { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many of <see cref="ConstStatics"/> have no name in the source. Numbered over the whole program: every
    /// root unit's are called <c>root__anonN</c>, and two units with a literal each had collided.</summary>
    internal int AnonStaticCount { get; set; }

    /// <summary>What each definition names, as the C binder resolved it: the functions and file-scope
    /// objects a function's body or an object's initializer (the owner) refers to. A reference made
    /// outside any definition (a file-scope <c>sizeof</c> operand, an array dimension) is in
    /// <see cref="_referencedOutside"/>. <see cref="UnreachedTuLocals"/> walks it.</summary>
    private readonly Dictionary<Symbol, HashSet<Symbol>> _references = new();

    /// <summary>The functions and objects named outside any definition, which count as reached.</summary>
    private readonly HashSet<Symbol> _referencedOutside = new();

    /// <summary>Record that <paramref name="owner"/>'s definition (null: no definition) names
    /// <paramref name="target"/>.</summary>
    internal void NoteReference(Symbol? owner, Symbol target)
    {
        if (owner is null)
        {
            _referencedOutside.Add(target);
            return;
        }
        if (!_references.TryGetValue(owner, out var targets))
        {
            targets = new HashSet<Symbol>();
            _references[owner] = targets;
        }
        targets.Add(target);
    }

    /// <summary>The internal-linkage functions and objects (<see cref="Symbol.IsTuLocal"/>) nothing
    /// reaches from a definition with external linkage, so no program can call or read them: a
    /// C compiler emits no code for them, and the backends leave them out. Every header
    /// <c>static inline</c> a unit includes is one, and an object compiled from CPython carried
    /// 600 of them per unit, most never called. The C binder records every name it resolves
    /// (<see cref="NoteReference"/>), so the walk sees all of a TU-local definition's uses, and the
    /// Zig binder, which records none, notes each of its own as reached (a constant's static is
    /// pruned by <see cref="ConstStatics"/> instead); one it missed would be named but not defined, which the
    /// C# build reports rather than miscompiling. A constructor (<see cref="Constructors"/>) is a root.</summary>
    internal HashSet<Symbol> UnreachedTuLocals()
    {
        var reached = new HashSet<Symbol>();
        var pending = new Stack<Symbol>();
        void Reach(Symbol s)
        {
            if (reached.Add(s)) { pending.Push(s); }
        }
        foreach (var f in Functions) { if (!f.Sym.IsTuLocal) { Reach(f.Sym); } }
        foreach (var g in Globals) { if (!g.Sym.IsTuLocal) { Reach(g.Sym); } }
        foreach (var s in _referencedOutside) { Reach(s); }
        // A constructor runs before main with no call naming it, so it counts as reached.
        foreach (var s in Constructors) { Reach(s); }
        while (pending.TryPop(out var s))
        {
            if (_references.TryGetValue(s, out var targets))
            {
                foreach (var t in targets) { Reach(t); }
            }
        }
        var unreached = new HashSet<Symbol>();
        foreach (var f in Functions) { if (f.Sym.IsTuLocal && !reached.Contains(f.Sym)) { unreached.Add(f.Sym); } }
        foreach (var g in Globals) { if (g.Sym.IsTuLocal && !reached.Contains(g.Sym)) { unreached.Add(g.Sym); } }
        return unreached;
    }

    /// <summary>Withdraw a registered struct / union so it is not emitted: a lazy Zig module's container
    /// found, after registering, to hold a container that could not be lowered (road-to-zig-std G3,
    /// <c>ZigLowering.FailDependentContainers</c>). A no-op for a name that is not registered.</summary>
    internal void WithdrawStructType(string name)
    {
        if (!EmittedTypes.Remove(name)) { return; }
        StructFields.Remove(name);
        StructIsUnion.Remove(name);
        PackedStructs.Remove(name);
        StructPack.Remove(name);
        StructGnu.Remove(name);
        Types.RemoveAll(t => t.Name == name);
    }

    /// <summary>Replace a registered struct / union's field list (same names, rewritten types) in both the
    /// field table and the emitted type definition, keeping its position in <see cref="Types"/>.</summary>
    internal void ReplaceStructFields(string name, List<StructField> fields)
    {
        StructFields[name] = fields;
        var i = Types.FindIndex(t => t.Name == name);
        if (i >= 0) { Types[i] = Types[i] with { Fields = fields }; }
    }

    /// <summary>Register a Zig enum under <paramref name="name"/> with the given underlying
    /// integer type and members, mapping the name to its <see cref="CType.Enum"/> (so the
    /// name resolves as a real enum type) and emitting an <see cref="EnumTypeDef"/>. Returns
    /// the <see cref="CType.Enum"/>. Idempotent on the name — a second registration of the SAME shape
    /// (tag type and members, in order) is ignored — but one that would REDEFINE it throws, exactly as
    /// <see cref="RegisterStructType"/> does: the emitted C# carries one enum per name, so the second
    /// definition's members would be silently dropped while its uses resolved against the first (a
    /// type/codegen mismatch). An imported Zig module's enums are module-qualified, so this guards the
    /// C multi-TU case and any clash qualification does not cover.</summary>
    internal CType.Enum RegisterEnumType(string name, CType underlying, List<EnumMember> members)
    {
        if (!AddEnumDef(name, underlying, members)) { return EnumTypes[name]; }
        var enumType = new CType.Enum(name, underlying);
        EnumTypes[name] = enumType;
        return enumType;
    }

    /// <summary>Add an <see cref="EnumTypeDef"/> to the emitted enum set — the one place both front-ends
    /// go through. Returns false when an IDENTICAL definition (tag type and members, in order) is already
    /// registered, and throws when a DIFFERENT one is: the emitted C# has one enum per name, so the second
    /// would be dropped while its members' uses rendered against the first — a silent wrong value when a
    /// member name is shared. (C: two translation units each defining a different <c>enum color</c>,
    /// legal C that dotcc's single emitted program cannot represent; Zig: two modules' same-named enums.)</summary>
    internal bool AddEnumDef(string name, CType underlying, List<EnumMember> members)
    {
        if (Enums.FirstOrDefault(e => e.Name == name) is { } existing)
        {
            if (!existing.Underlying.Equals(underlying) || !existing.Members.SequenceEqual(members))
            {
                throw new IrUnsupportedException(
                    $"two different enums are both named '{name}' — the emitted C# can only carry one, so the "
                    + "second definition would be silently dropped (C: two translation units defining a different "
                    + $"`enum {name}`)");
            }
            return false;
        }
        Enums.Add(new EnumTypeDef(name, underlying, members));
        return true;
    }

    /// <summary>The full declared field list of the registered struct/union
    /// <paramref name="name"/> (in declaration order), or <c>null</c> when no aggregate is
    /// registered under that name. Lets the Zig frontend enumerate a struct's fields to
    /// materialize defaults for any omitted from a <c>.{…}</c> literal.</summary>
    internal IReadOnlyList<StructField>? StructFieldsOf(string name) =>
        StructFields.TryGetValue(name, out var fields) ? fields : null;

    /// <summary>The declared type of <paramref name="field"/> on the struct/union that
    /// <paramref name="structType"/> names (pointer levels peeled, mirroring
    /// <see cref="MemberType"/>), or <c>null</c> when the type isn't a registered aggregate
    /// or has no such field — so the Zig frontend can raise a precise diagnostic rather than
    /// silently defaulting to <see cref="CType.Int"/> as the C member access does.</summary>
    internal CType? StructFieldType(CType structType, string field)
    {
        var t = structType.Unqualified;
        while (t is CType.Pointer p) { t = p.Pointee.Unqualified; }
        if (t is CType.Named n && StructFields.TryGetValue(n.Name, out var fields))
        {
            foreach (var f in fields) { if (f.Name == field) { return f.Type; } }
        }
        return null;
    }

    /// <summary>The canonical struct/union name an expression's type names (pointer
    /// levels peeled), or null if it isn't an aggregate.</summary>
    internal static string? StructCanonical(CType t)
    {
        while (t is CType.Pointer p) { t = p.Pointee; }
        return (t.Unqualified as CType.Named)?.Name;
    }
}
