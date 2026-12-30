#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary>
/// The six outputs <see cref="DotCC.Compiler.BuildShell"/> /
/// <c>SerializeFragment</c> consume — produced by the IR backend in the exact
/// shape the shell expects, so the shell is reused verbatim. <see cref="Records"/>
/// holds the same types, globals and functions one definition at a time, for an
/// object file's linker.
/// </summary>
internal sealed record CSharpBackendResult(
    IReadOnlyList<string> Functions,
    string Structs,
    string Aliases,
    string Globals,
    int MainArity,
    IReadOnlyList<DotCC.EmitHelpers.Export> Exports,
    bool MainReturnsVoid = false,
    bool MainReturnsErrUnion = false,
    bool MainErrPayloadIsVoid = false,
    IReadOnlyList<(string Name, string FnName)>? Tests = null,
    IReadOnlyList<LinkRecord>? Records = null,
    IReadOnlyList<(int Priority, string Name)>? Constructors = null);

/// <summary>What a <see cref="LinkRecord"/> defines. An <see cref="OpaqueType"/> is the
/// placeholder of a struct this unit never completes: the linker keeps it only when no
/// object defines the type. A <see cref="Storage"/> record is the part of a global's
/// definition that allocates the storage its field points at: the linker places every
/// object's storage before any object's globals, so an initializer in one object can
/// take the address of an array another object defines.</summary>
internal enum LinkRecordKind { Type, OpaqueType, Global, Function, Storage }

/// <summary>
/// One definition an object file carries to the linker: its kind, the name it is emitted
/// under, whether only its own translation unit reaches it (<see cref="Symbol.IsTuLocal"/>),
/// and its C# text.
/// </summary>
internal sealed record LinkRecord(LinkRecordKind Kind, string Name, bool TuLocal, string Text);

/// <summary>
/// Lowers the typed IR to low-level unsafe C# text. Deliberately DUMB: every
/// semantic decision (types, coercions, name resolution, control flow) was made
/// upstream by the front-ends and the IR passes, so this just prints.
/// Phase 0 covers the vertical slice; it grows alongside the builder until the
/// IR path reaches parity with the legacy emitter.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The backend's lexical projection of the neutral IR — currently the
    /// type-spelling map (<see cref="ITarget"/>, the seam a second target slots
    /// into). The statement / expression emitter in this class is still the
    /// C#-specific one.</summary>
    private readonly CSharpTarget _target = new();

    /// <summary>Project a neutral <see cref="CType"/> onto the target's type
    /// spelling — replaces the type model's old baked-in <c>CsType</c> property.</summary>
    private string Cs(CType t) => _target.RenderType(t);

    public static CSharpBackendResult Run(IrModule unit, DotCC.ConversionGate? convGate = null)
    {
        var cg = new CSharpBackend { _convGate = convGate, _module = unit };
        cg._target.Module = unit;
        // C tag namespace vs ordinary namespace: collect globals whose name an
        // emitted struct/enum type will shadow, so reads qualify (GlobalName).
        var typeNames = new HashSet<string>(unit.Types.Where(t => !t.IsRuntimeOwned).Select(t => CSharpTarget.TypeName(t.Name)), StringComparer.Ordinal);
        typeNames.UnionWith(unit.Enums.Select(e => CSharpTarget.TypeName(e.Name)));
        cg._typeShadowedGlobals = new HashSet<string>(
            unit.Globals.Select(g => g.Sym.TargetName).Where(typeNames.Contains), StringComparer.Ordinal);
        cg._laidOutTypes = new HashSet<string>(unit.Types.Select(t => t.Name).Concat(unit.Enums.Select(e => e.Name)), StringComparer.Ordinal);
        var fns = new List<string>();
        var exports = new List<DotCC.EmitHelpers.Export>();
        var mainArity = -1;
        var mainReturnsVoid = false;
        var mainReturnsErrUnion = false;
        var mainErrPayloadIsVoid = false;
        var records = new List<LinkRecord>();
        // A TU-local definition nothing reaches is left out, as a C compiler emits no code for
        // an unused static function (IrModule.UnreachedTuLocals).
        var unreached = unit.UnreachedTuLocals();

        foreach (var fn in unit.Functions)
        {
            if (unreached.Contains(fn.Sym)) { continue; }
            cg._currentFnName = fn.Sym.Name;
            var fnText = cg.Func(fn);
            fns.Add(fnText);
            records.Add(new LinkRecord(LinkRecordKind.Function, fn.Sym.TargetName, fn.Sym.IsTuLocal, fnText));

            if (fn.Sym is { Name: "main", IsTuLocal: false })
            {
                mainArity = fn.Params.Count;
                // A `void`-returning main (Zig's `pub fn main() void`, or a non-standard
                // `void main()` in C) can't be `return`ed from the int-typed entry — the
                // shell calls it for effect and returns 0 instead. An error-union main
                // (`pub fn main() !void` / `!u8`, Milestone N part 4) returns an `ErrUnion<…>`:
                // the shell maps an error to a non-zero exit (1) and success to 0 (a void
                // payload) or the payload value (an integer payload). Detect both here so the
                // entry-wiring can choose the right form.
                var mret = fn.Sym.Type is CType.Func mf ? mf.Return.Unqualified : null;
                mainReturnsVoid = mret is CType.VoidType;
                if (mret is CType.ErrorUnion meu)
                {
                    mainReturnsErrUnion = true;
                    mainErrPayloadIsVoid = meu.Payload.Unqualified is CType.VoidType;
                }
            }
            // A variadic function's `params VaArg[]` tail isn't a valid
            // [UnmanagedCallersOnly] signature, so it can't be exported, and neither can a
            // function whose signature names a type with no native form (a `va_list`).
            else if (fn.Sym.Storage != Storage.Static && !fn.Sym.IsTuLocal && !fn.Variadic
                     && fn.Sym.Type is CType.Func f
                     && cg.HasNativeForm(f.Return) && fn.Params.All(p => IsVoidParam(p.Type) || cg.HasNativeForm(p.Type)))
            {
                var ps = fn.Params.Where(p => !IsVoidParam(p.Type)).Select(p => new DotCC.EmitHelpers.ExportParam(cg.Cs(p.Type), p.TargetName)).ToList();
                exports.Add(new DotCC.EmitHelpers.Export(fn.Sym.Name, cg.Cs(f.Return), ps));
            }
        }

        // Zig `@errorName` (Milestone X, part 1): emit the flat code→name table as a helper in
        // DotCcProgram — one arm per registered `error.Foo`, returning its name as a
        // `ConstSlice<byte>` over the RVA-pinned UTF-8 bytes (`using static Libc` surfaces `L`; the
        // spliced runtime block defines `ConstSlice`). Error names are Zig identifiers (ASCII, no
        // escaping). Emitted only when the program names ≥1 error (so a `@errorName` call resolves).
        if (unit.ZigErrorCodes is { Count: > 0 } errNames)
        {
            var errorName = new StringBuilder();
            // NB: emit `static unsafe` (no access modifier): the shell adds `internal` (exe) / `public` (lib) to
            // every member declaration (Compiler.WithAccess), so a literal `internal` here would be doubled (CS1004).
            errorName.Append("    /// <summary>Zig `@errorName`: a flat error code → its name as `[]const u8`.</summary>\n");
            errorName.Append("    static unsafe ConstSlice<byte> __zigErrorName(ushort code) => code switch\n    {\n");
            foreach (var kv in errNames.OrderBy(kv => kv.Value))
            {
                var len = System.Text.Encoding.UTF8.GetByteCount(kv.Key);
                errorName.Append($"        {kv.Value} => new ConstSlice<byte>(L(\"{kv.Key}\"u8), {len}),\n");
            }
            errorName.Append("        _ => new ConstSlice<byte>(L(\"(unknown)\"u8), 9),\n    };");
            fns.Add(errorName.ToString());
            records.Add(new LinkRecord(LinkRecordKind.Function, "__zigErrorName", false, errorName.ToString()));
        }

        // File-scope variables → public static fields of DotCcGlobals (the shell
        // surfaces them by bare name via `using static DotCcGlobals;`). Static storage
        // exists before any initializer runs, and an initializer names other objects
        // only by address (C11 6.6p9), so the storage a field only points at (an
        // array's, a flexible member's block) is allocated first, in `storage`, and every
        // initializer that mentions an object runs after it, in `globals`: an address
        // constant then sees its object's storage whatever order the objects are defined
        // or linked in (parking_lot.c's `buckets[]` pointing into itself, import.c's
        // `PyImport_Inittab = _PyImport_Inittab` defined in another object).
        // The statics holding a zig program's compile-time constants (IrModule.ConstStatics) come between the two: they
        // need the storage and nothing else, and a global's initializer may call a function that reads one.
        var storage = new StringBuilder();
        var constants = new StringBuilder();
        var globals = new StringBuilder();
        var globalTexts = new (string Storage, string Init)?[unit.Globals.Count];
        for (var i = 0; i < globalTexts.Length; i++)
        {
            var g = unit.Globals[i];
            // C# has no `void` field. A zig global of that type holds nothing, and its compile-time initializer does nothing.
            if (g.Sym.Type.Unqualified is CType.VoidType) { continue; }
            if (!unreached.Contains(g.Sym) && !unit.ConstStatics.Contains(g.Sym)) { globalTexts[i] = GlobalText(g); }
        }
        // A constant static is emitted only when something emitted names it. Rendering one names the others it points at,
        // so this repeats until nothing new is reached; the output keeps list order.
        bool reachedConstant;
        do
        {
            reachedConstant = false;
            for (var i = 0; i < globalTexts.Length; i++)
            {
                var g = unit.Globals[i];
                if (globalTexts[i] is not null || !cg._namedConstStatics.Contains(g.Sym)) { continue; }
                globalTexts[i] = GlobalText(g);
                reachedConstant = true;
            }
        }
        while (reachedConstant);
        for (var i = 0; i < globalTexts.Length; i++)
        {
            if (globalTexts[i] is not var (storageText, initText)) { continue; }
            var sym = unit.Globals[i].Sym;
            storage.Append(storageText);
            if (unit.ConstStatics.Contains(sym))
            {
                constants.Append(initText);
                records.Add(new LinkRecord(LinkRecordKind.Storage, sym.TargetName, sym.IsTuLocal, storageText + initText));
                continue;
            }
            globals.Append(initText);
            if (storageText.Length > 0) { records.Add(new LinkRecord(LinkRecordKind.Storage, sym.TargetName, sym.IsTuLocal, storageText)); }
            records.Add(new LinkRecord(LinkRecordKind.Global, sym.TargetName, sym.IsTuLocal, initText));
        }

        // One global's text: the storage it points at, and its field (or property) with the initializer.
        (string Storage, string Init) GlobalText(GlobalVar g)
        {
            var storageText = new StringBuilder();
            var fieldText = new StringBuilder();
            AppendGlobal(g, storageText, fieldText);
            return (storageText.ToString(), fieldText.ToString());
        }

        void AppendGlobal(GlobalVar g, StringBuilder storage, StringBuilder globals)
        {
            // A pointer/fn-ptr global whose address is taken is stored as `nint` so
            // Unsafe.AsPointer / Volatile.* accept it (CS0306) — the init pointer
            // value is cast to nint, reads cast back. (Backend decision from the
            // abstract AddressTaken fact.)
            var nint = cg.NintStorage(g.Sym);
            var fieldType = nint ? "nint" : cg.Cs(g.Sym.Type);
            string? initText = g.Init is { } i
                ? nint ? cg.NintValue(cg.StaticInit(i, g.Sym.Type), i) : cg.StaticInit(i, g.Sym.Type)
                : null;
            // C11 `_Thread_local` / Zig `threadlocal` — thread storage duration:
            // every thread gets its own slot, zeroed by [ThreadStatic]. A non-zero
            // initial value cannot be a [ThreadStatic] field initializer (it runs on
            // the first thread only), so the slot is set on each thread's first
            // access, behind a ref-returning property named like the C variable:
            // reads, stores, `&x` (Unsafe.AsPointer(ref x)) and `x++` all go
            // through the reference unchanged.
            if (g.PerThreadInit && initText is not null)
            {
                var slot = "__tls_" + g.Sym.TargetName;
                globals.Append($"    [ThreadStatic] private static unsafe {fieldType} {slot};\n");
                globals.Append($"    [ThreadStatic] private static bool {slot}_set;\n");
                globals.Append($"    public static unsafe ref {fieldType} {g.Sym.TargetName}\n    {{\n        get\n        {{\n");
                globals.Append($"            if (!{slot}_set) {{ {slot} = {initText}; {slot}_set = true; }}\n");
                globals.Append($"            return ref {slot};\n        }}\n    }}\n");
                return;
            }
            // A static object whose initializer gives its flexible array member elements
            // (GH #246, gcc's GNU extension) needs storage past its struct: a zeroed
            // native block, never freed (static storage duration), holding the struct at
            // its start and the elements at the member's offset, behind a ref-returning
            // property named like the C variable (as a per-thread one is).
            if (g.Flexible is { } flex)
            {
                cg.FlexibleGlobal(g, flex, fieldType, initText, storage, globals);
                return;
            }
            // An array's field points at storage of its own: allocated with the other
            // storage, and filled there too unless an element mentions an object, whose
            // storage may not exist yet. That array is filled in initializer order instead.
            if (g.Init is PinnedArray pa && !g.Sym.IsThreadLocal)
            {
                string Stored(string text) => nint ? $"(nint)({text})" : text;
                if (pa.Elems is { } elems && elems.Any(MentionsObject))
                {
                    var count = elems.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    storage.Append($"    public static unsafe {fieldType} {g.Sym.TargetName} = {Stored(cg.ZeroedArrayText(pa.Element, count))};\n");
                    var at = nint ? $"({cg.Cs(g.Sym.Type)}){g.Sym.TargetName}" : g.Sym.TargetName;
                    globals.Append($"    internal static readonly unsafe bool __fill_{g.Sym.TargetName} = {cg.ArrayFillText(pa, at)};\n");
                }
                else
                {
                    storage.Append($"    public static unsafe {fieldType} {g.Sym.TargetName} = {initText};\n");
                }
                return;
            }
            // A struct or union object is built in place: its members are stored through a
            // pointer to its storage, in a helper that runs at the object's place in the
            // initialization order. An object initializer builds the whole value in a
            // temporary, one per nested aggregate, and the JIT gives every temporary of the
            // static constructor its own stack slot: CPython's `_PyRuntime` (an 838 KB
            // initializer, twice) overflowed a 64 MB stack.
            // One that is only the payload (zig's `var g: ?S = .{ … }`) has no storage of its own to store into (GH #560).
            if (g.Init is StructInit si && g.Sym.Type.Unqualified is CType.Named && !g.Sym.IsThreadLocal && !nint)
            {
                globals.Append($"    public static {UnsafeFor(g.Sym.Type)}{fieldType} {g.Sym.TargetName};\n");
                cg.InPlaceStructInit(g.Sym.TargetName, fieldType, si, globals);
                return;
            }
            if (g.Sym.IsThreadLocal) { globals.Append("    [ThreadStatic]\n"); }
            var init = initText is null ? "" : " = " + initText;
            // `unsafe` only on a field whose type or initializer needs it (`static int LIMIT = 5;` has none).
            var modifier = nint || g.Init is { } gi && !cg.IsSafeExpr(gi) ? "unsafe " : UnsafeFor(g.Sym.Type);
            globals.Append($"    public static {modifier}{fieldType} {g.Sym.TargetName}{init};\n");
        }

        // struct/union/enum type declarations → the top-level type-decls section.
        var structs = new StringBuilder();
        // A prunable aggregate (one a lazily prepared zig module registered, task #194) is emitted only when the program
        // reaches it: a function or global named it, or so did an aggregate that is emitted. Rendering an emitted
        // aggregate names its field types, so this repeats until nothing new is reached; the output keeps list order.
        var structTexts = new string?[unit.Types.Count];
        bool reachedMore;
        do
        {
            reachedMore = false;
            for (var i = 0; i < unit.Types.Count; i++)
            {
                var t = unit.Types[i];
                // A runtime-owned aggregate (`struct tm`) is the runtime's own nested type: no second one.
                if (structTexts[i] is not null
                    || t.IsRuntimeOwned
                    || unit.PrunableTypes.Contains(t.Name) && !cg._target.RenderedNamedTypes.Contains(t.Name))
                {
                    continue;
                }
                structTexts[i] = cg.StructText(t);
                reachedMore = true;
            }
        }
        while (reachedMore);
        for (var i = 0; i < structTexts.Length; i++)
        {
            if (structTexts[i] is not { } text) { continue; }
            structs.Append(text);
            records.Add(new LinkRecord(LinkRecordKind.Type, unit.Types[i].Name, false, text));
        }
        foreach (var en in unit.Enums)
        {
            var text = cg.EnumText(en);
            structs.Append(text);
            records.Add(new LinkRecord(LinkRecordKind.Type, en.Name, false, text));
        }
        // A tag the program declares but never completes (CPython's `typedef struct
        // PyCriticalSection PyCriticalSection;` in a build that leaves out its body) is only
        // pointed at: an empty struct gives the pointers a type.
        var definedTypes = new HashSet<string>(unit.Types.Select(t => t.Name).Concat(unit.Enums.Select(e => e.Name)), StringComparer.Ordinal);
        foreach (var tag in unit.DeclaredTags.Where(t => !definedTypes.Contains(t) && !unit.RuntimeTags.Contains(t)).Order(StringComparer.Ordinal))
        {
            var text = $"struct {CSharpTarget.TypeName(tag)}\n{{\n}}\n\n";
            structs.Append(text);
            records.Add(new LinkRecord(LinkRecordKind.OpaqueType, tag, false, text));
        }
        // The zig optional-array value types (task #151), last: every type above has rendered by now.
        var optionalArrays = cg._target.OptionalArrayTypesText();
        structs.Append(optionalArrays);
        if (optionalArrays.Length > 0) { records.Add(new LinkRecord(LinkRecordKind.Type, "__zigOptionalArrays", false, optionalArrays)); }
        // The array value types standing for an array element as a type argument (GH #481), likewise.
        var arrayValues = cg._target.ArrayValueTypesText();
        structs.Append(arrayValues);
        if (arrayValues.Length > 0) { records.Add(new LinkRecord(LinkRecordKind.Type, "__zigArrayValues", false, arrayValues)); }

        // Zig test-mode manifest (empty for a normal build): each test's display name paired with the
        // emitted method name (TargetName — the same spelling `Func` above prints at line ~411), so the
        // shell's test runner can call each `__zigtest_N()` by bare name.
        var tests = unit.Tests.Count > 0
            ? unit.Tests.Select(t => (t.Name, t.Sym.TargetName)).ToList()
            : null;

        // The [[gnu::constructor]] functions, which the program's entry calls before main.
        var ctors = unit.Constructors.Select(s => (s.ConstructorPriority ?? Ir.IrModule.DefaultConstructorPriority, s.TargetName)).ToList();
        return new CSharpBackendResult(fns, structs.ToString(), Aliases: "", storage.ToString() + constants + globals, mainArity, exports, mainReturnsVoid, mainReturnsErrUnion, mainErrPayloadIsVoid, tests, records, ctors);
    }

    // ---- type declarations -----------------------------------------------

    /// <summary>Render a struct/union type. A union uses
    /// <c>[StructLayout(LayoutKind.Explicit)]</c> with every field at
    /// <c>[FieldOffset(0)]</c> (C overlays all members at the same address).</summary>
    private string StructText(StructTypeDef t)
    {
        if (_module?.IsPackedStruct(t.Name) is true) { return PackedStructText(t); }
        var wrappers = new StringBuilder();   // [InlineArray] wrapper types for non-primitive array members
        var sb = new StringBuilder();
        // A flexible or zero-length array member has no storage (it is left out below), but
        // C sizes the struct as if it were there with no elements: aligned to its element,
        // with trailing padding to that alignment (C11 6.7.2.1p18). The layout model has
        // that size; `Size =` gives the C# struct the same one (never smaller than the
        // fields it keeps).
        var size = SizedPastItsFields(t)
            && _module?.SizeOfConst(new CType.Named(t.Name)) is long n and > 0
            ? $", Size = {n}" : "";
        var plan = GnuPlan(t.Name);
        // The offsets an explicit struct gives its fields and, in order, its bit-field units.
        var places = plan is { Explicit: true } && !t.IsUnion ? _module?.FieldPlaces(t.Name) : null;
        var unitOffsets = places?.Where(p => p.Field.BitWidth > 0 && p.BitOffset == 0).Select(p => p.Offset).ToList();
        if (plan is not null)
        {
            sb.Append(PlanAttribute(plan));
        }
        else if (t.Pack > 0)
        {
            // C's `#pragma pack(N)`: no member aligned beyond N, nor the aggregate. The
            // layout model sizes it the same way, and `Size =` pins that size (a union's
            // explicit layout would otherwise round it up to its widest member's alignment).
            var packedSize = _module?.SizeOfConst(new CType.Named(t.Name)) is long ps and > 0 ? $", Size = {ps}" : "";
            sb.Append("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.")
              .Append(t.IsUnion ? "Explicit" : "Sequential").Append($", Pack = {t.Pack}{packedSize})]\n");
        }
        else if (t.IsUnion)
        {
            sb.Append("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]\n");
        }
        else if (t.Layout == AggregateLayout.Sequential || size.Length > 0)
        {
            // Zig `extern struct` — pin guaranteed C-ABI sequential layout.
            sb.Append($"[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential{size})]\n");
        }
        var tn = CSharpTarget.TypeName(t.Name);
        sb.Append("struct ").Append(tn).Append("\n{\n");
        var bitUnitCounter = 0;
        // A planned struct needs no padding fields: its plan already puts every field at the model's offset.
        var padding = plan is null ? PaddedPlaces(t) : null;
        var end = 0;   // the offset C# gives the end of the fields emitted so far, kept for the padding
        var pads = 0;
        for (var fi = 0; fi < t.Fields.Count; )
        {
            var f = t.Fields[fi];
            // A run of consecutive bit-fields packs into MSVC-style storage units —
            // one shared backing field per unit (so sizeof + member offsets match C)
            // plus a masked/sign-extended accessor per named member (value semantics:
            // overflow wraps, signed fields sign-extend on read). Consume the whole
            // run at once so adjacent same-size fields share a unit.
            if (f.IsBitField)
            {
                var run = new List<StructField>();
                var fj = fi;
                var between = new List<StructField>();
                for (; fj < t.Fields.Count; fj++)
                {
                    var next = t.Fields[fj];
                    if (next.IsBitField) { run.Add(next); }
                    else if (_module?.LeavesBitUnitOpen(next) is true) { between.Add(next); }
                    else { break; }
                }
                sb.Append(PackBitFieldRun(run, t.IsUnion, ref bitUnitCounter, unitOffsets));
                foreach (var zero in between) { AppendZeroSizeField(sb, t.Name, zero); }
                fi = fj;
                continue;
            }
            // A field of size zero has no storage (IrModule.IsZeroSize, GH #483): zig's `void` (std.sort's
            // `sub_ctx: @TypeOf(context)` for a `{}` context), an empty struct, and a flexible or zero-length array member
            // (C's `T d[]` / GNU `T d[0]`; task #197, GH #246). It is left out, as C# has no void field (CS0670), no
            // zero-length fixed buffer or InlineArray (CS1665), and gives an empty struct one byte. An access computes its
            // address from the layout model's offset (the Member case). An initializer with an effect still runs: a
            // setter that stores nothing takes it (StructInitText).
            if (IsZeroSize(f.Type))
            {
                AppendZeroSizeField(sb, t.Name, f);
                fi++;
                continue;
            }
            if (padding is not null && padding.TryGetValue(f.Name, out var place))
            {
                var aligned = AlignUp(end, _module?.AlignOfConst(f.Type) ?? 1);
                if (place.Offset > aligned)
                {
                    sb.Append("    private unsafe fixed byte __pad").Append(pads++).Append('[').Append(place.Offset - end).Append("];\n");
                }
                end = place.Offset + (int)(_module?.SizeOfConst(f.Type) ?? 0);
            }
            if (t.IsUnion) { sb.Append("    [System.Runtime.InteropServices.FieldOffset(0)]\n"); }
            else if (places is not null)
            {
                var offset = places.First(p => p.Field.Name == f.Name && !p.Field.IsBitField).Offset;
                sb.Append($"    [System.Runtime.InteropServices.FieldOffset({offset})]\n");
            }
            // An array member is C-inline storage, not a pointer field. A primitive
            // element lowers to a C# `fixed` buffer (inline, indexable, decays to a
            // pointer with no bounds check — both for free, matching C). A
            // non-primitive element (struct / pointer) can't be a `fixed` buffer, so
            // it gets a generated [InlineArray] wrapper; access routes through the
            // element pointer (see the Member case) to restore over-indexing + decay.
            if (f.Type.Unqualified is CType.Array arr)
            {
                var flat = arr.FlatElement;
                var count = FlatCount(arr);
                var fid = DotCC.EmitHelpers.Id(f.Name);
                if (IsFixedBufferType(Cs(flat)))
                {
                    sb.Append("    public unsafe fixed ").Append(Cs(flat)).Append(' ').Append(fid).Append('[').Append(count).Append("];\n");
                }
                else
                {
                    var wrap = $"__IA_{t.Name}_{f.Name}";
                    wrappers.Append("[System.Runtime.CompilerServices.InlineArray(").Append(count).Append(")]\nstruct ")
                        .Append(wrap).Append("\n{\n    public ").Append(UnsafeFor(flat)).Append(Cs(flat)).Append(" _e;\n}\n\n");
                    sb.Append("    public ").Append(wrap).Append(' ').Append(fid).Append(";\n");
                }
                fi++;
                continue;
            }
            sb.Append("    public ").Append(UnsafeFor(f.Type)).Append(Cs(f.Type)).Append(' ').Append(DotCC.EmitHelpers.Id(f.Name)).Append(";\n");
            fi++;
        }
        if (_arrayInitTypes.Contains(t.Name) || _module is { IsObject: true }) { sb.Append(ArrayMemberInitHelper(t)); }
        sb.Append("}\n\n");
        return wrappers.Append(sb).ToString();
    }

    /// <summary>A field of size zero of struct <paramref name="structName"/>: left out, but for a setter that stores
    /// nothing where an initializer names it (or another object may).</summary>
    private void AppendZeroSizeField(StringBuilder sb, string structName, StructField f)
    {
        if (_zeroInitFields.Contains((structName, f.Name))
            || f.Type.Unqualified is not CType.VoidType && _module is { IsObject: true })
        {
            var holder = f.Type.Unqualified is CType.Array or CType.VoidType ? IrModule.UnitName : Cs(f.Type);
            sb.Append("    public ").Append(holder).Append(' ').Append(DotCC.EmitHelpers.Id(f.Name)).Append(" { set { } }\n");
        }
    }

    /// <summary>Whether <paramref name="f"/> is a left-out field that the struct's size still has to account for: a
    /// flexible or zero-length array member, or any other field of size zero whose type is aligned (GH #483).</summary>
    private bool LeavesASize(StructField f) => f.Type.Unqualified is CType.Array za && FlatCount(za) == 0
        || f.Type.Unqualified is not CType.VoidType && IsZeroSize(f.Type) && _module?.AlignOfConst(f.Type) > 1;

    /// <summary>Whether <paramref name="t"/> is a struct with a left-out field that can make it larger than the fields it keeps,
    /// and so is emitted with the model's size.</summary>
    private bool SizedPastItsFields(StructTypeDef t) => !t.IsUnion && t.Fields.Any(LeavesASize);

    /// <summary>The layout model's places of the fields of <paramref name="t"/>, for a struct in which a left-out field
    /// aligns what follows it (<c>struct { char b; long z[0]; char c; }</c> has <c>c</c> at 8), so that the emitted struct
    /// pads to them; null where none does, a union, or a struct with bit-fields (which stays as it was).</summary>
    private Dictionary<string, IrModule.FieldPlace>? PaddedPlaces(StructTypeDef t)
    {
        if (t.IsUnion || t.Fields.Any(f => f.IsBitField)
            || !t.Fields.Any(f => IsZeroSize(f.Type) && _module?.AlignOfConst(f.Type) > 1)
            || _module?.FieldPlaces(t.Name) is not { } places)
        {
            return null;
        }
        return places.ToDictionary(p => p.Field.Name, StringComparer.Ordinal);
    }

    private static int AlignUp(int value, int align) => align <= 1 ? value : (value + align - 1) / align * align;

    private bool IsZeroSize(CType t) => _module is { } m ? m.IsZeroSize(t) : t.Unqualified is CType.VoidType;

    /// <summary>The (struct, field) pairs of size zero that some initializer gave a value with an effect, which therefore
    /// need a setter that stores nothing. Filled while rendering code, before the type declarations.</summary>
    private readonly HashSet<(string Struct, string Field)> _zeroInitFields = new();

    /// <summary>The name of the synthesized helper that initializes a struct's
    /// array members (see <see cref="ArrayMemberInitHelper"/>). Double-underscore:
    /// reserved in C, so no user member can collide.</summary>
    private const string ArrayInitHelper = "__dotcc_init";

    /// <summary>The struct types some aggregate initializer gave array-member contents
    /// (the ones that get an init helper). Filled while rendering code (functions and
    /// globals render before the type declarations), so a struct nobody initializes
    /// that way carries no helper. An object's structs all carry theirs: a type is the
    /// same in every object that defines it, whatever each one's code uses.</summary>
    private readonly HashSet<string> _arrayInitTypes = new(StringComparer.Ordinal);

    /// <summary>For a struct/union with array members, a static helper that copies
    /// each array member's leading elements from a <c>ReadOnlySpan</c> into a copy of
    /// the object-initialized value and returns it. An array member is inline storage
    /// (a <c>fixed</c> buffer or an <c>[InlineArray]</c>), which a C# object initializer
    /// can't assign, so an aggregate initializer that gives one contents renders as
    /// <c>S.__dotcc_init(new S { … }, a: [1, 2])</c>, still an expression, so it works
    /// in every initializer position (locals, static fields, nested aggregates, array
    /// elements). An omitted span is empty: the member keeps its zero fill. A pointer or
    /// function-pointer element travels as <c>nint</c> (a pointer can't be a span's type
    /// argument).</summary>
    private string ArrayMemberInitHelper(StructTypeDef t)
    {
        var arrays = t.Fields.Where(f => !f.IsBitField && f.Type.Unqualified is CType.Array && !IsZeroSize(f.Type)).ToList();
        if (arrays.Count == 0) { return ""; }
        var ps = new List<string>();
        var body = new StringBuilder();
        foreach (var f in arrays)
        {
            var arr = (CType.Array)f.Type.Unqualified;
            var elemCs = Cs(arr.FlatElement);
            var fid = DotCC.EmitHelpers.Id(f.Name);
            var viaNint = IsPointerType(arr.FlatElement);
            ps.Add($"System.ReadOnlySpan<{(viaNint ? "nint" : elemCs)}> {fid} = default");
            var src = viaNint ? $"({elemCs}){fid}[__i]" : $"{fid}[__i]";
            // A fixed buffer indexes directly; an [InlineArray] writes through its element
            // pointer (the same decay the Member access uses).
            var dst = IsFixedBufferType(elemCs) ? $"__v.{fid}[__i]" : $"(({elemCs}*)&__v.{fid})[__i]";
            body.Append($"        for (var __i = 0; __i < {fid}.Length; __i++) {{ {dst} = {src}; }}\n");
        }
        return $"\n    public static unsafe {CSharpTarget.TypeName(t.Name)} {ArrayInitHelper}({CSharpTarget.TypeName(t.Name)} __v, {string.Join(", ", ps)})\n    {{\n{body}        return __v;\n    }}\n";
    }

    /// <summary>Render a C enum as a real C# <c>enum Name : underlying { … }</c>.
    /// The explicit <c>: underlying</c> matches C's int default (or a C23 fixed
    /// base); each enumerator carries its (auto-incremented or explicit) value.</summary>
    private string EnumText(EnumTypeDef e)
    {
        var sb = new StringBuilder();
        sb.Append("enum ").Append(CSharpTarget.TypeName(e.Name)).Append(" : ").Append(Cs(e.Underlying)).Append("\n{\n");
        // A 64-bit UNSIGNED enum carries its members' bit patterns in the `long` value, so a member
        // above long.MaxValue (Zig `enum(u64)`'s maxInt) prints as the unsigned value it is.
        var unsigned64 = e.Underlying.Unqualified is CType.Prim { Integer: true, Signed: false, Bytes: 8 };
        foreach (var m in e.Members)
        {
            sb.Append("    ").Append(DotCC.EmitHelpers.Id(m.Name)).Append(" = ")
              .Append(unsigned64
                  ? unchecked((ulong)m.Value).ToString(System.Globalization.CultureInfo.InvariantCulture)
                  : m.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(",\n");
        }
        sb.Append("}\n\n");
        return sb.ToString();
    }

    /// <summary>In C an enum IS an integer type — it participates in arithmetic,
    /// bitwise, shift, relational, condition and switch contexts as its underlying
    /// integer. C# allows only a few enum operators, so decay an enum-typed operand
    /// to <see cref="CType.Enum.Underlying"/> before it reaches such a context (a
    /// <c>(int)EnumName.Member</c> cast). Recasting at enum-typed SINKS is the
    /// inverse, handled by <see cref="TryCoerceCast"/>. A non-enum operand passes
    /// through unchanged.</summary>
    private static CExpr DecayEnum(CExpr e) =>
        e.Type.Unqualified is CType.Enum en
            ? new Cast(en.Underlying, e) { Type = en.Underlying, Pos = e.Pos }
            : e;

    /// <summary>The controlling expression of a <c>switch</c>, promoted as C does (C11 6.8.4.2p5): an enum is its underlying
    /// integer, and a truth value an <c>int</c>. The <c>CBool</c> that carries one has no constants that C# could match.</summary>
    private static CExpr SwitchSubject(CExpr e) => e.Type.Unqualified is CType.Prim { Name: "_Bool" } || CBoolRendered(e)
        ? new CondExpr(e, new LitInt("1", 1) { Type = CType.Int }, new LitInt("0", 0) { Type = CType.Int }) { Type = CType.Int }
        : DecayEnum(e);

    /// <summary>Whether a value that C types an <c>int</c> is rendered as a <c>CBool</c>: a comparison, an <c>&amp;&amp;</c> or an
    /// <c>||</c>.</summary>
    private static bool CBoolRendered(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }   // parens don't change the rendered type
        return e is Binary { Op: BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge or BinOp.LogAnd or BinOp.LogOr };
    }

    /// <summary>A <c>_Bool</c> as a number that C counts with: an operand, or what is cast to one. C# converts a <c>CBool</c> by
    /// itself, but not its own <c>bool</c>. That is what a literal is, which stands for a number, and what the flag of an optional
    /// or an error union, some runtime helpers and a choice may be, which go through a <c>CBool</c>.</summary>
    private static CExpr DecayBool(CExpr e) => e switch
    {
        Paren p => DecayBool(p.Inner) is var inner && ReferenceEquals(inner, p.Inner) ? p : inner,
        ComptimeFold { Resolved: { } known } => DecayBool(known),
        LitBool literal => new LitInt(literal.Value ? "1" : "0", literal.Value ? 1 : 0) { Type = CType.Int, Pos = e.Pos },
        ZigMemCall or ResizeCall or CondExpr or SwitchExpr or Member { Field: "HasValue" or "IsErr", Base.Type.Unqualified: CType.Optional or CType.ErrorUnion }
            when e.Type.Unqualified is CType.Prim { Name: "_Bool" } => new Cast(CType.Bool, e) { Type = CType.Bool, Pos = e.Pos },
        _ => e,
    };

    /// <summary>A binary operator over the numbers that its truth values (<see cref="DecayBool"/>) and its enum operands
    /// (<see cref="DecayEnum"/>) are. A zig optional enum is none, and C# compares it with the enum itself.</summary>
    private static Binary DecayOperands(Binary b)
    {
        var (left, right) = (DecayBool(b.Left), DecayBool(b.Right));
        return left.Type.Unqualified is CType.Optional || right.Type.Unqualified is CType.Optional
            ? b with { Left = left, Right = right }
            : b with { Left = DecayEnum(left), Right = DecayEnum(right) };
    }

    /// <summary>Pack a maximal run of consecutive bit-fields into MSVC-style storage
    /// units and emit them. A unit is a single private backing field of the declared
    /// integer type's size (so <c>sizeof</c> + member offsets match C's layout);
    /// consecutive bit-fields of the SAME size share a unit, LSB-first, until it
    /// fills (then a new unit starts), and a differing size or a zero-width member
    /// (<c>int : 0;</c>) forces a fresh unit. Each NAMED member gets a masked /
    /// sign-extended accessor property over its unit's backing field — value
    /// semantics (modular store, signed sign-extension on read). Anonymous members
    /// reserve bits but get no accessor. A union puts every unit at
    /// <c>[FieldOffset(0)]</c> (all members overlay).</summary>
    private string PackBitFieldRun(IReadOnlyList<StructField> run, bool isUnion, ref int unitCounter,
        IReadOnlyList<int>? unitOffsets)
    {
        var units = new List<(int Bytes, List<(StructField F, int Off)> Members)>();
        int curBytes = -1; List<(StructField, int)>? curMembers = null; var used = 0;
        void Close()
        {
            if (curMembers is not null) { units.Add((curBytes, curMembers)); }
            curMembers = null; curBytes = -1; used = 0;
        }
        foreach (var f in run)
        {
            var bytes = BitUnitBytes(f.Type);
            var w = f.BitWidth!.Value;
            if (w == 0) { Close(); continue; }       // zero-width → storage-unit boundary
            // One with an alignment of its own starts its unit there, as the layout model places it.
            if (curMembers is null || curBytes != bytes || used + w > bytes * 8 || f.Align > 0)
            {
                Close();
                curMembers = new List<(StructField, int)>();
                curBytes = bytes;
            }
            curMembers.Add((f, used));
            used += w;
            if (isUnion) { Close(); }   // every member of a union starts at bit 0
        }
        Close();

        var sb = new StringBuilder();
        foreach (var (bytes, members) in units)
        {
            var unit = unitCounter++;
            var id = "__bf" + unit;
            var (ut, _) = BitStorage(bytes);
            if (isUnion) { sb.Append("    [System.Runtime.InteropServices.FieldOffset(0)]\n"); }
            else if (unitOffsets is not null) { sb.Append($"    [System.Runtime.InteropServices.FieldOffset({unitOffsets[unit]})]\n"); }
            sb.Append("    private ").Append(ut).Append(' ').Append(id).Append(";\n");
            foreach (var (f, off) in members)
            {
                if (f.Name.Length == 0) { continue; }   // anonymous padding — no accessor
                sb.Append(BitFieldAccessor(f, id, bytes, off));
            }
        }
        return sb.ToString();
    }

    /// <summary>The storage-unit size (bytes) for a bit-field — its declared integer
    /// type's size (MSVC allocates a unit sized to the type); an enum bit-field uses
    /// its underlying size. Falls back to 4 for an unexpected size.</summary>
    private static int BitUnitBytes(CType t)
    {
        var b = t.SizeOf;
        return b is 1 or 2 or 4 or 8 ? b : 4;
    }

    /// <summary>The unsigned C# storage type (and its bit width) for a bit-field unit
    /// of the given byte size. Unsigned storage keeps the write-masking sign-clean;
    /// each member's accessor re-applies its own signedness on read.</summary>
    private static (string Cs, int Bits) BitStorage(int bytes) => bytes switch
    {
        1 => ("byte", 8),
        2 => ("ushort", 16),
        8 => ("ulong", 64),
        _ => ("uint", 32),
    };

    /// <summary>Whether a bit-field's declared type is signed (drives sign-extension
    /// on read). An enum bit-field follows its underlying type.</summary>
    private static bool IsSignedBitField(CType t) => t.Unqualified switch
    {
        CType.Prim p => p.Signed,
        CType.Enum e => IsSignedBitField(e.Underlying),
        _ => false,
    };

    /// <summary>Emit a masked / sign-extended accessor property for one named
    /// bit-field member living at bit <paramref name="off"/> of unit
    /// <paramref name="unit"/> (an unsigned backing field of <paramref name="unitBytes"/>
    /// bytes). The getter extracts the field's bits and (signed) sign-extends through
    /// a same-width-or-wider math type; the setter clears the field's bit window and
    /// ORs in the value truncated to the field width — exactly C's value semantics.</summary>
    private string BitFieldAccessor(StructField f, string unit, int unitBytes, int off)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var bt = Cs(f.Type);                          // declared type spelling ("int" / "uint" / …)
        var fid = DotCC.EmitHelpers.Id(f.Name);
        var (ut, ub) = BitStorage(unitBytes);         // unsigned backing type + its bit width
        var w = f.BitWidth!.Value;
        var mw = ub <= 32 ? 32 : 64;                  // shift math is done in int/long (C# promotes < int)
        var mtU = mw == 32 ? "uint" : "ulong";
        var unitAll = ub >= 64 ? ulong.MaxValue : (1UL << ub) - 1;
        var mask = w >= 64 ? ulong.MaxValue : (1UL << w) - 1;
        var clear = unitAll & ~((mask << off) & unitAll);
        var maskLit = mask.ToString(inv) + (mw == 32 ? "u" : "UL");
        var clearLit = LitForUnit(clear, unitBytes);
        var get = BitFieldValue(f, w, $"{unit} >> {off}");
        var set = $"{unit} = ({ut})(({unit} & {clearLit}) | (({ut})((({mtU})value & {maskLit}) << {off})));";
        return $"    public {bt} {fid} {{ get => {get}; set => {set} }}\n";
    }

    /// <summary>The value the bit-field <paramref name="f"/>, <paramref name="width"/> bits wide, holds when its bits are the
    /// low ones of the integer expression <paramref name="bits"/>, in the field's declared type: masked to the width and,
    /// for a signed field, sign-extended from its top bit.</summary>
    private string BitFieldValue(StructField f, int width, string bits)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var type = Cs(f.Type);
        var wide = BitUnitBytes(f.Type) == 8;         // the math is done in int or long, as in BitFieldAccessor
        var mask = width >= 64 ? ulong.MaxValue : (1UL << width) - 1;
        var low = $"(({(wide ? "ulong" : "uint")})({bits}) & {mask.ToString(inv)}{(wide ? "UL" : "u")})";
        if (!IsSignedBitField(f.Type)) { return $"({type})({low})"; }
        var shift = (wide ? 64 : 32) - width;
        return $"({type})((({(wide ? "long" : "int")}){low} << {shift}) >> {shift})";   // arithmetic shift sign-extends
    }

    /// <summary>The bit-field that <paramref name="e"/> stores into when its C# value is not the field's: an assignment, or a
    /// prefix <c>++</c> / <c>--</c>. C# gives such an expression the value handed to the accessor, before the setter cuts
    /// it to the field's width, where C gives the value the field then holds (C11 6.5.16p3). Null for any other expression,
    /// and for a field that cuts nothing: one as wide as its type, or a <c>_Bool</c>, which is 0 or 1 already.</summary>
    private (StructField Field, int Width)? CutByStore(CExpr e)
    {
        var target = e switch
        {
            Assign a => a.Target,
            Unary { Op: UnOp.PreInc or UnOp.PreDec } u => u.Operand,
            _ => null,
        };
        while (target is Paren p) { target = p.Inner; }
        return target is Member m && _module?.FieldOf(m) is { BitWidth: { } width } f
            && width < f.Type.SizeOf * 8 && f.Type.Unqualified is not CType.Prim { Name: "_Bool" }
                ? (f, width) : null;
    }

    /// <summary>Format an unsigned bit-mask literal in the right C# form for a unit's
    /// storage type — 1/2-byte units take a bare (in-range, positive) <c>int</c>
    /// literal, 4-byte a <c>u</c> suffix, 8-byte a <c>UL</c> suffix.</summary>
    private static string LitForUnit(ulong v, int bytes)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return bytes switch
        {
            1 or 2 => v.ToString(inv),
            4 => v.ToString(inv) + "u",
            _ => v.ToString(inv) + "UL",
        };
    }

    /// <summary>C# permits a <c>fixed</c> buffer only of these primitive element
    /// types — every other array member must go through an <c>[InlineArray]</c>
    /// wrapper instead.</summary>
    internal static bool IsFixedBufferType(string cs) => cs is
        "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint"
        or "long" or "ulong" or "char" or "float" or "double";

    // ---- functions -------------------------------------------------------

    private string Func(FuncDef fn)
    {
        var retTy = fn.Sym.Type is CType.Func f ? f.Return : CType.Int;
        _currentRet = retTy;
        // A zig `void` parameter (`context: void`, std.sort's) is zero-sized with no runtime value, and C#
        // has no void parameter: it is erased here, from every call's arguments (CallText, IndirectCall)
        // and from delegate* types (CSharpTarget), consistently, so arity still lines up.
        var ps = string.Join(", ", fn.Params.Where(p => !IsVoidParam(p.Type)).Select(p => $"{Cs(p.Type)} {p.TargetName}"));
        // A variadic C function gets a trailing `params VaArg[] _va`; C# converts
        // each variadic actual to a VaArg at the call site (carries pointers too).
        if (fn.Variadic) { ps = ps.Length == 0 ? "params VaArg[] _va" : ps + ", params VaArg[] _va"; }
        var sb = new StringBuilder();
        // C23 `[[deprecated]]` / `[[deprecated("msg")]]` → [Obsolete]: the .NET
        // build of the emitted program warns at managed call sites, mirroring the
        // C compiler's deprecation warning (C's is a warning, so no error:true).
        if (fn.Sym.Deprecated is { } dep)
        {
            sb.Append(dep.Length == 0 ? "[System.Obsolete]\n" : $"[System.Obsolete({CsQuote(dep)})]\n");
        }
        // `_Noreturn` (C11) / `noreturn` / `[[noreturn]]` (C23) → [DoesNotReturn] —
        // a real flow-analysis hint (C#'s nullable analysis honors it), the faithful
        // lowering of "control never comes back". Fully qualified: the emitted
        // program has no `using System.Diagnostics.CodeAnalysis`.
        if (fn.Sym.IsNoReturn) { sb.Append("[System.Diagnostics.CodeAnalysis.DoesNotReturn]\n"); }
        // `inline` (C99) → [MethodImpl(AggressiveInlining)] — a real JIT hint, the
        // faithful lowering of C's "please inline this". Short spelling: the shell's
        // usings include System.Runtime.CompilerServices.
        if (fn.Sym.IsInline) { sb.Append("[MethodImpl(MethodImplOptions.AggressiveInlining)]\n"); }
        if (fn.IsUnmanagedCdecl)
        {
            sb.Append("[System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]\n");
        }
        // `unsafe` only where the function needs it (NeedsUnsafe): a function over plain values is safe C#.
        sb.Append(NeedsUnsafe(fn) ? "static unsafe " : "static ").Append($"{Cs(retTy)} {fn.Sym.TargetName}({ps})\n");
        _callStorage = new StringBuilder();
        _callArrays = 0;
        var bodyStart = sb.Length;
        // C lets a goto jump INTO a nested block; C# scopes labels to their
        // block. Hoist labeled tails until every goto is legal (no-op for the
        // overwhelming majority of functions — see GotoScopeNormalizer).
        var body = GotoScopeNormalizer.Normalize(fn.Body);
        _perCall = JumpsBack(body);
        // A Zig `!T` function (error-union return) wraps its body so a propagated
        // `try` (ZigErrorReturn) converts back to an `Err` return — the exception-based
        // early-return-out-of-an-expression, modeled on the setjmp lowering. A `!void`
        // body that falls off the end is a Zig success, so it returns Ok(default).
        if (retTy is CType.ErrorUnion eu)
        {
            var union = _target.ErrorUnionName(eu.Payload);
            sb.Append("{\n");
            sb.Append(Pad(1)).Append("try\n");
            Stmt(sb, body, 1);
            sb.Append(Pad(1)).Append($"catch (ZigErrorReturn __e) {{ return {union}.Err(__e.Code); }}\n");
            if (eu.Payload is CType.VoidType && !Terminates(body))
            {
                sb.Append(Pad(1)).Append($"return {union}.Ok(default);\n");
            }
            sb.Append("}\n");
            return WithCallStorage(sb, bodyStart);
        }
        // C lets a non-void function fall off its end: only a caller that uses the value is
        // undefined (C11 6.9.1p12), and `main` returns 0 (5.1.2.2.3). C# requires a return on
        // every path (CS0161), so a body whose end C# may reach (CPython's `switch` returning in
        // every case, then a Py_UNREACHABLE that is a plain call) ends in `return default;`.
        if (retTy.Unqualified is not CType.VoidType && !Terminates(body))
        {
            body = body with { Stmts = [.. body.Stmts, new Return(new DefaultLit { Type = retTy })] };
        }
        Stmt(sb, body, 0);
        return WithCallStorage(sb, bodyStart);
    }

    // ---- arrays a function takes once per call ----------------------------
    // A C# `stackalloc` takes new stack every time it runs and gives none back before the function returns, where C gives
    // an array one place in the function's frame however often its declaration is reached. So an array whose declaration
    // may be reached again in the same call takes its storage at the top of the function, and the declaration stores the
    // initializer's values there. The same storage serves the places C# allows no `stackalloc` that a pointer can hold.

    /// <summary>The declarations of the storage the current function takes once per call, gathered while its body renders.
    /// Null outside a function.</summary>
    private StringBuilder? _callStorage;

    /// <summary>How many arrays <see cref="_callStorage"/> holds, which number their names.</summary>
    private int _callArrays;

    /// <summary>True while rendering code whose arrays take their storage once per call: it may run again before the function
    /// returns (a loop, a setjmp's second return, a function that jumps back), or it is a handler, where C# allows no
    /// <c>stackalloc</c> (CS0255).</summary>
    private bool _perCall;

    /// <summary>The rendered function <paramref name="sb"/> with <see cref="_callStorage"/> as the first statements of its
    /// body, whose opening brace is the line at <paramref name="bodyStart"/>.</summary>
    private string WithCallStorage(StringBuilder sb, int bodyStart)
    {
        if (_callStorage is { Length: > 0 } storage) { sb.Insert(bodyStart + "{\n".Length, storage.ToString()); }
        _callStorage = null;
        return sb.ToString();
    }

    /// <summary>Render a statement whose arrays take their storage once per call (<see cref="_perCall"/>).</summary>
    private void PerCall(Action render)
    {
        var outer = _perCall;
        _perCall = true;
        render();
        _perCall = outer;
    }

    /// <summary>Whether a <c>goto</c> in <paramref name="body"/> goes back to a label before it, so that the statements
    /// between them may run again.</summary>
    private static bool JumpsBack(CStmt body)
    {
        var passed = new HashSet<string>(StringComparer.Ordinal);
        bool Back(CStmt s)
        {
            if (s is Goto g) { return passed.Contains(g.Label); }
            if (s is Labeled l) { passed.Add(l.Name); }
            return s.SubStatements().Any(Back);
        }
        return Back(body);
    }

    /// <summary>Take storage for <paramref name="count"/> elements once per call, and return its name.</summary>
    private string CallArray(StringBuilder storage, CType element, long count)
    {
        var name = $"__arr{_callArrays++}";
        storage.Append(Pad(1)).Append($"{Cs(element)}* {name} = stackalloc {Cs(element)}[{count}];\n");
        return name;
    }

    /// <summary>The declaration of an array in <see cref="_perCall"/> code: a pointer to the function's storage for it, filled
    /// with the initializer's values each time the declaration is reached. Without an initializer the elements are what the
    /// last pass left there (C11 6.2.4p6, 6.7.9p10: indeterminate). A length only known at run time may grow from one
    /// pass to the next, so the storage does too, at least doubling so that all of it stays within a constant factor of the
    /// longest array.</summary>
    private void PerCallArrayDecl(StringBuilder sb, StringBuilder storage, ArrayDecl a, string pad)
    {
        var elem = Cs(a.Element);
        string value;
        if (a.CountExpr is not { } countExpr) { throw new IrUnsupportedException($"the array '{a.Sym.Name}' has no size"); }
        if (FoldConst(countExpr, out var count))
        {
            value = a.Inits is { } inits ? FilledArray(storage, a.Element, count, inits).Text : CallArray(storage, a.Element, count);
        }
        else
        {
            value = $"__arr{_callArrays++}";
            storage.Append(Pad(1)).Append($"{elem}* {value} = null;\n").Append(Pad(1)).Append($"int {value}_room = 0;\n");
            sb.Append(pad).Append($"int {value}_n = {Coerced(countExpr, CType.Int)};\n");
            sb.Append(pad).Append($"if ({value}_n > {value}_room)\n").Append(pad).Append("{\n");
            sb.Append(pad).Append($"    {value}_room = System.Math.Max({value}_n, 2 * {value}_room);\n");
            sb.Append(pad).Append($"    {elem}* {value}_new = stackalloc {elem}[{value}_room];\n");
            sb.Append(pad).Append($"    {value} = {value}_new;\n");
            sb.Append(pad).Append("}\n");
        }
        sb.Append(pad).Append($"{elem}* {a.Sym.TargetName} = {value};\n");
    }

    /// <summary>An array of <paramref name="count"/> elements, <paramref name="elems"/> and then zeros, in storage the function
    /// takes once per call, as an expression that fills it and is a pointer to it: valid wherever a value is, a loop's
    /// condition and one arm of a conditional included.</summary>
    private (string Text, int Prec) FilledArray(StringBuilder storage, CType element, long count, IReadOnlyList<CExpr> elems)
    {
        var fill = FillArray(CallArray(storage, element, count), element, count, elems);
        return IsPointerType(element) ? ($"({Cs(element)}*){fill}", PUnary) : (fill, PPostfix);
    }

    /// <summary>The call that stores <paramref name="elems"/> and then zeros into the <paramref name="count"/> elements at
    /// <paramref name="array"/>. The zeros at the end (C fills up a short initializer with them) are not passed one by one:
    /// the runtime clears what it is not given. A pointer cannot be a C# type argument, so pointers are stored as the
    /// <c>nint</c>s they are.</summary>
    private string FillArray(string array, CType element, long count, IReadOnlyList<CExpr> elems)
    {
        static bool IsZero(CExpr e) => e is DefaultLit || IsNullPtr(e) || (TryConstInt(e, out var v) && v == 0);
        var given = elems.Count;
        while (given > 0 && IsZero(elems[given - 1])) { given--; }
        var elem = Cs(element);
        if (IsPointerType(element))
        {
            var pointers = elems.Take(given).Select(e => IsZero(e) ? "0" : $"(nint)({elem})({Coerced(e, element)})");
            return $"Libc.FillArray<nint>((nint*){array}, {count}, [{string.Join(", ", pointers)}])";
        }
        return $"Libc.FillArray<{elem}>({array}, {count}, [{string.Join(", ", elems.Take(given).Select(e => Coerced(e, element)))}])";
    }

    /// <summary>Render decoded text as a C# string literal — for an attribute
    /// argument like <c>[Obsolete("…")]</c>. Escapes the characters a decoded C
    /// string message can carry that C# literals treat specially (the message was
    /// already unescaped from its C spelling, so this is a plain re-quote).</summary>
    private static string CsQuote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ': sb.Append("\\u").Append(((int)ch).ToString("x4")); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('"').ToString();
    }

    // ---- comma-operator statement hoisting -------------------------------
    // A value-context comma `(e1, …, eN)` evaluates e1..e(N-1) for side effects and
    // yields eN. Rather than an IIFE delegate (which can't take the address of a
    // captured local — CS1686 — and can't carry a void operand), at a once-evaluated
    // statement position the leading operands are HOISTED as statements emitted
    // before the statement, and only eN stays in place. Loop conditions/posts
    // (re-evaluated each iteration) keep the closure form, where hoisting is wrong.

    /// <summary>Leading comma operands awaiting emission before the current statement
    /// (populated while <see cref="_canHoist"/> is set).</summary>
    private readonly List<string> _pending = new();
    /// <summary>True while rendering a once-evaluated statement-level expression, so a
    /// value comma hoists its leading operands instead of forming a closure.</summary>
    private bool _canHoist;

    /// <summary>Bumped each time hoisted statements are actually emitted — lets
    /// <see cref="Nested"/> tell whether a braceless body hoisted (and so must be
    /// braced to keep the hoisted statements inside the controller).</summary>
    private int _hoistedCount;

    /// <summary>True while rendering a static field's initializer (task #115): an array literal there has static storage
    /// (zig's global `&[_]u8{ 1, 2 }`, C's file-scope compound literal), so it is pinned for the program's life rather than
    /// a <c>stackalloc</c>, which a static initializer cannot hold.</summary>
    private bool _staticInit;

    /// <summary>Render a global's initializer, coerced to <paramref name="type"/>, with <see cref="_staticInit"/> set.</summary>
    internal string StaticInit(CExpr init, CType type)
    {
        var prev = _staticInit;
        _staticInit = true;
        try { return Coerced(init, type); }
        finally { _staticInit = prev; }
    }

    /// <summary>Monotonic counter naming the block-local temps an array compound
    /// literal hoists to (<c>__cl0</c>, <c>__cl1</c>, …) when it appears outside
    /// initializer position. Unique within any function scope; never reset.</summary>
    private int _clCounter;

    private void FlushPending(StringBuilder sb, string pad)
    {
        if (_pending.Count == 0) { return; }
        foreach (var p in _pending) { sb.Append(pad).Append(p).Append(";\n"); }
        _pending.Clear();
        _hoistedCount++;
    }

    /// <summary>Render a statement-level expression with comma-hoisting enabled, emit
    /// any hoisted leading statements, and return the (value) text for the statement.</summary>
    private string Hoist(StringBuilder sb, string pad, System.Func<string> render)
    {
        var prev = _canHoist;
        _canHoist = true;
        var text = render();
        _canHoist = prev;
        FlushPending(sb, pad);
        return text;
    }

    /// <summary>Render a sub-expression that is NOT always evaluated (the right
    /// operand of <c>&amp;&amp;</c>/<c>||</c>, a ternary arm) with hoisting disabled —
    /// a comma there must keep its side effect conditional (the inline closure form),
    /// not lift it out where it would run unconditionally.</summary>
    private string NoHoist(System.Func<string> render)
    {
        var prev = _canHoist;
        var prevPure = _canHoistPure;
        _canHoistPure = prev || prevPure;
        _canHoist = false;
        var text = render();
        _canHoist = prev;
        _canHoistPure = prevPure;
        return text;
    }

    /// <summary>True while rendering a conditional sub-expression (see <see cref="NoHoist"/>) of a statement that
    /// could hoist: a temp that does nothing and cannot fail (a <c>stackalloc</c> of constant elements) may still hoist, since
    /// evaluating it unconditionally changes nothing observable. Not set where no statement can take a temp at all
    /// (a loop condition).</summary>
    private bool _canHoistPure;

    /// <summary>Whether <paramref name="e"/> can be evaluated where C does not evaluate it: it does nothing, and it does not
    /// fail there either, as a division or a read through a pointer may (<c>p ? sum((int[]){ *p, 1 }) : 0</c>).</summary>
    private static bool IsHarmless(CExpr e) => e switch
    {
        _ when e.Type.IsVolatile || e.Type.IsAtomic => false,
        LitInt or LitFloat or LitStr or NullPtr or NameRef or DefaultLit or VarRef or SizeOfExpr or OffsetOf => true,
        Paren p => IsHarmless(p.Inner),
        Cast c => IsHarmless(c.Operand),
        BitCast bc => IsHarmless(bc.Operand),
        Member { Arrow: false } m => !IsOptionalValue(m) && IsHarmless(m.Base),
        Unary { Op: UnOp.Plus or UnOp.Neg or UnOp.BitNot or UnOp.LogNot } u => IsHarmless(u.Operand),
        Unary { Op: UnOp.AddrOf, Operand: VarRef } => true,
        Binary { Op: not (BinOp.Div or BinOp.Mod) } b => IsHarmless(b.Left) && IsHarmless(b.Right),
        _ => false,
    };

    private void Stmt(StringBuilder sb, CStmt s, int ind)
    {
        if (s is For { Init: { } first } loop && !FitsForClause(first))
        {
            // The first clause goes ahead of the loop, in a block that keeps its names the loop's (C11 6.8.5p3).
            Stmt(sb, new Block(new[] { first, loop with { Init = null } }) { Pos = s.Pos }, ind);
            return;
        }
        if (!_perCall && s is While or DoWhile or For or SetjmpCapture)
        {
            PerCall(() => Stmt(sb, s, ind));
            return;
        }
        var pad = Pad(ind);
        switch (s)
        {
            case Block b:
                sb.Append(pad).Append("{\n");
                foreach (var st in b.Stmts) { Stmt(sb, st, ind + 1); }
                sb.Append(pad).Append("}\n");
                break;
            // Brace-less sequence — children share the ENCLOSING scope (a
            // multi-declarator decl that split into DeclStmt + ArrayDecl).
            case Seq q:
                foreach (var st in q.Stmts) { Stmt(sb, st, ind); }
                break;
            case DeclStmt d:
                EmitDeclStmt(sb, d, pad);
                break;
            case ArrayDecl a when _perCall && _callStorage is { } storage:
                PerCallArrayDecl(sb, storage, a, pad);
                break;
            case ArrayStore store:
                sb.Append(pad).Append(FillArray(store.Sym.TargetName, store.Element, store.Count, store.Elems)).Append(";\n");
                break;
            case ArrayDecl a:
                {
                    var elemCs = Cs(a.Element);
                    if (a.Inits is { Count: > 0 } inits)
                    {
                        // Coerce each element to the array's element type — a no-op
                        // for byte/int arrays (constant fits), but a char16_t array's
                        // `char` elements need the explicit (char) cast C# requires.
                        sb.Append(pad).Append($"{elemCs}* {a.Sym.TargetName} = stackalloc {elemCs}[]{{ {string.Join(", ", inits.Select(e => Coerced(e, a.Element)))} }};\n");
                    }
                    else
                    {
                        // No values → a zeroed stackalloc of the given extent, which C# takes as an
                        // int: `char b[sizeof(jmp_buf)]`, whose size only C# knows, has a size_t one.
                        var count = a.CountExpr is { } ce ? Coerced(ce, CType.Int) : "0";
                        sb.Append(pad).Append($"{elemCs}* {a.Sym.TargetName} = stackalloc {elemCs}[{count}];\n");
                    }
                }
                break;
            case ExprStmt es:
            {
                // A statement-level comma discards every operand's value, so it is one
                // statement per operand. Peel parens / a void cast (`(void)(a, b)`,
                // `api_check`) to find the comma.
                var inner = PeelDiscard(es.Expr);
                // `unreachable()` (C23) → a real C# `throw`, NOT a plain call to
                // the [DoesNotReturn] helper: C#'s CS0161 "not all code paths
                // return" analysis only treats a literal `throw` as a control-flow
                // terminator (it does not consult [DoesNotReturn] on a callee).
                // Emitting the throw here lets the "can't happen" arm of a
                // value-returning function type-check with no bogus return —
                // exactly how __builtin_unreachable lowers to an unreachable
                // terminator. (The runtime helper stays the resolution target for
                // any non-statement-position use.)
                if (IsUnreachableCall(inner))
                {
                    sb.Append(pad).Append(UnreachableThrow(inner)).Append(";\n");
                    break;
                }
                if (inner is CondExpr { Type.Unqualified: CType.VoidType } ct)
                {
                    // A void-typed ternary in statement position is a real if/else
                    // (CS0173 forbids a void `?:` value) — synthesize an If and recurse
                    // so it nests/braces correctly and takes no trailing `;`.
                    // A pure arm has nothing to run (a `catch unreachable` over a `!void`'s payload arm), so it is left out.
                    Stmt(sb, new If(ct.Cond, new ExprStmt(ct.Then), IsPure(ct.Else) ? null : new ExprStmt(ct.Else)) { Pos = es.Pos }, ind);
                }
                else if (inner is CommaOp co)
                {
                    // Pure operands are dropped (no effect). All pure → an empty stmt. The others share the
                    // statement's own block, where a compound literal's object lives (C11 6.5.2.5p5). They count as
                    // hoisted, which gives a braceless body (`if (c) a, b; else …`) its braces.
                    var effects = co.Items.Where(it => !IsPure(it)).ToList();
                    if (effects.Count == 0) { sb.Append(pad).Append(";\n"); }
                    foreach (var item in effects) { Stmt(sb, new ExprStmt(item) { Pos = es.Pos }, ind); }
                    if (effects.Count > 1) { _hoistedCount++; }
                }
                else if (IsPure(inner))
                {
                    // A pure expression statement is a no-op in C — e.g.
                    // `(void)luaP_isOT;` suppressing an unused-function warning. Emit an
                    // empty statement: there's nothing to evaluate, and a discard of
                    // `&fn` can't even infer a type (CS8183).
                    sb.Append(pad).Append(";\n");
                }
                else
                {
                    var t = Hoist(sb, pad, () => RenderStmtExpr(es.Expr));
                    sb.Append(pad).Append(t).Append(";\n");
                }
                break;
            }
            case Return r:
                if (r.Value is null) { sb.Append(pad).Append("return;\n"); }
                else
                {
                    var rv = Hoist(sb, pad, () => Coerced(r.Value, _currentRet));
                    sb.Append(pad).Append($"return {rv};\n");
                }
                break;
            case Break:
                // Inside a switch tail HOISTED out of its switch (see RenderSwitch), a
                // `break` that meant "leave the switch" must instead skip to the point
                // just past the switch — otherwise it would escape the enclosing loop.
                sb.Append(pad).Append(_breakAsGoto is { } bt ? $"goto {bt};\n" : "break;\n");
                break;
            case Continue:
                if (_continueAsGoto is { } continueLabel)
                {
                    sb.Append(pad).Append("goto ").Append(continueLabel).Append(";\n");
                    _continueGotoUsed = true;
                }
                else { sb.Append(pad).Append("continue;\n"); }
                break;
            case If f:
                // The condition is evaluated once, so a value comma in it can hoist.
                var ifc = Hoist(sb, pad, () => Truth(f.Cond).Text);
                sb.Append(pad).Append($"if ({ifc})\n");
                Nested(sb, f.Then, ind);
                if (f.Else is { } els)
                {
                    sb.Append(pad).Append("else\n");
                    Nested(sb, els, ind);
                }
                break;
            case While w:
            {
                // zig's `while (true)` renders bare, so C#'s flow analysis sees the loop never falls out (a function
                // whose every exit is inside it, std.fmt.parse_float's scanDigit, would otherwise be CS0161).
                var delegatesMark = _commaDelegates;
                var whileCond = Truth(w.Cond).Text;
                if (_commaDelegates > delegatesMark)
                {
                    // A comma in the condition only a closure could evaluate inline: the
                    // condition's statements run at the top of each iteration instead.
                    var hoisted = HoistLoopCondition(w.Cond);
                    sb.Append(pad).Append("while (true)\n").Append(pad).Append("{\n");
                    LoopConditionTest(sb, hoisted, ind + 1);
                    WithNormalBreak(() => Stmt(sb, w.Body, ind + 1));
                    sb.Append(pad).Append("}\n");
                    break;
                }
                sb.Append(pad).Append($"while ({whileCond})\n");
                WithNormalBreak(() => Nested(sb, w.Body, ind));
                break;
            }
            case DoWhile dw:
            {
                var delegatesMark = _commaDelegates;
                var doCond = Truth(dw.Cond).Text;
                if (_commaDelegates > delegatesMark)
                {
                    // As for while, but the condition follows the body, which a `continue` in it
                    // must still reach: it jumps to a label before the condition's statements.
                    var hoisted = HoistLoopCondition(dw.Cond);
                    var label = $"__dc{_condTemps++}";
                    var body = new StringBuilder();
                    var savedUsed = _continueGotoUsed;
                    _continueGotoUsed = false;
                    WithNormalBreak(() => Stmt(body, dw.Body, ind + 1), continueTarget: label);
                    var labelUsed = _continueGotoUsed;
                    _continueGotoUsed = savedUsed;
                    sb.Append(pad).Append("while (true)\n").Append(pad).Append("{\n").Append(body);
                    if (labelUsed) { sb.Append(Pad(ind + 1)).Append(label).Append(": ;\n"); }
                    LoopConditionTest(sb, hoisted, ind + 1);
                    sb.Append(pad).Append("}\n");
                    break;
                }
                sb.Append(pad).Append("do\n");
                WithNormalBreak(() => Nested(sb, dw.Body, ind));
                sb.Append(pad).Append($"while ({doCond});\n");
                break;
            }
            case Goto g:
                // A cross-section goto to a label that starts another case section
                // can't be a plain label-goto (C# can't jump into a sibling case —
                // CS0159); it renders as `goto case <V>` via the active switch's map.
                sb.Append(pad).Append(
                    _gotoCaseMap is { } gm && gm.TryGetValue(g.Label, out var jc) ? jc : $"goto {DotCC.EmitHelpers.Id(g.Label)};")
                  .Append('\n');
                break;
            case Labeled lb:
                sb.Append(pad).Append(DotCC.EmitHelpers.Id(lb.Name)).Append(":\n");
                Stmt(sb, lb.Body, ind);
                break;
            case CaseLabelStmt cls:
                // A case/default label nested in a switch-body statement (Duff's
                // device) — printed verbatim (structurally faithful; C# rejects it).
                sb.Append(pad).Append(cls.CaseExpr is { } cse ? $"case {Expr(DecayEnum(cse))}:\n" : "default:\n");
                Stmt(sb, cls.Body, ind);
                break;
            case Switch sw:
                RenderSwitch(sb, sw, ind, pad);
                break;
            case SetjmpGuard sj:
            {
                // Arm this site with a FRESH token identity so the `when` filter
                // disambiguates nested setjmps: a longjmp reads the SAME env (matches
                // here), while one aimed at a different env carries a different token
                // and propagates past this catch.
                var env = Expr(sj.Env);
                sb.Append(pad).Append($"{env} = new Libc.LongJmpToken();\n");
                sb.Append(pad).Append("try\n");
                GuardBody(sb, sj.TryBody, ind);
                sb.Append(pad).Append($"catch (Libc.LongJmpException __jmp) when (__jmp.Token == {env})\n");
                PerCall(() => GuardBody(sb, sj.CatchBody, ind));
                break;
            }
            case SetjmpCapture sc:
            {
                // Value-capturing setjmp — real C's "returns twice" via goto-restart. Arm a
                // fresh token, label the try, and on a matching longjmp write the jump value
                // into the capture target and re-run the body from the label. The target was
                // reset to 0 by a preceding decl/assignment (the direct-return value), so the
                // body's switch/if on it takes the normal path first, the recovery path after.
                var envc = Expr(sc.Env);
                var label = $"__setjmp_{sc.Id}";
                sb.Append(pad).Append($"{envc} = new Libc.LongJmpToken();\n");
                sb.Append(pad).Append(label).Append(":\n");
                sb.Append(pad).Append("try\n");
                GuardBody(sb, sc.Body, ind);
                sb.Append(pad).Append($"catch (Libc.LongJmpException __jmp) when (__jmp.Token == {envc})\n");
                sb.Append(pad).Append("{\n");
                sb.Append(Pad(ind + 1)).Append($"{Expr(sc.Target)} = ({Cs(sc.Target.Type)})__jmp.Value;\n");
                sb.Append(Pad(ind + 1)).Append($"goto {label};\n");
                sb.Append(pad).Append("}\n");
                break;
            }
            case DeferGuard dg:
            {
                // `defer` → try/finally (cleanup on every exit); `errdefer` → try/catch that
                // runs the cleanup only on a propagating error, then re-throws. Mirrors the
                // SetjmpGuard try precedent; GuardBody braces a braceless body.
                sb.Append(pad).Append("try\n");
                GuardBody(sb, dg.Body, ind);
                if (dg.OnErrorOnly)
                {
                    sb.Append(pad).Append("catch (ZigErrorReturn)\n").Append(pad).Append("{\n");
                    PerCall(() => Stmt(sb, dg.Cleanup, ind + 1));
                    sb.Append(Pad(ind + 1)).Append("throw;\n");
                    sb.Append(pad).Append("}\n");
                }
                else
                {
                    sb.Append(pad).Append("finally\n");
                    PerCall(() => GuardBody(sb, dg.Cleanup, ind));
                }
                break;
            }
            case ZigErrorThrow zt:
                sb.Append(pad).Append($"throw new ZigErrorReturn((ushort)({Expr(zt.Code)}));\n");
                break;
            // An array declared in a for-init is statements of its own, which a C# `for` header cannot hold: they go
            // ahead of the loop, in a block that keeps their names the loop's.
            case For { Init: Seq or ArrayDecl } fa:
                Stmt(sb, new Block([fa.Init, fa with { Init = null }]) { Pos = fa.Pos }, ind);
                break;
            case For fr:
                var init = fr.Init switch
                {
                    // A for-init that declares no automatic object (a `static` local's
                    // storage is a DotCcGlobals field) leaves the clause empty.
                    DeclStmt { Decls: { Count: > 0 } vars } => $"{Cs(vars[0].Sym.Type)} {string.Join(", ", vars.Select(Declarator))}",
                    ExprStmt e => Effect(e.Expr),
                    _ => "",
                };
                // zig's `while (true) : (i -= 1)` (std.mem.findLastLinear) has no condition to spell, so C# sees the loop
                // never falls out, as a bare `while (true)` does (CS0161 otherwise).
                var forDelegatesMark = _commaDelegates;
                var cond = fr.Cond is null or LitBool { Value: true } ? "" : Truth(fr.Cond).Text;
                var post = fr.Post is null ? "" : Effect(fr.Post);
                if (fr.Cond is { } forCond && _commaDelegates > forDelegatesMark)
                {
                    // As for while: the condition's statements open each iteration's block; a
                    // `continue` still runs the post expression first.
                    var hoisted = HoistLoopCondition(forCond);
                    sb.Append(pad).Append($"for ({init}; ; {post})\n").Append(pad).Append("{\n");
                    LoopConditionTest(sb, hoisted, ind + 1);
                    WithNormalBreak(() => Stmt(sb, fr.Body, ind + 1));
                    sb.Append(pad).Append("}\n");
                    break;
                }
                sb.Append(pad).Append($"for ({init}; {cond}; {post})\n");
                WithNormalBreak(() => Nested(sb, fr.Body, ind));
                break;
            case FallthroughMarker:
                // C23 `[[fallthrough]];` — no codegen. RenderSwitch synthesizes the
                // fall-through `goto case` regardless (the marker does NOT terminate);
                // it exists only to suppress the -Wimplicit-fallthrough warning.
                break;
            default:
                throw new IrUnsupportedException("codegen stmt " + s.GetType().Name);
        }
    }

    // ---- switch + cross-case label control flow --------------------------

    /// <summary>The active switch's section-start labels, mapped to the
    /// <c>goto case &lt;V&gt;;</c> a cross-section goto to that label renders as
    /// (C# can't jump into a sibling case — CS0159). Replaced (not merged) around a
    /// nested switch so an inner goto to an OUTER label stays a plain label-goto,
    /// which is valid because the outer label is in an enclosing block.</summary>
    private Dictionary<string, string>? _gotoCaseMap;

    /// <summary>When set, a <c>break</c> renders as <c>goto &lt;this&gt;</c> — used
    /// while rendering a switch tail hoisted OUT of its switch, where a `break` that
    /// meant "leave the switch" must skip to just past the switch rather than escape
    /// the enclosing loop. Cleared inside a nested loop/switch (break resumes its
    /// normal target there).</summary>
    private string? _breakAsGoto;

    /// <summary>Unique-suffix counter for the synthetic skip-over labels emitted
    /// after a switch with hoisted shared-handler tails.</summary>
    private int _switchPastSeq;

    /// <summary>Render a loop body with <c>break</c> bound to its normal target (loop/switch
    /// exit) — used around a loop or switch body nested inside a hoisted switch tail,
    /// where the surrounding <see cref="_breakAsGoto"/> redirection must not leak in — and
    /// <c>continue</c> to <paramref name="continueTarget"/>, a label, or to its normal target
    /// when null (an enclosing do-while's <see cref="_continueAsGoto"/> must not leak in either).</summary>
    private void WithNormalBreak(System.Action render, string? continueTarget = null)
    {
        var saved = _breakAsGoto;
        var savedContinue = _continueAsGoto;
        _breakAsGoto = null;
        _continueAsGoto = continueTarget;
        render();
        _breakAsGoto = saved;
        _continueAsGoto = savedContinue;
    }

    /// <summary>Render a C <c>switch</c> to C#, reconciling two label-scope
    /// mismatches the Lua VM dispatch loop relies on:
    /// <list type="bullet">
    /// <item>A label at a section START (<c>l_tforcall:</c>/<c>l_tforloop:</c>):
    /// a cross-section <c>goto</c> to it becomes <c>goto case &lt;V&gt;</c>.</item>
    /// <item>A label NOT at a section start that a sibling case jumps to (a shared
    /// handler like <c>ret:</c>): C# can't jump into the middle of another case, so
    /// the labeled tail is HOISTED out of the switch into the enclosing block — a
    /// plain <c>goto L</c> then reaches it from anywhere — guarded by a skip-goto so
    /// normal switch exit doesn't fall into it.</item>
    /// </list>
    /// What moves out is <see cref="GotoScopeNormalizer.MovesOutOfSwitch"/>'s answer. The normalizer has
    /// already taken out of the switch every label these two cannot serve: one a goto in a nested switch
    /// cannot see, and one whose moved tail would not compile outside.</summary>
    private void RenderSwitch(StringBuilder sb, Switch sw, int ind, string pad)
    {
        // C's switch is int-semantic. An enum subject / enumerator case label decays
        // to its underlying int so the governing type is uniform — a plain int switch
        // may carry enumerator labels and vice versa (C# rejects the mixed forms).
        var subj = Hoist(sb, pad, () => Expr(SwitchSubject(sw.Subject)));

        // A C case section `case X: { … }` parses as one wrapping Block; the labels
        // we reconcile (ret/l_tforcall/…) live INSIDE it. Work on each section's
        // EFFECTIVE statement list (the block's contents when it's a lone block, else
        // the body itself) — see-through unwrap for analysis + hoisting, while the
        // braces are restored in rendering to keep the case's block scope.
        IReadOnlyList<CStmt> Eff(SwitchSection s) => GotoScopeNormalizer.Effective(s);

        // The case-value a section-start label maps to.
        var startLabel = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var eff = Eff(sw.Sections[si]);
            if (eff.Count == 0) { continue; }
            var first = sw.Sections[si].Labels[0];
            foreach (var name in GotoScopeNormalizer.StackedLabels(eff[0]))
            {
                startLabel[name] = first.CaseExpr is { } ce ? $"goto case {CaseValue(ce, sw.Subject.Type)};" : "goto default;";
            }
        }

        // What leaves the switch: the shared handlers, and the sections they fall into.
        var moves = GotoScopeNormalizer.MovesOutOfSwitch(sw);
        var relocWhole = moves.Whole;

        var saved = _gotoCaseMap;
        _gotoCaseMap = startLabel.Count > 0 ? startLabel : null;
        // Inside the sections, a `break` leaves THIS switch normally (clear any
        // outer hoisted-tail break redirection — break is re-bound per construct).
        var savedBreak = _breakAsGoto;
        _breakAsGoto = null;

        // The post-switch region is non-empty exactly when some label is hoisted (a
        // hoisted label lives in some section, so that section gets a cut). Allocate
        // the skip-target id only then, so non-hoisting switches keep stable output.
        var pastId = moves.Cuts.Count > 0 ? _switchPastSeq++ : -1;
        var past = $"__sw_past_{pastId}";
        string RelocLabel(int s) => $"__sw_reloc_{pastId}_{s}";

        // Ordered post-switch segments: hoisted tails and relocated sections. Each
        // carries an optional entry label (relocated sections, reached by the in-switch
        // `case …: goto <label>`) and whether it FALLS THROUGH into the next segment (a
        // tail flowing into its relocated successor) rather than skipping past.
        var postSegments = new List<(string? Label, IReadOnlyList<CStmt> Body, bool Continue)>();
        sb.Append(pad).Append($"switch ({subj})\n").Append(pad).Append("{\n");
        var inner = ind + 1;
        var ipad = Pad(inner);
        for (var si = 0; si < sw.Sections.Count; si++)
        {
            var sec = sw.Sections[si];
            foreach (var lab in sec.Labels)
            {
                // A range label (`lo...hi`) → a relational pattern `case >= lo and <= hi:`; a
                // single value → `case v:`; a null `CaseExpr` → `default:`.
                sb.Append(ipad).Append(
                    lab.CaseExpr is not { } ce ? "default:\n"
                    : lab.HiExpr is { } hi ? $"case >= {CaseValue(ce, sw.Subject.Type)} and <= {CaseValue(hi, sw.Subject.Type)}:\n"
                    : $"case {CaseValue(ce, sw.Subject.Type)}:\n");
            }
            var eff = Eff(sec);
            // Relocated wholesale (a fall-through chain flows in): the in-switch case
            // just jumps to its out-of-switch body; the body emits in the post-region.
            if (relocWhole.Contains(si))
            {
                var contNext = !(eff.Count > 0 && Terminates(eff[^1])) && relocWhole.Contains(si + 1);
                postSegments.Add((RelocLabel(si), eff, contNext));
                sb.Append(ipad).Append($"goto {DotCC.EmitHelpers.Id(RelocLabel(si))};\n");
                continue;
            }
            var wrapped = sec.Body is [Block];
            // Split the section at the first hoisted shared-handler label: the head
            // renders in place + a `goto L` to reach the handler; the tail (label +
            // the rest of the section) moves out after the switch.
            var cut = moves.Cuts.GetValueOrDefault(si, -1);
            var head = cut < 0 ? eff : eff.Take(cut).ToList();
            // Body indent: one deeper inside the restored braces.
            var bodyInd = wrapped ? inner + 2 : inner + 1;
            if (wrapped) { sb.Append(Pad(inner + 1)).Append("{\n"); }
            foreach (var st in head) { Stmt(sb, st, bodyInd); }
            if (cut >= 0)
            {
                var tail = eff.Skip(cut).ToList();
                // A tail that doesn't end control flow falls through to si+1, which we
                // relocated just above — flow into that segment instead of `goto past`.
                var contNext = !(tail.Count > 0 && Terminates(tail[^1])) && relocWhole.Contains(si + 1);
                postSegments.Add((null, tail, contNext));
                // The head reaches the tail by falling into it, unless it already ends
                // (`case NOOP: break; handler: ...`), where the jump would be unreachable.
                if (!(head.Count > 0 && Terminates(head[^1])))
                {
                    sb.Append(Pad(bodyInd)).Append($"goto {DotCC.EmitHelpers.Id(((Labeled)eff[cut]).Name)};\n");
                }
            }
            if (wrapped) { sb.Append(Pad(inner + 1)).Append("}\n"); }
            // Synthesize C's fall-through jump when the section doesn't end control
            // flow (goto case / goto default / a trailing break C falls out of).
            // A wrapped block whose contents terminate also terminates.
            var terminates = cut >= 0 || (head.Count > 0 && Terminates(head[^1]));
            if (!terminates)
            {
                string jump;
                if (si + 1 < sw.Sections.Count)
                {
                    var next = sw.Sections[si + 1].Labels[0];
                    jump = next.CaseExpr is { } nce ? $"goto case {CaseValue(nce, sw.Subject.Type)};\n" : "goto default;\n";
                }
                else { jump = "break;\n"; }
                sb.Append(Pad(inner + 1)).Append(jump);
            }
        }
        sb.Append(pad).Append("}\n");
        _gotoCaseMap = saved;

        // Hoisted shared handlers + relocated sections: placed after the switch (so a
        // plain `goto L` reaches them from any case), skipped on normal switch exit. A
        // `break` here meant "leave the switch" — now it must skip past the switch (the
        // handler runs OUTSIDE it), so it renders as `goto __sw_past`. A segment marked
        // Continue falls straight into the next (a tail into its relocated successor).
        if (postSegments.Count > 0)
        {
            sb.Append(pad).Append($"goto {past};\n");
            _breakAsGoto = past;
            foreach (var (label, body, cont) in postSegments)
            {
                if (label != null) { sb.Append(pad).Append($"{DotCC.EmitHelpers.Id(label)}:\n"); }
                foreach (var st in body) { Stmt(sb, st, ind); }
                if (!cont && (body.Count == 0 || !Terminates(body[^1]))) { sb.Append(pad).Append($"goto {past};\n"); }
            }
            sb.Append(pad).Append($"{past}: ;\n");
        }
        _breakAsGoto = savedBreak;
    }

    // Render a sub-statement of if/while/for: a block keeps the parent indent; a
    // single statement indents one level. If that statement HOISTED comma side
    // effects (emitting preceding statements), it's wrapped in a block so they don't
    // leak out of the controller's single-statement body — but ONLY then, so a plain
    // body (or a label, which a `goto` must still reach) keeps its bare form.
    private void Nested(StringBuilder sb, CStmt s, int ind)
    {
        if (s is Block) { Stmt(sb, s, ind); return; }
        // A brace-less Seq of other than one statement cannot stand as an embedded statement: an EMPTY one
        // (a folded comptime `if`) would leave `else` bare and absorb the NEXT statement, and several would
        // leave all but the first unconditional. Brace it; nothing an arm declares may leak past it anyway.
        if (s is Seq { Stmts.Count: not 1 } seq)
        {
            Stmt(sb, new Block(seq.Stmts), ind);
            return;
        }
        var before = _hoistedCount;
        var tmp = new StringBuilder();
        Stmt(tmp, s, ind + 1);
        if (_hoistedCount != before)
        {
            sb.Append(Pad(ind)).Append("{\n").Append(tmp).Append(Pad(ind)).Append("}\n");
        }
        else
        {
            sb.Append(tmp);
        }
    }

    /// <summary>True when a statement provably ends control flow at its end, so a
    /// switch section ending in it needs no synthetic fall-through jump.</summary>
    internal static bool Terminates(CStmt s) => s switch
    {
        Break or Continue or Return or Goto or ZigErrorThrow => true,
        // `unreachable()` (C23) lowers to a `throw` (see the ExprStmt emit), so a
        // section ending in it terminates — kept in sync so the switch machinery
        // doesn't append a dead `break;` after it (CS0162).
        ExprStmt es => IsUnreachableCall(es.Expr),
        Block b => b.Stmts.Count > 0 && Terminates(b.Stmts[^1]),
        // A statement with its hoisted temps ahead of it (a prong whose value hoists, GH #286) ends as its last does.
        Seq q => q.Stmts.Count > 0 && Terminates(q.Stmts[^1]),
        If f => f.Else is { } e && Terminates(f.Then) && Terminates(e),
        Labeled l => Terminates(l.Body),
        // A defer/errdefer guard adds no fall-through path of its own: the try/finally
        // (and the errdefer catch, which re-throws) terminate exactly when the body does.
        DeferGuard g => Terminates(g.Body),
        _ => false,
    };

    /// <summary>True when an expression is (a paren-chain around) the C23
    /// <c>unreachable()</c> call — which the <see cref="ExprStmt"/> emitter lowers
    /// to a <c>throw</c>. Single source of truth for that recognition so the emit
    /// and <see cref="Terminates"/> never disagree (a disagreement would leave a
    /// dead <c>break;</c> or a missing return path).</summary>
    private static bool IsUnreachableCall(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e is Call { Callee: "__dotcc_unreachable" };
    }

    /// <summary>The C# <c>throw</c> an <c>unreachable</c> (<see cref="IsUnreachableCall"/>) is written as: a statement,
    /// or the throw expression of a ternary arm, a switch arm or the right side of <c>??</c>. A trap that says why
    /// (task #63: a function compiled as a trap carries its reason as one plain string segment, already free of quotes
    /// and backslashes) keeps its reason; the bare form is C23's <c>unreachable()</c> and zig's <c>unreachable</c>.</summary>
    private static string UnreachableThrow(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        var reason = e is Call { Args: [LitStr { Segments: [var segment] }] } ? segment : "\"unreachable() reached\"";
        return $"throw new System.Diagnostics.UnreachableException({reason})";
    }

    // Render a try/catch body for a SetjmpGuard. C# requires a braced block here
    // (`try stmt;` is invalid), so a single (braceless) C statement is wrapped, and
    // a null body (the no-recovery swallow shape) becomes an empty `{ }`.
    private void GuardBody(StringBuilder sb, CStmt? body, int ind)
    {
        var pad = Pad(ind);
        if (body is null) { sb.Append(pad).Append("{ }\n"); return; }
        if (body is Block) { Stmt(sb, body, ind); return; }
        sb.Append(pad).Append("{\n");
        Stmt(sb, body, ind + 1);
        sb.Append(pad).Append("}\n");
    }

    // ---- store coercions (decl init / assignment / return / global) -------
    // C performs an implicit integer/pointer conversion at a store even when it
    // narrows or changes signedness; C# requires the cast explicitly (CS0266).
    // Mirrors the legacy CoerceStore (validated against the MSVC/gcc oracles):
    // insert `(target)(value)` exactly when C# would NOT convert implicitly.

    /// <summary>The lowered C# return type of the function currently being
    /// rendered — the sink type for <c>return</c> coercion. Set per function in
    /// <see cref="Func"/> (the backend renders functions one at a time).</summary>
    private CType _currentRet = CType.Int;
    // -Wconversion sink (off unless -Wconversion). The narrowing decision is made
    // here in TryCoerceCast, so this is the natural place to record the warning.
    private DotCC.ConversionGate? _convGate;
    private string? _currentFnName;

    /// <summary>The unit being rendered, for its compile-time layout model (a flexible
    /// or zero-length array member's offset, a struct's C size).</summary>
    private IrModule? _module;

    /// <summary>The layout model's byte offset of member <paramref name="field"/> of
    /// struct <paramref name="owner"/>.</summary>
    private int MemberOffset(string owner, string field) =>
        _module?.OffsetOfConst(owner, field)
            ?? throw new IrUnsupportedException($"the offset of '{field}' in '{owner}' is not modeled");

    // ---- volatile / atomic access ----------------------------------------

    /// <summary>Render a READ of an lvalue, fencing it when the lvalue's type is
    /// qualified: atomic → seq-cst <c>Atomic.Load</c>, volatile →
    /// <c>Volatile.Read</c>, neither → the bare text at its natural precedence.</summary>
    private (string, int) QualifiedRead(CExpr lv, string bare, int barePrec) =>
        lv.Type.IsAtomic ? ($"Atomic.Load(ref {bare})", PPrimary)
        // A pointer/fn-ptr volatile lvalue can't be a Volatile.Read<T> type arg
        // (CS0306): reinterpret its slot as `nint` through its address, cast back.
        : lv.Type.IsVolatile && lv.Type.IsPointerLowered
            ? ($"({Cs(lv.Type.Unqualified)}){VolatileRead($"*(nint*)&{bare}")}", PUnary)
        : lv.Type.IsVolatile && !HasVolatileOverload(lv.Type) ? ($"Atomic.VolatileLoad(ref {bare})", PPrimary)
        : lv.Type.IsVolatile ? (VolatileRead(bare), PPrimary)
        : (bare, barePrec);

    /// <summary>Whether <paramref name="b"/> is unsigned <c>+</c>, <c>-</c> or <c>*</c> over constants whose
    /// exact result leaves the type's range: C wraps it (C11 6.2.5p9), where C# rejects the
    /// constant's overflow in its checked folding (CS0220).</summary>
    private static bool UnsignedConstantWraps(Binary b)
    {
        if (b.Op is not (BinOp.Add or BinOp.Sub or BinOp.Mul)
            || b.Type.Unqualified is not CType.Prim { Integer: true, Signed: false, Bytes: var bytes }
            || !FoldConst(b.Left, out var l) || !FoldConst(b.Right, out var r))
        {
            return false;
        }
        var mask = bytes >= 8 ? ulong.MaxValue : (1UL << (bytes * 8)) - 1;
        var ul = (Int128)(unchecked((ulong)l) & mask);
        var ur = (Int128)(unchecked((ulong)r) & mask);
        var exact = b.Op switch { BinOp.Add => ul + ur, BinOp.Sub => ul - ur, _ => ul * ur };
        return exact < 0 || exact > mask;
    }

    /// <summary>The text of a member access's base. A <c>.</c> member of a volatile struct or union
    /// is reached through the aggregate's own storage: the member itself is the volatile access (it
    /// carries the qualifier, C11 6.5.2.3p3), and a whole-value Atomic.VolatileLoad would be a copy
    /// a store cannot assign (CS1612; signalmodule.c's <c>wakeup.fd = fd</c>).</summary>
    private string MemberBaseText(Member m)
    {
        if (m.Arrow || !m.Base.IsLValue || !m.Base.Type.IsVolatile || HasVolatileOverload(m.Base.Type))
        {
            return Sub(m.Base, PPostfix);
        }
        var storage = BareLValue(m.Base);
        return Unparen(m.Base) is Unary { Op: UnOp.Deref } ? $"({storage})" : storage;
    }

    /// <summary>The C# types <c>System.Threading.Volatile</c> has a Read/Write overload for.</summary>
    private static readonly HashSet<string> _volatileOverloads = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint", "float", "double",
    };

    /// <summary>Whether a volatile access of <paramref name="t"/> goes through
    /// <c>System.Threading.Volatile</c>; a struct, union or enum (CPython's volatile
    /// <c>_PyOnceFlag</c>-like aggregates) has no overload (CS0452) and uses the generic
    /// <c>Atomic.VolatileLoad</c> / <c>VolatileStore</c> instead.</summary>
    private bool HasVolatileOverload(CType t) => _volatileOverloads.Contains(Cs(t.Unqualified));

    // ---- compound assignment ---------------------------------------------

    /// <summary>Whether C#'s own <c>x op= y</c> computes what C's does. C computes in the operands' common type and
    /// converts the result back (<see cref="Assign.OpType"/>); C# wants <c>y</c> in the target's type, so where it does not
    /// convert by itself the emitted operator casts it. That is the same only when the target's type is the common type,
    /// when the cast keeps the value, or for an integer operator whose low bits do not depend on the high ones (all but
    /// <c>/</c> and <c>%</c>).</summary>
    private bool IsCSharpCompound(Assign a, BinOp op)
    {
        var target = a.Target.Type.Unqualified;
        // C#'s `p += n` counts elements of the C# pointer, which for a pointer to an array are the flat elements, not the
        // rows (GH #469): written out, the plain `+` scales.
        if (target is CType.Pointer && Stride(target) != 1) { return false; }
        // A type narrower than the C# one that carries it (zig's u5) wraps at its own width, which C# does not know.
        if (target is CType.Prim { Integer: true, FillsStorage: false }) { return op is not (BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Shl); }
        // A pointer steps in both languages, and a complex has the runtime type's operators.
        if (a.OpType is not { } common || !target.IsArithmetic) { return true; }
        // Storing into a _Bool tests the result against 0, and C# has no such operators on an enum.
        if (target is CType.Enum or CType.Prim { Name: "_Bool" }) { return false; }
        // The count takes no part in a shift's type.
        if (op is BinOp.Shl or BinOp.Shr) { return true; }
        var to = Cs(target);
        var from = Cs(DecayEnum(a.Value).Type.Unqualified);
        if (from == to || Cs(common.Unqualified) == to || CsConvertsFreely(from, to)) { return true; }
        return common is CType.Prim { Integer: true, Signed: var signed }
            && (op is not (BinOp.Div or BinOp.Mod)
                || FoldConst(a.Value, out var k) && k > 0 && ConstFitsTarget(k, to) && (signed || target is CType.Prim { Signed: false }));
    }

    /// <summary>How many elements of the C# pointer one step of a pointer of type <paramref name="t"/> covers. A pointer to
    /// an array (and a matrix's own name) is a pointer to its flat elements, so a step is a whole row; any other is 1
    /// (GH #469).</summary>
    private int Stride(CType t) => t.Unqualified switch
    {
        // A step over elements of size zero moves 0 bytes (GH #483); C's `void*` arithmetic is not one of them.
        CType.Pointer { Pointee: var p0 } when p0.Unqualified is not CType.VoidType && IsZeroSize(p0) => 0,
        CType.Pointer p => FlatCount(p.Pointee),
        CType.Array a => FlatCount(a.Element),
        _ => 1,
    };

    /// <summary>The <c>+</c> or <c>-</c> of a pointer that steps by rows, or null for any other: the count is scaled by the
    /// row, and the difference of two such pointers is divided by it. This is the one place a row is scaled (GH #469), but
    /// for a subscript (<see cref="RenderNode"/>'s <c>Index</c> case).</summary>
    private (string, int)? RowArithmetic(Binary b)
    {
        var leftPointer = b.Left.Type.Unqualified is CType.Pointer or CType.Array;
        var rightPointer = b.Right.Type.Unqualified is CType.Pointer or CType.Array;
        if (!leftPointer && !rightPointer) { return null; }
        var stride = Stride(leftPointer ? b.Left.Type : b.Right.Type);
        if (stride == 1) { return null; }
        if (leftPointer && rightPointer)
        {
            // A row of no elements (GNU's `[0]`) has no distance to count.
            return stride == 0 ? null : ($"({Sub(b.Left, PAdd)} - {Sub(b.Right, PAdd + 1)}) / {stride}", PMul);
        }
        var p = Prec(b.Op);
        var left = leftPointer ? Sub(b.Left, p) : $"{Sub(b.Left, PMul)} * {stride}";
        var right = rightPointer ? Sub(b.Right, p + 1) : $"{Sub(b.Right, PMul)} * {stride}";
        return ($"{left} {BinSym(b.Op)} {right}", p);
    }

    /// <summary>Whether <c>++</c>/<c>--</c> of <paramref name="operand"/> is written as an assignment: a pointer to an
    /// array, which C#'s operator would step by one flat element (GH #469), or a pointer stored as <c>nint</c>, whose
    /// read is a cast and so no variable to step. A volatile or atomic one has its own forms.</summary>
    private bool StepsByAssignment(CExpr operand)
        => !operand.Type.IsVolatile && !operand.Type.IsAtomic && operand.Type.Unqualified is CType.Pointer
           && (Stride(operand.Type) != 1 || StoredAsNint(operand));

    /// <summary>The <c>++</c>/<c>--</c> <paramref name="step"/> as the assignment it stands for, the lvalue evaluated
    /// once.</summary>
    private Assign SteppingAssign(Unary step)
    {
        var op = step.Op is UnOp.PreInc or UnOp.PostInc ? BinOp.Add : BinOp.Sub;
        var one = new LitInt("1", 1) { Type = CType.Int };
        return WrittenOut(new Assign(op, step.Operand, one) { Type = step.Operand.Type, Pos = step.Pos }, op);
    }

    /// <summary>The value of a <c>++</c>/<c>--</c> written as an assignment (<see cref="StepsByAssignment"/>): the stored
    /// pointer for a prefix one, and that stepped back for a postfix one. A statement takes the assignment alone
    /// (<see cref="Effect"/>).</summary>
    private (string, int) SteppedValue(Unary step)
    {
        var (text, prec) = RenderNode(SteppingAssign(step));
        // The value of an assignment to an `nint` slot is the `nint`: cast back before it is stepped or read.
        if (StoredAsNint(step.Operand)) { (text, prec) = ($"({Cs(step.Operand.Type.Unqualified)})({text})", PUnary); }
        if (step.Op is UnOp.PreInc or UnOp.PreDec) { return (text, prec); }
        var back = step.Op == UnOp.PostInc ? "-" : "+";
        return ($"{(prec < PAdd ? $"({text})" : text)} {back} {Stride(step.Operand.Type)}", PAdd);
    }

    /// <summary>The compound assignment <c>x op= y</c> as the plain <c>x = (T)(x op y)</c> it stands for, with <c>x</c>
    /// still evaluated once: the plain operator, conversion and store then do what they do everywhere else.</summary>
    private Assign WrittenOut(Assign a, BinOp op)
    {
        var (target, again) = EvaluatedOnce(a.Target);
        var type = a.Target.Type.Unqualified;
        var common = (a.OpType ?? (type is CType.Prim { Integer: true } integer ? integer.Computed : type.IsArithmetic ? CType.UsualArithmetic(type, type) : type)).Unqualified;
        CExpr value = new Binary(op, _module?.Promoted(again) ?? again, a.Value) { Type = common, UsualConversions = op is not (BinOp.Shl or BinOp.Shr), Pos = a.Pos };
        if (Cs(common) != Cs(type) || common != type && type is CType.Prim { FillsStorage: false }) { value = new Cast(type, value) { Type = type, Pos = a.Pos }; }
        return a with { CompoundOp = null, OpType = null, Target = target, Value = value };
    }

    /// <summary>An lvalue as the two mentions of one object that a written-out compound assignment makes: the first
    /// evaluates it, the second names the same object. Both are the lvalue itself when evaluating it twice changes
    /// nothing; else the pointer it goes through is evaluated by the first and read back by the second. A bit-field has no
    /// address, but the struct it is in has.</summary>
    private (CExpr First, CExpr Again) EvaluatedOnce(CExpr lvalue)
    {
        switch (lvalue)
        {
            case Paren p:
                return EvaluatedOnce(p.Inner);
            case VarRef or NameRef:
                return (lvalue, lvalue);
            case Member { Arrow: false } m:
            {
                var (first, again) = EvaluatedOnce(m.Base);
                return (m with { Base = first }, m with { Base = again });
            }
            case TupleIndex t:
            {
                var (first, again) = EvaluatedOnce(t.Tuple);
                return (t with { Tuple = first }, t with { Tuple = again });
            }
            case Member m:
            {
                var (first, again) = PointerOnce(m.Base);
                return (m with { Base = first }, m with { Base = again });
            }
            case Unary { Op: UnOp.Deref } u:
            {
                var (first, again) = PointerOnce(u.Operand);
                return (u with { Operand = first }, u with { Operand = again });
            }
            case DotCC.Ir.Index ix when IsPure(ix.Base) && IsPure(ix.Idx):
                return (lvalue, lvalue);
            default:
            {
                var (first, again) = PointerOnce(new Unary(UnOp.AddrOf, lvalue) { Type = new CType.Pointer(lvalue.Type) });
                return (new Unary(UnOp.Deref, first) { Type = lvalue.Type, IsLValue = true },
                        new Unary(UnOp.Deref, again) { Type = lvalue.Type, IsLValue = true });
            }
        }
    }

    /// <summary><see cref="EvaluatedOnce"/> for a pointer value.</summary>
    private (CExpr First, CExpr Again) PointerOnce(CExpr pointer)
    {
        if (IsPure(pointer)) { return (pointer, pointer); }
        var type = pointer.Type.Unqualified is CType.Array a ? new CType.Pointer(a.Element) : pointer.Type.Unqualified;
        var name = $"__lv{_lvCounter++}";
        return (new Cast(type, new PointerCapture(pointer, name) { Type = type }) { Type = type },
                new Cast(type, new NameRef(name) { Type = type }) { Type = type });
    }

    private int _lvCounter;

    /// <summary>A pointer value that also declares <paramref name="Name"/>, a <c>void*</c> holding it for the rest of the
    /// statement (the runtime's <c>EvalOnce</c>).</summary>
    private sealed record PointerCapture(CExpr Pointer, string Name) : CExpr;

    /// <summary>The <c>Atomic.*Fetch</c> helper for a compound assignment / step
    /// that returns the NEW value (C's <c>x op= n</c> result), or null for an
    /// operator with no lock-free primitive.</summary>
    private static string? AtomicFetchHelper(BinOp op) => op switch
    {
        BinOp.Add => "AddFetch",
        BinOp.Sub => "SubFetch",
        BinOp.BitAnd => "AndFetch",
        BinOp.BitOr => "OrFetch",
        BinOp.BitXor => "XorFetch",
        _ => null,
    };

    /// <summary>The fenced read of a volatile lvalue text — C's volatile read.</summary>
    private static string VolatileRead(string lv) => $"global::System.Threading.Volatile.Read(ref {lv})";

    /// <summary>True for an access to a value of size zero (GH #483, task #135): a field, element or pointee of a type
    /// with no storage, which a read gives the default of and a store discards. An array is not one, since it decays to
    /// its address.</summary>
    private bool IsZeroSizeAccess(CExpr e) => e switch
    {
        // A member of the runtime's own values (an error union's or an optional's `.Value`) is not a field of a
        // registered struct: the read stays, since `.?` of a null panics.
        Member m => e.Type.Unqualified is not CType.Array && IsZeroSize(e.Type)
            && m.Base.Type.Unqualified is not (CType.Optional or CType.ErrorUnion)
            && (e.Type.Unqualified is CType.VoidType || _module?.FieldOf(m) is not null),
        Index or Unary { Op: UnOp.Deref } => e.Type.Unqualified is not CType.Array && IsZeroSize(e.Type),
        TupleIndex ti => !_target.StoresTupleElement(ti.Element),
        _ => false,
    };

    /// <summary>Whether evaluating <paramref name="e"/> can do anything but give a value: an aggregate of pure values
    /// does not.</summary>
    private static bool HasEffect(CExpr e) => e switch
    {
        StructInit si => si.Members.Any(m => HasEffect(m.Value)),
        ArrayValue av => av.Elems.Any(HasEffect),
        StackArray sa => sa.Elems.Any(HasEffect),
        _ => !IsPure(e),
    };

    /// <summary>Whether <paramref name="m"/> is the payload of a value optional (zig's <c>.?</c>).</summary>
    private static bool IsOptionalValue(Member m) => m.Field == "Value" && m.Base.Type.Unqualified is CType.Optional;

    /// <summary>The parts of an access to a value of size zero that have to be evaluated all the same: its base and index,
    /// when they do anything.</summary>
    private static List<CExpr> AccessEffects(CExpr e)
    {
        var effects = new List<CExpr>();
        Collect(e);
        return effects;

        void Collect(CExpr x)
        {
            switch (x)
            {
                case Paren p: Collect(p.Inner); break;
                case Cast c: Collect(c.Operand); break;
                case SliceNew sn: Collect(sn.Ptr); Collect(sn.Len); break;
                // An optional's `.?` panics on null, so it stays, though its value takes no room.
                case Member m when IsOptionalValue(m): effects.Add(m); break;
                case Member m: Collect(m.Base); break;
                case TupleIndex ti: Collect(ti.Tuple); break;
                case Index ix: Collect(ix.Base); Collect(ix.Idx); break;
                case Unary { Op: UnOp.Deref or UnOp.AddrOf } u: Collect(u.Operand); break;
                default:
                    if (HasEffect(x)) { effects.Add(x); }
                    break;
            }
        }
    }

    /// <summary><paramref name="address"/>, already a pointer to <paramref name="element"/>, at the pointer type <paramref name="cs"/>.</summary>
    private string CastAddress(string cs, CType element, string address)
        => cs == Cs(element) + "*" ? address : $"({cs}){address}";

    /// <summary>A <c>ZigMem</c> write over elements of size zero: the effects of its arguments, as statements of their
    /// own, and the call that stores nothing.</summary>
    private string ZeroSizeMemWrite(ZigMemCall call)
    {
        var effects = call.Args.SelectMany(AccessEffects).ToList();
        if (effects.Count > 0)
        {
            // Where no statement can precede it (a loop's continue expression), the effects stay in an expression.
            if (!_canHoist) { return $"_ = {UnitSequence(effects)}"; }
            LastAfterHoisting(new CommaOp([.. effects, new DefaultLit { Type = CType.Void }]) { Type = CType.Void });
        }
        return "ZigMem.Nothing()";
    }

    /// <summary>A read of a value of size zero: its default, after whatever reaching it does, at the read's own place in
    /// the expression. Hoisting that in front of the statement would run it before the operands to its left, whose order
    /// zig fixes.</summary>
    private (string, int) ZeroSizeRead(CExpr e)
    {
        var value = new DefaultLit { Type = e.Type };
        var effects = AccessEffects(e);
        if (effects.Count == 0) { return Render(value); }
        effects.Add(value);
        return (NoHoist(() => CommaValue(new CommaOp(effects) { Type = e.Type })), PPrimary);
    }

    /// <summary>A store to a value of size zero: nothing is stored, so only the value's own effects remain, after those of
    /// reaching the target.</summary>
    private (string, int) ZeroSizeStore(Assign store)
    {
        var effects = AccessEffects(store.Target);
        var value = store.Value;
        if (effects.Count > 0 && _canHoist)
        {
            effects.Add(value);
            value = LastAfterHoisting(new CommaOp(effects) { Type = value.Type });
        }
        else if (effects.Count > 0)
        {
            effects.Add(value);
            // A `void` value is no value to end on: it follows the others as a `Unit`.
            return (value.Type.Unqualified is CType.VoidType
                ? $"_ = {UnitSequence(effects)}"
                : $"_ = {CommaValue(new CommaOp(effects) { Type = value.Type })}", PAssign);
        }
        // A `void` call has no value to discard (CS8209): it is the statement itself.
        return PeelDiscard(value) is { Type.Unqualified: CType.VoidType } call && IsStmtExpr(call)
            ? (Expr(call), PPostfix)
            : ($"_ = {Sub(value, PAssign)}", PAssign);
    }

    /// <summary>The address of a value of size zero, which takes no room: the address its base has, plus the member's offset
    /// in the layout model (GH #483). An element or a pointee adds nothing to its base, one byte more being null.</summary>
    private string ZeroSizeAddress(CExpr place, CType pointer)
    {
        var cs = Cs(pointer);
        return Unparen(place) switch
        {
            Member m => CastAddress(cs, m.Type, FlexibleMemberAddress(m, m.Type.Unqualified as CType.Array ?? new CType.Array(m.Type, 0))),
            Index ix => $"({cs})({Sub(ix.Base, PAdd)} + {Sub(DecayEnum(ix.Idx), PMul)} * 0)",
            Unary { Op: UnOp.Deref } u => $"({cs}){Sub(u.Operand, PUnary)}",
            // A tuple that is itself left out is reached by its own address.
            TupleIndex ti when IsZeroSizeAccess(Unparen(ti.Tuple)) => ZeroSizeAddress(ti.Tuple, pointer),
            TupleIndex ti => $"({cs})&{BareLValue(ti.Tuple)}",
            var other => $"({cs})&{BareLValue(other)}",
        };
    }

    /// <summary>True when an lvalue's storage roots at a file-scope global / static
    /// local — a C# static field, hence a moveable variable whose address must go
    /// through <c>Unsafe.AsPointer</c> rather than a bare <c>&amp;</c> (CS0212). A
    /// member through a pointer (<c>p-&gt;f</c>) or a pointer deref roots at the
    /// pointee, not at the field, so those stay a plain <c>&amp;</c>.</summary>
    private static bool RootsAtGlobal(CExpr e) => e switch
    {
        VarRef v => v.Sym.IsGlobal,
        Paren p => RootsAtGlobal(p.Inner),
        Member { Arrow: false } m => RootsAtGlobal(m.Base),
        TupleIndex t => RootsAtGlobal(t.Tuple),
        _ => false,
    };

    /// <summary>The C# backend's decision to store a pointer/fn-ptr-typed
    /// <em>global</em> as an <c>nint</c> field: when its address is taken (the abstract
    /// <see cref="Symbol.AddressTaken"/> fact), a pointer T can't be the type arg of
    /// Unsafe.AsPointer / Volatile.* (CS0306) nor have a bare <c>&amp;</c> of a moveable
    /// static field (CS0212), so the slot is an <c>nint</c>. The <see cref="Symbol.IsGlobal"/>
    /// guard scopes this to file-scope/function-static fields: locals are emitted as real
    /// pointers (no moveable-field/Unsafe constraints apply), so an address-taken local —
    /// which now also carries the neutral fact — must NOT be reinterpreted as <c>nint</c>.
    /// In an object, a pointer global with external linkage is always an <c>nint</c> slot:
    /// whether some unit takes its address (genobject.c's <c>&amp;PyExc_GeneratorExit</c>, a
    /// global exceptions.c defines) is a whole-program fact no one object knows, and every
    /// object must agree on the field's type.</summary>
    private bool NintStorage(Symbol s) => s is { IsGlobal: true, Kind: SymKind.Var } && s.Type.IsPointerLowered
        && (s.AddressTaken || _module is { IsObject: true } && !s.IsTuLocal && !s.FromSystemHeader);

    /// <summary>The text of a pointer value stored into an <c>nint</c> slot. A function designator
    /// renders as a method group, which converts only to a function-pointer type (CS8812), so it
    /// goes through its own first (myreadline.c's <c>PyOS_ReadlineFunctionPointer =
    /// PyOS_StdioReadline</c>).</summary>
    private string NintValue(string text, CExpr value)
        => IsFunctionDesignator(value) ? $"(nint)({Cs(value.Type.Unqualified)})({text})" : $"(nint)({text})";

    /// <summary>True when an lvalue is a pointer whose backing field codegen
    /// declared as <c>nint</c>, a global's or the element's of a tuple; such a slot is reinterpreted directly, not through
    /// its address.</summary>
    private bool StoredAsNint(CExpr e) => e switch
    {
        VarRef v => NintStorage(v.Sym),
        TupleIndex t => t.Element.IsPointerLowered,
        Paren p => StoredAsNint(p.Inner),
        _ => false,
    };

    /// <summary>The bare (un-fenced) C# text of an lvalue — for an assignment
    /// target, an <c>&amp;</c> operand, or the <c>ref</c> argument of
    /// Volatile.Read/Write, where the volatile-read wrap must NOT be applied.</summary>
    private string BareLValue(CExpr e) => e switch
    {
        Paren p => BareLValue(p.Inner),
        VarRef v => GlobalName(v.Sym),
        Member m => $"{MemberBaseText(m)}{(m.Arrow ? "->" : ".")}{DotCC.EmitHelpers.Id(m.Field)}",
        Index ix => $"{Sub(ix.Base, PPostfix)}[{Expr(Promoted(DecayEnum(ix.Idx)))}]",
        Unary { Op: UnOp.Deref } u => $"*{Sub(u.Operand, PUnary)}",
        TupleIndex ti => TupleField(ti),
        _ => Expr(e),
    };

    /// <summary>The <c>ValueTuple</c> field that holds the element <paramref name="ti"/> names, of the object
    /// <paramref name="held"/> when that is not the tuple itself.</summary>
    private string TupleField(TupleIndex ti, string? held = null)
    {
        var field = new StringBuilder(held ?? Sub(ti.Tuple, PPostfix));
        // The elements of size zero before this one are not stored.
        var at = ti.Tuple.Type.Unqualified is CType.Tuple holder ? holder.Elements.Take(ti.Index).Count(_target.StoresTupleElement) : ti.Index;
        while (at >= 7) { field.Append(".Rest"); at -= 7; }
        return field.Append(".Item").Append(at + 1).ToString();
    }

    // Global field names shadowed by an emitted TYPE name — C keeps tags and
    // ordinary identifiers in separate namespaces (`enum sexp_number_types` +
    // `static int sexp_number_types[]` coexist; chibi bignum.c), but in C# the
    // unqualified name resolves to the type (CS0119). Qualifying the field
    // restores the ordinary-namespace reading.
    private HashSet<string> _typeShadowedGlobals = new(StringComparer.Ordinal);

    /// <summary>The spelling of a variable reference: the bare TargetName, or
    /// <c>DotCcGlobals.</c>-qualified when an emitted type name shadows it.</summary>
    private string GlobalName(Symbol s)
    {
        if (s.IsGlobal && _module is { } unit && unit.ConstStatics.Contains(s)) { _namedConstStatics.Add(s); }
        return s.IsGlobal && _typeShadowedGlobals.Contains(s.TargetName)
            ? "DotCcGlobals." + s.TargetName
            : s.TargetName;
    }

    /// <summary>The constant statics (<see cref="IrModule.ConstStatics"/>) the emitted text names so far.</summary>
    private readonly HashSet<Symbol> _namedConstStatics = new(ReferenceEqualityComparer.Instance);

    /// <summary>Render <paramref name="value"/> for storage into a
    /// <paramref name="target"/>-typed sink, inserting any cast C# needs.</summary>
    private string Coerced(CExpr value, CType target) =>
        TryCoerceCast(value, target, out var t) ? t : Expr(value);

    /// <summary>
    /// The argument list of a call through a function pointer. With the pointer's
    /// parameter types known (<see cref="IndirectCall.ParamTypes"/>, set by the C
    /// binder) each fixed argument coerces to its parameter exactly as at a direct
    /// call (<see cref="CallText"/>): the null pointer constant <c>0</c> becomes
    /// <c>null</c>, an integer stores into an enum, and a variadic-tail argument
    /// takes the default promotions. Without them (the Zig front end) the arguments
    /// render as lowered. A zig <c>void</c> argument is erased either way.
    /// </summary>
    private string IndirectCallArgs(IndirectCall ic)
    {
        var parts = new List<string>(ic.Args.Count);
        for (var i = 0; i < ic.Args.Count; i++)
        {
            var arg = ic.Args[i];
            var trap = IsUnreachableCall(arg);   // a `void` call that stands for a value: not an erased argument
            if (IsVoidParam(arg.Type) && !trap) { continue; }
            // The zig front end names no parameter types; an `unreachable` argument takes them from the pointer's own.
            var paramTypes = ic.ParamTypes ?? (trap && ic.Callee.Type.Unqualified is CType.Func signature ? signature.Params : null);
            if (paramTypes is not { } pts)
            {
                parts.Add(Sub(arg, PAssign));
                continue;
            }
            if (i < pts.Count && IsVoidParam(pts[i])) { continue; }
            parts.Add(i < pts.Count ? CoercedArg(arg, pts[i]) : Sub(DecayEnum(arg), PAssign));
        }
        return string.Join(", ", parts);
    }

    /// <summary>An expression with its redundant parentheses peeled.</summary>
    private static CExpr Unparen(CExpr e) => e is Paren p ? Unparen(p.Inner) : e;

    /// <summary>A function named as a value (<c>f</c> or <c>&amp;f</c>, parenthesized or not), which
    /// renders as a method group: a comparison pins it to its own function-pointer type
    /// (<c>tp-&gt;tp_iternext != &amp;_PyObject_NextNotImplemented</c>).</summary>
    private static bool IsFunctionDesignator(CExpr e) => e switch
    {
        VarRef { Sym.Kind: SymKind.Func } => true,
        Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } } => true,
        Paren p => IsFunctionDesignator(p.Inner),
        _ => false,
    };

    /// <summary>A typed null pointer, parenthesized or not (NULL is <c>((void *)0)</c>).</summary>
    private static bool IsNullPtr(CExpr e) => e switch
    {
        NullPtr => true,
        Paren p => IsNullPtr(p.Inner),
        _ => false,
    };

    /// <summary>True when a value of type <paramref name="t"/> crosses a C calling convention
    /// boundary as it is, so an <c>[UnmanagedCallersOnly]</c> export can take or return one: a
    /// scalar, pointer, function pointer or enum, or an aggregate the program lays out (its own
    /// structs and the runtime-owned ones). A name no aggregate registry defines is one the
    /// runtime supplies as a managed type (<c>va_list</c>, a cursor over an argument array), which
    /// has no native form.</summary>
    private bool HasNativeForm(CType t) => t.Unqualified switch
    {
        CType.Named n => _laidOutTypes.Contains(n.Name),
        _ => true,
    };

    /// <summary>The aggregates and enums the unit defines, runtime-owned ones included (see
    /// <see cref="HasNativeForm"/>).</summary>
    private HashSet<string> _laidOutTypes = new(StringComparer.Ordinal);

    /// <summary>True when <paramref name="value"/> is a C-convention function pointer (a
    /// <c>dlsym</c> result, <see cref="CType.Func.IsNativeCallConv"/>) converted to a managed
    /// one.</summary>
    private static bool IsNativeToManagedFnPtr(CType target, CExpr value) =>
        target.Unqualified is CType.Func { IsNativeCallConv: false }
        && value.Type?.Unqualified is CType.Func { IsNativeCallConv: true };

    /// <summary>Render the conversion of the function pointer <paramref name="value"/> to the
    /// function pointer type <paramref name="target"/>. A C-convention pointer converted to a
    /// managed one goes through <c>Libc.ManagedEntry</c>: when <c>dlsym</c> found it in a .NET
    /// assembly, it is an <c>[UnmanagedCallersOnly]</c> wrapper, which a managed call cannot
    /// reach, so the conversion yields the managed function it wraps (CPython's
    /// <c>(dl_funcptr)dlsym(…)</c>, later called as a <c>PyModInitFunction</c>).</summary>
    private string FnPtrConversion(CType target, CExpr value) =>
        IsNativeToManagedFnPtr(target, value)
            ? $"({Cs(target)})Libc.ManagedEntry((void*)({Expr(value)}))"
            : $"({Cs(target)})({Expr(value)})";

    /// <summary>Coerce a call argument to its parameter type, falling back to the
    /// argument rendered at assignment precedence (so a bare comma operator can't
    /// be misread as an argument separator).</summary>
    private string CoercedArg(CExpr value, CType target) =>
        TryCoerceCast(value, target, out var t) ? t : Sub(value, PAssign);

    /// <summary>True (with the coerced text) when storing <paramref name="value"/>
    /// into <paramref name="target"/> needs an explicit C# cast C performs
    /// implicitly; false when the value stores as-is.</summary>
    private bool TryCoerceCast(CExpr value, CType target, out string text)
    {
        text = "";
        var tgt = target.Unqualified;
        var src = value.Type.Unqualified;

        // zig's `unreachable` where C# takes no throw expression (a call argument, a struct field initializer): a
        // conditional whose other arm gives it the target's type, a pointer included.
        if (IsUnreachableCall(value) && tgt is not CType.VoidType)
        {
            text = $"(true ? {UnreachableThrow(value)} : default({Cs(tgt)}))";
            return true;
        }

        // A `void` value is the value of a `?void` (whose payload is the runtime's Unit), and C# has none for it (GH #483).
        if (tgt is CType.Optional { Inner.Unqualified: CType.VoidType or CType.Named { Name: IrModule.UnitName } }
            && src is CType.VoidType)
        {
            text = AsUnit(value);
            return true;
        }

        // C's null pointer constant — an integer constant 0 — becomes C# `null`
        // where a POINTER is expected (C# won't convert int 0 to a pointer).
        // A function pointer (bare CType.Func — lowered delegate*) is a pointer
        // for this purpose too: chibi's opcode tables store NULL handlers.
        // A typed null pointer (NULL, C23 nullptr) is `null` in every pointer sink too.
        if (tgt is CType.Pointer or CType.Func && (IsNullPtr(value) || TryConstInt(value, out var z) && z == 0))
        {
            text = "null";
            return true;
        }
        // Enum sink: C lets an integer (or a different enum) store into an enum
        // freely; C# needs the cast explicit — `(EnumName)(value)`. A value already
        // of the same enum stores as-is.
        if (tgt is CType.Enum te && Cs(src) != Cs(te) && (src.IsArithmetic || src is CType.Enum))
        {
            text = $"({Cs(te)})({Sub(value, PUnary)})";
            return true;
        }
        // Enum source into any other arithmetic sink: C# converts no enum implicitly, so it is its underlying
        // integer first, and that is stored as it always is (`double d = c;`, `_Bool b = c;`).
        if (src is CType.Enum && tgt is not CType.Enum && tgt.IsArithmetic)
        {
            text = CoercedArg(DecayEnum(value), target);
            return true;
        }
        // A function stored into an object pointer (CPython's `{Py_tp_new, abc_new}` into a
        // `void *pfunc` slot): POSIX's function-to-`void*` conversion, which C compilers do
        // implicitly. C# converts a method group only to a function-pointer type, so the
        // value goes through its own first, as an explicit `(void*)f` renders.
        if (tgt is CType.Pointer && src is CType.Func)
        {
            text = $"({Cs(tgt)})({Cs(src)}){Sub(value, PUnary)}";
            return true;
        }
        // A function pointer into one of another type (dynload_shlib.c stores a dlsym'd native
        // pointer into a `dl_funcptr`): C converts between function pointer types with a cast; the
        // value only ever travels, so C# gets the explicit pointer conversion.
        if (tgt is CType.Func && src is CType.Func && !IsFunctionDesignator(value) && Cs(tgt) != Cs(src))
        {
            text = FnPtrConversion(tgt, value);
            return true;
        }
        // void* into a function pointer (CPython's `freefunc f = PyType_GetSlot(tp, Py_tp_free);`):
        // gcc converts it, warning only under -pedantic; C# needs the explicit pointer cast.
        if (tgt is CType.Func && src is CType.Pointer { Pointee: CType.VoidType })
        {
            text = $"({Cs(tgt)})({Expr(value)})";
            return true;
        }
        // void* → T* (e.g. malloc's result): C# makes T*→void* implicit but requires
        // the reverse cast explicitly. Skip void*→void* (same type).
        if (tgt is CType.Pointer && src is CType.Pointer { Pointee: CType.VoidType }
            && Cs(tgt) != Cs(src))
        {
            text = $"({Cs(tgt)})({Expr(value)})";
            return true;
        }
        // Float-involved narrowing C# won't do implicitly but C converts at any
        // store: double→float, floating→integer. Widenings (anything→double,
        // integer→float) stay implicit in C# and pass through.
        if (src is CType.Prim sp && tgt is CType.Prim tp && (!sp.Integer || !tp.Integer))
        {
            var s = Cs(src);
            var t2 = Cs(tgt);
            if (s == t2) { return false; }
            if (CsConvertsFreely(s, t2)) { return false; }
            text = $"({t2})({Expr(value)})";
            return true;
        }
        // Integer narrowing / sign change C# won't do implicitly.
        if (src is CType.Prim { Integer: true } && tgt is CType.Prim { Integer: true })
        {
            // A typed constant (zig's `@as(u8, 5)`) stores as the bare number wherever C# converts that.
            if (value is Cast { InRange: true, Operand: LitInt { Value: { } typed } number } && number.Type.Unqualified == CType.Int && ConstFitsTarget(typed, Cs(tgt)))
            {
                text = Expr(number);
                return true;
            }
            var s = Cs(src);
            var t2 = Cs(tgt);
            if (s == t2 || !IsIntegerCs(s) || !IsIntegerCs(t2)) { return false; }
            // A bare int constant that fits the target needs no cast (C#'s implicit
            // constant-expression conversion applies, but only from a literal int).
            if (value is LitInt { Value: { } cv } && s == "int" && ConstFitsTarget(cv, t2))
            {
                return false;
            }
            if (CsImplicitInt(s, t2)) { return false; }   // C# widens for free
            // -Wconversion: a genuine width narrowing (wider→narrower) may lose data.
            // A same-width sign change is -Wsign-conversion (out of scope), not flagged.
            if (_convGate != null && IntWidth(t2) is int tw && IntWidth(s) is int sw && tw < sw)
            {
                _convGate.Narrowing(s, t2, _currentFnName, value.Pos.Line);
            }
            value = Promoted(value);
            var cast = $"({t2})({Expr(value)})";
            // An out-of-range CONSTANT cast is CS0221 unless wrapped in unchecked. As RenderCast and CoercionCast rule, a constant
            // EXPRESSION not proven to fit is wrapped too: `unsigned char b = 250u + 10u;` is 260, C's 4, and C# rejected it.
            if (IsConstExpr(value) && (HasPromotingUnary(value) || !ConstProvenToFit(value, t2)))
            {
                cast = $"unchecked({cast})";
            }
            text = cast;
            return true;
        }
        return false;
    }

    private static bool IsIntegerCs(string t) => IntWidth(t) is not null;

    // Byte width of a lowered C# integer type (LP64 — long/pointer = 8). C# `char`
    // (the lowering of C11 char16_t) is a 16-bit numeric type — without it here the
    // coercion machinery treats a char-typed sink as non-integer and SILENTLY DROPS
    // the narrowing cast (CS0266 at C# compile time).
    private static int? IntWidth(string t) => t switch
    {
        "byte" or "sbyte" => 1,
        "short" or "ushort" or "char" => 2,
        "int" or "uint" => 4,
        "long" or "ulong" or "nint" or "nuint" => 8,
        // 128-bit (C __int128 / Zig i128|u128). Without these the coercion machinery treats a
        // 128-bit sink as non-integer and silently drops the narrowing cast (CS0266), same as char.
        "System.Int128" or "System.UInt128" => 16,
        _ => null,
    };

    // Whether an integer CONSTANT fits the target type's range (C#'s implicit
    // constant-expression conversion accepts these with no cast).
    private static bool ConstFitsTarget(long v, string tgt) => tgt switch
    {
        "byte" => v >= 0 && v <= 255,
        "sbyte" => v >= -128 && v <= 127,
        "short" => v >= -32768 && v <= 32767,
        "ushort" => v >= 0 && v <= 65535,
        // NOTE: C# `char` is intentionally ABSENT — unlike byte/short/ushort, C#
        // has NO implicit int-constant→char conversion (§10.2.11 omits char), so a
        // constant stored into a char16_t sink still needs an explicit (char) cast.
        "int" or "nint" => v >= int.MinValue && v <= int.MaxValue,
        "long" => true,
        "uint" => v >= 0 && v <= uint.MaxValue,
        "ulong" or "nuint" => v >= 0,
        _ => false,
    };

    // True when C# IMPLICITLY converts integer `src` to `tgt`: an unsigned source
    // fits any strictly-wider type; a signed source fits only a strictly-wider
    // SIGNED type. Equal types are handled by the caller. Conservative — never
    // claims a conversion that doesn't exist (a false "no" is a harmless cast).
    private static bool CsImplicitInt(string src, string tgt)
    {
        if (IntWidth(src) is not int sw || IntWidth(tgt) is not int tw) { return false; }
        // C# never implicitly converts a (non-constant) integer TO `char`, so a store
        // into a char16_t sink always needs an explicit cast. (Treating `char` as a
        // plain unsigned source below may emit a harmless redundant `(ushort)` for the
        // genuinely-implicit `char → ushort` — accepted, see the plan's honest limits.)
        if (tgt is "char") { return false; }
        var srcUnsigned = src is "byte" or "ushort" or "uint" or "ulong" or "nuint" or "char" or "System.UInt128";
        var tgtUnsigned = tgt is "byte" or "ushort" or "uint" or "ulong" or "nuint" or "System.UInt128";
        return srcUnsigned ? tw > sw : (!tgtUnsigned && tw > sw);
    }

    /// <summary>Whether C# implicitly converts a value of the arithmetic type <paramref name="src"/> to
    /// <paramref name="tgt"/>: an integer to a wider one (<see cref="CsImplicitInt"/>), and any of them to a wider
    /// floating type.</summary>
    private static bool CsConvertsFreely(string src, string tgt) =>
        CsImplicitInt(src, tgt)
        || tgt == "double" && (src == "float" || IsIntegerCs(src))
        || tgt == "float" && IsIntegerCs(src);

    // Fold a simple integer-constant expression (literal, parens, unary +/-/~) so a
    // store coercion can range-check it for the unchecked / null-pointer rules.
    private static bool TryConstInt(CExpr e, out long v)
    {
        switch (e)
        {
            case LitInt { Value: { } lv }: v = lv; return true;
            case EnumConstRef ec: v = ec.Sym.ConstValue; return true;
            case Paren p: return TryConstInt(p.Inner, out v);
            case ComptimeFold { Resolved: { } r }: return TryConstInt(r, out v);
            case Unary u when TryConstInt(u.Operand, out var ov):
                switch (u.Op)
                {
                    case UnOp.Neg: v = -ov; return true;
                    case UnOp.Plus: v = ov; return true;
                    case UnOp.BitNot: v = ~ov; return true;
                }
                break;
        }
        v = 0;
        return false;
    }

    /// <summary>True when a constant expression's value is known and fits the C# integer type <paramref name="target"/>, so a
    /// cast of it to that type needs no <c>unchecked</c> (C# rejects only an out-of-range CONSTANT conversion, CS0221).</summary>
    private bool ConstProvenToFit(CExpr e, string target) =>
        (TryConstInt(e, out var k) || TryConstIntExact(e, out k)) && ConstFitsTarget(k, target);

    /// <summary>Fold an integer constant expression over <c>+ - * / % &amp; | ^</c> when every value along the way, each
    /// operand included, fits the C type of the node computing it: then neither C nor C# wraps anywhere and both compute this
    /// exact value, so <c>return (byte)(21 * 2);</c> stays bare. Anything not so proven (a wrap such as <c>0u - 1u</c>, a
    /// division by zero, a shift, a non-integer node) is false, and the caller wraps the cast in <c>unchecked</c>.</summary>
    private bool TryConstIntExact(CExpr e, out long v)
    {
        v = 0;
        Int128 r;
        switch (e)
        {
            case Paren p: return TryConstIntExact(p.Inner, out v);
            case ComptimeFold { Resolved: { } resolved }: return TryConstIntExact(resolved, out v);
            // An enum member is its value; the C# enum type has no integer range to check it against.
            case EnumConstRef ec: v = ec.Sym.ConstValue; return true;
            case LitInt { Value: { } lv }: r = lv; break;
            case SizeOfExpr so when ConstantSizeOf(so.Of) is { } size: r = size; break;
            case Unary { Op: UnOp.Plus or UnOp.Neg } u when TryConstIntExact(u.Operand, out var ov):
                r = u.Op == UnOp.Neg ? -(Int128)ov : ov;
                break;
            case Cast c when TryConstIntExact(c.Operand, out var cv): r = cv; break;
            case Binary b when TryConstIntExact(b.Left, out var l) && TryConstIntExact(b.Right, out var rv)
                               && FitsConstType(l, b.Type) && FitsConstType(rv, b.Type):
                switch (b.Op)
                {
                    case BinOp.Add: r = (Int128)l + rv; break;
                    case BinOp.Sub: r = (Int128)l - rv; break;
                    case BinOp.Mul: r = (Int128)l * rv; break;
                    case BinOp.Div when rv != 0: r = (Int128)l / rv; break;
                    case BinOp.Mod when rv != 0: r = (Int128)l % rv; break;
                    case BinOp.BitAnd: r = (Int128)l & rv; break;
                    case BinOp.BitOr: r = (Int128)l | rv; break;
                    case BinOp.BitXor: r = (Int128)l ^ rv; break;
                    default: return false;
                }
                break;
            default: return false;
        }
        if (r < long.MinValue || r > long.MaxValue || !FitsConstType(r, e.Type)) { return false; }
        v = (long)r;
        return true;
    }

    /// <summary>True when <paramref name="r"/> fits the lowered C# integer type of <paramref name="t"/>: the
    /// <see cref="ConstFitsTarget"/> ranges, plus the 128-bit carriers (zig's comptime arithmetic runs in
    /// <c>System.Int128</c>).</summary>
    private bool FitsConstType(Int128 r, CType t) => Cs(t) switch
    {
        "System.Int128" => true,
        "System.UInt128" => r >= 0,
        var cs => r >= long.MinValue && r <= long.MaxValue && ConstFitsTarget((long)r, cs),
    };

    /// <summary>Render one <c>case</c> value. C requires an integer constant
    /// expression, but chibi spells immediates through pointer-cast macros
    /// (<c>case (sexp_uint_t)SEXP_VOID:</c> with <c>SEXP_VOID =
    /// ((sexp)((2&lt;&lt;8)+62))</c>) — rendered literally, the pointer cast is
    /// non-constant C# (CS9135). When the expression contains a pointer cast,
    /// fold it to its value (a pointer cast is value-preserving; an integer
    /// cast truncates to its width) and emit the literal instead.</summary>
    private string CaseValue(CExpr ce, CType subject)
    {
        if (ContainsPointerCast(ce) && FoldConst(ce, out var v))
        {
            var st = subject.Unqualified is CType.Prim { Integer: true } sp ? Cs(sp) : "long";
            return $"unchecked(({st})({v.ToString(System.Globalization.CultureInfo.InvariantCulture)}))";
        }
        return Expr(DecayEnum(ce));
    }

    private static bool ContainsPointerCast(CExpr e) => e switch
    {
        Cast c => c.Target.Unqualified is CType.Pointer || ContainsPointerCast(c.Operand),
        Paren p => ContainsPointerCast(p.Inner),
        Unary u => ContainsPointerCast(u.Operand),
        Binary b => ContainsPointerCast(b.Left) || ContainsPointerCast(b.Right),
        _ => false,
    };

    /// <summary>Full constant fold over the case-label grammar (literals, enum
    /// constants, unary <c>+ - ~</c>, the binary integer operators, casts) —
    /// wider than <see cref="TryConstInt"/>, which deliberately stays cast-opaque
    /// for the range-check rules.</summary>
    private static bool FoldConst(CExpr e, out long v)
    {
        switch (e)
        {
            case LitInt { Value: { } lv }: v = lv; return true;
            case EnumConstRef ec: v = ec.Sym.ConstValue; return true;
            case SizeOfExpr so when ConstantSizeOf(so.Of) is { } size: v = size; return true;
            case Paren p: return FoldConst(p.Inner, out v);
            case ComptimeFold { Resolved: { } r }: return FoldConst(r, out v);
            case Cast c when FoldConst(c.Operand, out v):
                if (c.Target.Unqualified is CType.Prim { Integer: true } tp) { v = unchecked((long)tp.Wrap(v)); }
                return true; // pointer (and other reinterpret) casts preserve the value
            case Unary u when FoldConst(u.Operand, out v):
                switch (u.Op)
                {
                    case UnOp.Neg: v = -v; return true;
                    case UnOp.Plus: return true;
                    case UnOp.BitNot: v = ~v; return true;
                }
                break;
            case Binary b when FoldConst(b.Left, out var l) && FoldConst(b.Right, out var r):
                switch (b.Op)
                {
                    case BinOp.Add: v = l + r; return true;
                    case BinOp.Sub: v = l - r; return true;
                    case BinOp.Mul: v = l * r; return true;
                    case BinOp.Div when r != 0: v = l / r; return true;
                    case BinOp.Mod when r != 0: v = l % r; return true;
                    case BinOp.Shl: v = l << (int)r; return true;
                    case BinOp.Shr: v = l >> (int)r; return true;
                    case BinOp.BitAnd: v = l & r; return true;
                    case BinOp.BitOr: v = l | r; return true;
                    case BinOp.BitXor: v = l ^ r; return true;
                }
                break;
        }
        v = 0;
        return false;
    }

    /// <summary>The size of a type whose C# <c>sizeof</c> is a C# CONSTANT (an arithmetic or enum type, or an array of
    /// them), or null: a pointer's or a struct's is computed at run time. The C# compiler folds arithmetic over a
    /// constant one in checked mode, so <c>sizeof x - 8</c> has to be seen as the constant it is.</summary>
    private static long? ConstantSizeOf(CType t) => t.Unqualified switch
    {
        CType.Prim { IsComptimeInt: false } p => p.SizeOf,
        CType.Enum e => e.SizeOf,
        CType.Array { Slots: { } n } a when ConstantSizeOf(a.Element) is { } element => n * element,
        _ => null,
    };

    /// <summary>Render a declaration in statement position: its variables in order, neighbours of one C# type in one C#
    /// declaration (<c>int a = 0, b = 1;</c>). C's <c>int *a, b;</c> takes two, since <c>int* a, b</c> makes both pointers
    /// in C#. So does a variable whose initializer hoists statements: they run after the initializers before it (C11 6.8p4).
    /// C23's <c>[[maybe_unused]]</c> brackets the variables, not the hoisted statements, with a suppression of CS0168
    /// (declared, never used) and CS0219 (assigned, never used).</summary>
    private void EmitDeclStmt(StringBuilder sb, DeclStmt d, string pad)
    {
        var type = "";
        var variables = new List<string>();
        void Declare()
        {
            if (variables.Count == 0) { return; }
            if (d.MaybeUnused) { sb.Append(pad).Append("#pragma warning disable CS0168, CS0219 // C23 maybe_unused\n"); }
            sb.Append(pad).Append($"{type} {string.Join(", ", variables)};\n");
            if (d.MaybeUnused) { sb.Append(pad).Append("#pragma warning restore CS0168, CS0219\n"); }
            variables.Clear();
        }
        foreach (var v in d.Decls)
        {
            var prev = _canHoist;
            _canHoist = true;
            var text = Declarator(v);
            _canHoist = prev;
            var cs = Cs(v.Sym.Type);
            if (cs != type || _pending.Count > 0)
            {
                Declare();
                FlushPending(sb, pad);
                type = cs;
            }
            variables.Add(text);
        }
        Declare();
    }

    /// <summary>A variable of a C# declaration, with its initializer; <c>default</c> when C leaves it indeterminate, as C#
    /// wants every variable assigned before it is read.</summary>
    private string Declarator(LocalDecl v)
        => $"{v.Sym.TargetName} = {(v.Init is { } init ? Coerced(init, v.Sym.Type) : "default")}";

    /// <summary>Whether a C# <c>for</c> can hold C's first clause: an expression, or a declaration of variables that all have
    /// one C# type. An array has storage besides its pointer, and <c>char *s, c</c> has two types.</summary>
    private bool FitsForClause(CStmt first) => first switch
    {
        ExprStmt => true,
        DeclStmt d => d.Decls.Select(v => Cs(v.Sym.Type)).Distinct().Count() < 2,
        _ => false,
    };

    // ---- expressions -----------------------------------------------------
    //
    // Precedence-driven printing (NOT paren-wrap-then-strip — that was string
    // surgery on emitted text, the very coupling the IR exists to remove). Each
    // node reports the precedence of its result via Render(); a child is
    // parenthesized only when the surrounding context binds tighter than the
    // child's own operator. So a statement-position expression renders with no
    // spurious outer parens (`i++`, not `(i++)`) and nothing ever needs stripping.

    // C operator precedences, higher = binds tighter. Match C's table so the
    // emitted C# groups exactly as the C source did.
    private const int PComma = 1, PAssign = 2, PCond = 3, PLogOr = 4, PLogAnd = 5,
        PBitOr = 6, PBitXor = 7, PBitAnd = 8, PEq = 9, PRel = 10, PShift = 11,
        PAdd = 12, PMul = 13, PUnary = 14, PPostfix = 15, PPrimary = 16;

    /// <summary>Render <paramref name="e"/> for top-level (statement) position —
    /// no outer parens.</summary>
    private string Expr(CExpr e) => Render(e).Text;

    /// <summary>Render an expression that stands for its effect, its value unread: a statement, or an operand of a
    /// <c>for</c> header's comma list. C# takes neither in parentheses.</summary>
    private string Effect(CExpr e) => PeelDiscard(e) switch
    {
        CommaSeq cs => string.Join(", ", cs.Items.Select(Effect)),
        var store when CutByStore(store) is not null => RenderNode(store).Text,
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } step when StepsByAssignment(step.Operand)
            => RenderNode(SteppingAssign(step)).Text,
        var other => Sub(other, PAssign),
    };

    /// <summary>Render <paramref name="e"/> as a sub-expression that must bind at
    /// least as tightly as <paramref name="minPrec"/>; wrap it in parens only when
    /// it doesn't.</summary>
    private string Sub(CExpr e, int minPrec)
    {
        var (text, prec) = Render(e);
        return prec < minPrec ? $"({text})" : text;
    }

    /// <summary>Render an expression to (text, precedence-of-result). The text
    /// carries NO redundant outer parens; callers add them via <see cref="Sub"/>
    /// when their context needs them.</summary>
    private (string Text, int Prec) Render(CExpr e) => CutByStore(e) is var (field, width)
        ? (BitFieldValue(field, width, RenderNode(e).Text), PUnary)
        : RenderNode(e);

    /// <summary><see cref="Render"/> without the cut a store to a bit-field makes (<see cref="CutByStore"/>): the C#
    /// expression that makes the store.</summary>
    private (string Text, int Prec) RenderNode(CExpr e)
    {
        switch (e)
        {
            case LitInt i: return (_target.RenderIntLit(i), PPrimary);
            case LitBool b: return (b.Value ? "true" : "false", PPrimary);
            case LitFloat f: return (_target.RenderFloatLit(f), PPrimary);
            case LitStr s: return (DotCC.EmitHelpers.EncodeStringLiteral(s.Segments), PPrimary);
            case LitU16Str s: return (DotCC.EmitHelpers.EncodeU16StringLiteral(s.Segments), PPrimary);
            case LitU32Str s: return (DotCC.EmitHelpers.EncodeU32StringLiteral(s.Segments), PPrimary);
            case NullPtr: return ("null", PPrimary);
            // A `comptime EXPR` (Milestone T) is resolved to a literal before emit — render that.
            case ComptimeFold cf: return Render(cf.Resolved
                ?? throw new IrUnsupportedException("an unresolved comptime fold reached the backend"));
            // Zig `a orelse b` over a value optional (`T?`) → C#'s `??` (single-eval left,
            // lazy right). The right is coerced to the payload type so `maybe_u8 orelse 0`
            // is `a ?? (byte)0`, not a `byte?`/`int` mismatch. Parenthesized → safe anywhere.
            case NullCoalesce nc:
            {
                var left = Sub(nc.Left, IsZeroOptional(nc.Left.Type) ? PPostfix : PUnary);
                return (Coalesced(left, ((CType.Optional)nc.Left.Type.Unqualified).Inner, nc.Right, nc.Type), PPrimary);
            }
            // Zig error unions (Milestone B2). `return e;` in a `!T` fn → ErrUnion<P>.Ok(e);
            // a `!void` success carries no payload (`return;` / fall-off) → Ok(default). The
            // payload type rides on the node's CType.ErrorUnion, so the backend reads it back.
            case ErrUnionOk ok:
            {
                var eu = (CType.ErrorUnion)ok.Type;
                var arg = ok.Payload is null ? "default"
                        : eu.Payload is CType.VoidType ? AsUnit(ok.Payload)
                        : ErrPayloadStand(ok.Payload, eu.Payload);
                return ($"{_target.ErrorUnionName(eu.Payload)}.Ok({arg})", PPrimary);
            }
            // `return error.Foo;` → ErrUnion<P>.Err(code) (code from the flat global set).
            case ErrUnionErr err:
            {
                var eu = (CType.ErrorUnion)err.Type;
                return ($"{_target.ErrorUnionName(eu.Payload)}.Err({Expr(err.Code)})", PPrimary);
            }
            // `try e` → ErrUnion.Try(e): the payload on success, else throw ZigErrorReturn
            // (caught at the enclosing `!T` function's emitted try/catch boundary — see Func).
            case ZigTry t:
                return ErrPayloadRead($"ErrUnion.Try({Expr(t.Inner)})", (CType.ErrorUnion)t.Inner.Type.Unqualified);
            // `u catch fallback` → ErrUnion.Catch<P>(u, fallback): the payload on success,
            // else the (side-effect-free) fallback. The type argument is explicit so a fitting
            // constant fallback (`f() catch 0`) converts to the payload implicitly — otherwise
            // C# infers T from both args and a bare `0` (int) clashes with the union's payload.
            case ZigCatch c:
            {
                // A pointer is caught as the `nint` word standing for it (GH #482). An array's catch never comes here: the
                // front end copies the fallback into a union of its own and reads that.
                if (c.Union.Type.Unqualified is CType.ErrorUnion { Payload.Unqualified: CType.Pointer or CType.Func } words)
                {
                    return ErrPayloadRead($"ErrUnion.Catch<nint>({Expr(c.Union)}, {StandWord(c.Fallback, c.Type)})", words);
                }
                // Where the whole is an optional, or another number or slice than the payload, the payload is an optional first.
                if (c.Union.Type.Unqualified is CType.ErrorUnion { Payload: var caught and not CType.VoidType } && Cs(caught) != Cs(c.Type))
                {
                    return (Coalesced($"ErrUnion.OrNull({Expr(c.Union)})", caught, c.Fallback, c.Type), PPrimary);
                }
                var cts = c.Type is CType.VoidType ? "Unit" : Cs(c.Type);
                return ($"ErrUnion.Catch<{cts}>({Expr(c.Union)}, {Coerced(c.Fallback, c.Type)})", PPrimary);
            }
            // A Zig slice fat pointer `{ ptr, len }` (Milestone E): array→slice coercion or
            // `a[lo..hi]` → new Slice<T>(ptr, len) (ConstSlice<T> for a `[]const T`). Len is
            // coerced to the ctor's `ulong`.
            case SliceNew sn:
            {
                // A slice of arrays or of pointers takes the target's own shape (CSharpTarget.SliceType, tasks #152 / #153).
                var data = CSharpTarget.SliceOfWords(sn.Element) ? $"(nint*){Sub(sn.Ptr, PUnary)}" : Expr(sn.Ptr);
                return ($"new {_target.SliceType(sn.Element.Unqualified, sn.Const)}({data}, {Coerced(sn.Len, CType.ULong)})", PPrimary);
            }
            // A Zig allocator `a.alloc(T, n)` (Milestone F). Receiver null → the DEVIRTUALIZED
            // C-heap default: a direct `ZigAlloc.AllocCHeap<T>(n, oom)` (→ Libc.malloc, no vtable).
            // Non-null → the indirect vtable dispatch via the runtime Allocator's `Alloc<T>`. The
            // count coerces to the helper's `ulong`.
            case AllocCall ac:
            {
                var elem = _target.TypeArgument(ac.Element);
                var n = Coerced(ac.Count, CType.ULong);
                var call = ac.FbaCtx is not null   // FBA-site devirt → direct FBA bump over &fba (Milestone U)
                    ? $"ZigAlloc.AllocFba<{elem}>({Expr(ac.FbaCtx)}, {n}, {ac.OomCode})"
                    : ac.Receiver is null
                        ? $"ZigAlloc.AllocCHeap<{elem}>({n}, {ac.OomCode})"
                        : $"{Sub(ac.Receiver, PPostfix)}.Alloc<{elem}>({n}, {ac.OomCode})";
                return (ViewErrSlice(call, ac.Element, ac.Type), PPostfix);
            }
            // A Zig allocator `a.free(slice)` (Milestone F). Receiver null → devirtualized direct
            // `ZigAlloc.FreeCHeap<T>(slice)` (→ Libc.free); non-null → indirect `recv.Free<T>(slice)`.
            case FreeCall fc:
            {
                var elem = _target.TypeArgument(fc.Element);
                var held = StandSliceArg(fc.SliceExpr, fc.Element);
                if (fc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.FreeFba<{elem}>({Expr(fc.FbaCtx)}, {held})", PPostfix);
                return fc.Receiver is null
                    ? ($"ZigAlloc.FreeCHeap<{elem}>({held})", PPostfix)
                    : ($"{Sub(fc.Receiver, PPostfix)}.Free<{elem}>({held})", PPostfix);
            }
            // A Zig allocator `a.create(T)` (Milestone U). Receiver null → the DEVIRTUALIZED
            // `ZigAlloc.CreateCHeap<T>(oom)` (→ Libc.malloc, no vtable); non-null → the indirect
            // `recv.Create<T>(oom)`. Returns `ErrUnion<nuint>`; the enclosing `try` casts the
            // unwrapped address back to `T*`.
            case CreateCall cc:
            {
                var elem = _target.TypeArgument(cc.Element);
                if (cc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.CreateFba<{elem}>({Expr(cc.FbaCtx)}, {cc.OomCode})", PPostfix);
                return cc.Receiver is null
                    ? ($"ZigAlloc.CreateCHeap<{elem}>({cc.OomCode})", PPostfix)
                    : ($"{Sub(cc.Receiver, PPostfix)}.Create<{elem}>({cc.OomCode})", PPostfix);
            }
            // A Zig allocator `a.destroy(p)` (Milestone U). Receiver null → devirtualized direct
            // `ZigAlloc.DestroyCHeap<T>(p)` (→ Libc.free); non-null → indirect `recv.Destroy<T>(p)`.
            case DestroyCall dc:
            {
                var elem = _target.TypeArgument(dc.Element);
                var object_ = _target.HasStandIn(dc.Element) ? $"({elem}*){Sub(dc.Ptr, PUnary)}" : Expr(dc.Ptr);
                if (dc.FbaCtx is not null)   // FBA-site devirt (Milestone U)
                    return ($"ZigAlloc.DestroyFba<{elem}>({Expr(dc.FbaCtx)}, {object_})", PPostfix);
                return dc.Receiver is null
                    ? ($"ZigAlloc.DestroyCHeap<{elem}>({object_})", PPostfix)
                    : ($"{Sub(dc.Receiver, PPostfix)}.Destroy<{elem}>({object_})", PPostfix);
            }
            // A Zig allocator `a.realloc(slice, n)` (Milestone U). FbaCtx → devirt FBA realloc;
            // Receiver null → devirt C-heap (direct Libc.realloc); non-null → indirect (emulated).
            case ReallocCall rc:
            {
                var elem = _target.TypeArgument(rc.Element);
                var held = StandSliceArg(rc.OldSlice, rc.Element);
                var n = Coerced(rc.NewCount, CType.ULong);
                var tail = rc.OomCode + TerminatorArg(rc.Terminated);
                var call = rc.FbaCtx is not null
                    ? $"ZigAlloc.ReallocFba<{elem}>({Expr(rc.FbaCtx)}, {held}, {n}, {tail})"
                    : rc.Receiver is null
                        ? $"ZigAlloc.ReallocCHeap<{elem}>({held}, {n}, {tail})"
                        : $"{Sub(rc.Receiver, PPostfix)}.Realloc<{elem}>({held}, {n}, {tail})";
                return (ViewErrSlice(call, rc.Element, rc.Type), PPostfix);
            }
            // A Zig allocator `a.resize(slice, n)` — an in-place resize (bool). FbaCtx → devirt FBA
            // resize; else the opaque vtable dispatch `recv.Resize<T>(slice, n)`. The lowering defers the
            // both-null C-heap-devirt case, so Receiver is non-null in the else fork (bound via pattern
            // to prove it to flow analysis rather than a null-forgiving `!`).
            case ResizeCall zc:
            {
                var elem = _target.TypeArgument(zc.Element);
                var held = StandSliceArg(zc.OldSlice, zc.Element);
                var n = Coerced(zc.NewCount, CType.ULong);
                if (zc.FbaCtx is { } fctx)
                    return ($"ZigAlloc.ResizeFba<{elem}>({Expr(fctx)}, {held}, {n}{TerminatorArg(zc.Terminated)})", PPostfix);
                if (zc.Receiver is not { } recv)
                    throw new IrUnsupportedException("zig allocator `.resize` reached the backend with no FBA context and no receiver");
                return ($"{Sub(recv, PPostfix)}.Resize<{elem}>({held}, {n}{TerminatorArg(zc.Terminated)})", PPostfix);
            }
            // A Zig allocator `a.remap(slice, n)` — resize-possibly-moving (?[]T). FbaCtx → devirt FBA
            // remap; else opaque vtable dispatch `recv.Remap<T>(slice, n)` → `Slice<T>?` (null = no remap).
            case RemapCall mc:
            {
                var elem = _target.TypeArgument(mc.Element);
                var held = StandSliceArg(mc.OldSlice, mc.Element);
                var n = Coerced(mc.NewCount, CType.ULong);
                string call;
                if (mc.FbaCtx is { } fctx) { call = $"ZigAlloc.RemapFba<{elem}>({Expr(fctx)}, {held}, {n}{TerminatorArg(mc.Terminated)})"; }
                else if (mc.Receiver is { } recv) { call = $"{Sub(recv, PPostfix)}.Remap<{elem}>({held}, {n}{TerminatorArg(mc.Terminated)})"; }
                else { throw new IrUnsupportedException("zig allocator `.remap` reached the backend with no FBA context and no receiver"); }
                // `?[]T`: a Nullable of the slice, viewed as one.
                return (_target.HasStandIn(mc.Element)
                    ? View(call, StandSlice(mc.Element, false) + "?", Cs(mc.Type))
                    : call, PPostfix);
            }
            // An array-by-value return (the Milestone K cut, made sound). Copy the N elements of the
            // source array (a `T*`) into a heap-owned buffer so the returned pointer outlives the
            // callee frame — Zig arrays are value types. The source renders as a `T*` (an array var
            // is a stackalloc pointer; an array literal hoists to a `__cl` pointer).
            case ArrayByValReturn abr:
            {
                var elem = Cs(abr.Element.Unqualified);
                // Pointers are copied as the words they are, since C# takes no pointer type argument (CS0306).
                return IsPointerType(abr.Element)
                    ? ($"({elem}*)ZigAlloc.CopyArrayResult<nint>((nint*){Sub(abr.Source, PUnary)}, {abr.Count})", PUnary)
                    : ($"ZigAlloc.CopyArrayResult<{elem}>({Expr(abr.Source)}, {abr.Count})", PPostfix);
            }
            // A write over elements of size zero writes nothing (GH #483): C# gives each one byte, which a field of that type
            // does not have, so the helper would write over its neighbors. Only what the arguments do remains.
            case ZigMemCall { Method: "CopyForwards" or "Move" or "Set" } nothing when IsZeroSize(nothing.Element):
                return (ZeroSizeMemWrite(nothing), PPostfix);
            // A helper over elements C# takes as no type argument (an array, a pointer, a function pointer) runs over their
            // stand-ins (GH #481), unless the runtime has a PtrSlice overload for the call.
            case ZigMemCall standing when NeedsStandInHelper(standing):
                return (StandInMemCall(standing), PPostfix);
            // A curated `std.mem` helper / `@memcpy` / `@memset` → `ZigMem.{Method}<{elem}>(args)`.
            // The frontend fixes the method + element type + args; the backend supplies the C# element
            // name and renders the args (slice fat pointers, a value, or a sentinel pointer).
            case ZigMemCall zm:
            {
                // Over a slice of POINTERS (`new.children = old.children` for a `[2]?*Node`, std.Treap, task #193) the helper
                // is the runtime's PtrSlice overload, whose type argument is the pointee: C# takes no pointer type argument.
                var elem = Cs(CSharpTarget.PtrSliceTarget(zm.Element.Unqualified) ?? zm.Element.Unqualified);
                // The value that `Set` fills with is at the element's type: `const fill = 5;` is an `int` local here.
                var callArgs = string.Join(", ", zm.Args.Select((x, i) => i == 1 && zm.Method == "Set" ? Coerced(x, zm.Element) : Expr(x)));
                return ($"ZigMem.{zm.Method}<{elem}>({callArgs})", PPostfix);
            }
            // A curated `std.ArrayList(T)` member call → `{recv}.{Method}(args)` — an instance
            // method on the runtime ZigList<T> struct (mutates the lvalue receiver in place).
            // The element type rides the receiver's C# type, so no explicit <T> is needed.
            case ZigListCall zl:
                return (ListCallText(zl), PPostfix);
            // A Zig tuple literal `.{ a, b }` (Milestone G) → `new System.ValueTuple<T1, …>(e1, …)`,
            // each element coerced to its declared element type. Arity-uniform (incl. 1) — the
            // `(a, b)` shorthand has no 1-tuple form, so the explicit `ValueTuple` ctor is used.
            case TupleNew tn:
            {
                return (TupleNewText(tn), PPrimary);
            }
            // A Zig tuple index `t[N]` (Milestone G) → `<tuple>.Item{N+1}` (ValueTuple's 1-based
            // fields). Also the per-binder read a destructure desugars into. For an index ≥ 7 the
            // element lives in the nested `TRest` ValueTuple: chain `.Rest` (one per 7) then `.Item`.
            case TupleIndex ti:
                if (IsZeroSizeAccess(ti)) { return ZeroSizeRead(ti); }
                // An array lies in the tuple, and is the pointer to its elements there: in the optional that holds the tuple,
                // not in a copy of it, and in an object where the tuple is only a value.
                if (ti.Element.Unqualified is CType.Array)
                {
                    if (Placed(ti) is var place && !ReferenceEquals(place, ti)) { return RenderNode(place); }
                    if (!ExprOperands.NamesObject(ti.Tuple) && ObjectOf(ti.Tuple) is { } held) { return ($"({Cs(ti.Type)})&{TupleField(ti, held)}", PUnary); }
                    return RootsAtGlobal(ti)
                        ? ($"({Cs(ti.Type)})System.Runtime.CompilerServices.Unsafe.AsPointer(ref {TupleField(ti)})", PUnary)
                        : ($"({Cs(ti.Type)})&{TupleField(ti)}", PUnary);
                }
                // A pointer-like element is carried as nint (see CSharpTarget.TypeArgument): cast back on read.
                return ti.Element.IsPointerLowered
                    ? ($"(({Cs(ti.Element.Unqualified)})({TupleField(ti)}))", PPrimary)
                    : (TupleField(ti), PPostfix);
            // A bare unresolved identifier: the backend escapes the raw name.
            case NameRef nr: return (DotCC.EmitHelpers.Id(nr.RawName), PPrimary);
            case PointerCapture pc: return ($"Libc.EvalOnce({Sub(pc.Pointer, PAssign)}, out var {pc.Name})", PPrimary);
            // An enumerator of a real enum: EnumName.Member (member access). If a
            // global variable shadows the enum TYPE name (C keeps `enum E` in the
            // tag namespace and a variable `E` in the ordinary namespace; `using
            // static DotCcGlobals` then binds the bare name to the variable —
            // chibi's `enum sexp_opcode_names` vs its `const char** sexp_opcode_names`
            // table), force the top-level type with `global::` so the enumerator
            // resolves against the enum, not the field.
            case EnumConstRef ec:
            {
                var enumTy = Cs(ec.Sym.Type.Unqualified);
                if (_typeShadowedGlobals.Contains(enumTy)) { enumTy = "global::" + enumTy; }
                return ($"{enumTy}.{DotCC.EmitHelpers.Id(ec.Sym.Name)}", PPostfix);
            }
            // A bare function name used as a value decays to its address — C#
            // needs the explicit `&` to form a delegate* (C allows the bare name).
            // A pointer global stored as `nint` (its address was taken): a value read
            // fences through Volatile/Atomic on the nint field, then casts back to the
            // pointer type. Assignment targets / `&` / ref-args use BareLValue (raw
            // field), so they never hit this read-cast.
            case VarRef v when NintStorage(v.Sym):
            {
                var nintField = GlobalName(v.Sym);
                return v.Type.IsAtomic ? ($"({Cs(v.Type)})Atomic.Load(ref {nintField})", PUnary)
                     : v.Type.IsVolatile ? ($"({Cs(v.Type)}){VolatileRead(nintField)}", PUnary)
                     : ($"({Cs(v.Type)}){nintField}", PUnary);
            }
            case VarRef v: return v.Sym.Kind == SymKind.Func
                ? ($"&{v.Sym.TargetName}", PUnary)
                : QualifiedRead(v, GlobalName(v.Sym), PPrimary);
            case IndirectCall ic:
                // A function named as the callee (`(&S.f)()`) is an untyped method group until a cast gives it a type,
                // and the call binds tighter than the cast, so the two are parenthesized together.
                var calleeText = IsFunctionDesignator(ic.Callee)
                    ? $"({CmpOperand(ic.Callee, PPostfix)})"
                    : Sub(ic.Callee, PPostfix);
                return ($"{calleeText}({IndirectCallArgs(ic)})", PPostfix);
            case Paren p: return Render(p.Inner); // explicit C parens are redundant; precedence re-adds as needed
            case Cast c: return RenderCast(c);
            case BitCast bc:
                // Zig `@bitCast` — same-size bit reinterpret. `Unsafe.BitCast<TFrom, TTo>` is the
                // AOT-clean primitive (it static-asserts the size match); the source type is the
                // operand's lowered type, the destination the result-location sink.
                // An ARRAY operand (std.mem.readInt's `@bitCast(buffer.*)` over `*const [4]u8`) renders as its element
                // pointer, which is not the array's bits: read the target from that memory instead.
                if (bc.Operand.Type.Unqualified is CType.Array)
                {
                    return ($"System.Runtime.CompilerServices.Unsafe.ReadUnaligned<{Cs(bc.Target)}>({Sub(bc.Operand, PAssign)})", PPrimary);
                }
                // A comptime-length slice deref'd to its array (std.mem.eqlBytes' `@bitCast(a[n..][0..4].*)`) lowers as the
                // slice: read from its data pointer the same way.
                if (bc.Operand.Type.Unqualified is CType.Slice)
                {
                    return ($"System.Runtime.CompilerServices.Unsafe.ReadUnaligned<{Cs(bc.Target)}>({Sub(bc.Operand, PPostfix)}.Ptr)", PPrimary);
                }
                return ($"System.Runtime.CompilerServices.Unsafe.BitCast<{Cs(bc.Operand.Type)}, {Cs(bc.Target)}>({Sub(bc.Operand, PAssign)})", PPrimary);
            case SizeOfExpr so:
                // C's `sizeof` yields `size_t` — unsigned, `ulong` in dotcc's
                // model — but C#'s `sizeof` operator is `int`. Emit the `(ulong)`
                // cast so the usual-arithmetic reconcile treats a sizeof-bearing
                // expression as unsigned (a bare int would be CS0034 against a
                // `ulong`). An array lowered to a pointer, so C# `sizeof` would
                // measure the pointer — emit the true C size (recursing through the
                // dimensions of a multi-dim array).
                return ($"((ulong)({SizeofText(so.Of)}))", PPrimary);
            case OffsetOf o:
            {
                // .NET has no offsetof operator, and the address-through-a-null
                // idiom (`&((T*)null)->m`) FAULTS — C#'s `->` null-checks the base.
                // Take the member's address through a pointer that is not null but is
                // never read (`Libc.OffsetOfBase`) and subtract the base: the real .NET
                // blittable layout (alignment included), with no instance. An instance
                // (a `default` local) used to stand in, which zeroed a whole struct per
                // offsetof, and one the size of CPython's runtime state (285 KB) is an
                // initobj the browser's Mono interpreter cannot express. A primitive
                // `fixed`-buffer member's access already yields its address (no `&`); a
                // scalar member uses `&`.
                // A field of size zero has no C# field to measure (GH #246, #483): its offset is the layout model's, the
                // same one its accesses use.
                // A field of a packed struct may be a property, which has no address either: the model places it (GH #484).
                if (o.StructType.Unqualified is CType.Named owner
                    && (o.MemberType is { } left && IsZeroSize(left) || _module?.IsPackedStruct(owner.Name) is true)
                    && _module?.OffsetOfConstPath(owner.Name, o.Path) is { } modeled)
                {
                    return ($"(ulong){modeled}", PUnary);
                }
                var m = string.Join(".", o.Path.Select(DotCC.EmitHelpers.Id));
                // A member that lowers to a C# `fixed` buffer (primitive-element
                // array) already yields its own address — no `&` (would be CS0211).
                // A multi-dimensional one is a flat buffer of its innermost element.
                var decays = o.MemberType?.Unqualified is CType.Array fa && IsFixedBufferType(Cs(fa.FlatElement));
                var st = Cs(o.StructType);
                var memberAddr = decays ? $"(byte*)(({st}*)Libc.OffsetOfBase)->{m}" : $"(byte*)&(({st}*)Libc.OffsetOfBase)->{m}";
                return ($"((ulong)({memberAddr} - (byte*)Libc.OffsetOfBase))", PPrimary);
            }
            // A zero-size element read through a pointer loads nothing in zig (see the store above).
            case Member or Index or Unary { Op: UnOp.Deref } when IsZeroSizeAccess(e):
                return ZeroSizeRead(e);
            case Index ix:
            {
                // A PARTIAL subscript of a multi-dimensional array — the result is
                // still an array — decays to a flat row pointer: `base + idx*stride`,
                // where stride is the number of flat scalar elements per row. A FULL
                // subscript (scalar/struct result) indexes the flat pointer directly.
                if (ix.Type.Unqualified is CType.Array)
                {
                    return ($"{Sub(ix.Base, PAdd)} + {Sub(DecayEnum(ix.Idx), PMul)} * {FlatCount(ix.Type)}", PAdd);
                }
                var t = $"{Sub(ix.Base, PPostfix)}[{Expr(Promoted(DecayEnum(ix.Idx)))}]";
                return QualifiedRead(ix, t, PPostfix);
            }
            // An array is the pointer to its elements, so one inside what an optional holds is the one in the optional and not
            // that of a copy (GH #560).
            case Member { Type.Unqualified: CType.Array } inside when Placed(inside) is var place && !ReferenceEquals(place, inside):
                return RenderNode(place);
            case Member m:
            {
                // An error union's `.Value` comes as the payload's stand-in (GH #482). First, since an array payload is no
                // array member of a struct, which the cases below are about.
                var unionOwner = m.Arrow && m.Base.Type.Unqualified is CType.Pointer { Pointee: var held } ? held : m.Base.Type;
                if (m.Field == "Value" && unionOwner.Unqualified is CType.ErrorUnion read)
                {
                    return ErrPayloadRead($"{MemberBaseText(m)}{(m.Arrow ? "->" : ".")}Value", read);
                }
                // An array member of size zero (flexible, zero-length, or of elements with no size) has no emitted storage
                // (StructText): it is the address its offset gives in the object (task #197, GH #246, #483), which is where
                // its elements live.
                if (m.Type.Unqualified is CType.Array zeroField && IsZeroSize(zeroField))
                {
                    return (FlexibleMemberAddress(m, zeroField), PUnary);
                }
                // An ARRAY member of an rvalue struct (`(struct S){…}.arr[i]`, `f().arr`) is
                // inline storage with no address: a fixed buffer or [InlineArray] of an
                // rvalue can't be indexed or decayed (CS1666/CS1612).
                if (!m.Arrow && m.Type.Unqualified is CType.Array tempArr && !ExprOperands.NamesObject(m.Base) && ObjectOf(m.Base) is { } temp)
                {
                    var tdot = $"{temp}.{DotCC.EmitHelpers.Id(m.Field)}";
                    return IsFixedBufferType(Cs(tempArr.FlatElement))
                        ? QualifiedRead(m, tdot, PPostfix)
                        : ($"({Cs(m.Type)})&{tdot}", PUnary);
                }
                var dot = $"{MemberBaseText(m)}{(m.Arrow ? "->" : ".")}{DotCC.EmitHelpers.Id(m.Field)}";
                // A non-primitive array member is stored as an [InlineArray]; its
                // access decays to the element pointer `(T*)&field` (C#'s InlineArray
                // indexer bounds-checks, but a C array over-indexes into the tail),
                // restoring both over-indexing and array→pointer decay.
                if (m.Type.Unqualified is CType.Array arr && !IsFixedBufferType(Cs(arr.FlatElement)))
                {
                    // Rooted at a global / static local (a moveable C# static field),
                    // the address goes through Unsafe.AsPointer (as `&global` does).
                    return RootsAtGlobal(m)
                        ? ($"({Cs(m.Type)})System.Runtime.CompilerServices.Unsafe.AsPointer(ref {BareLValue(m)})", PUnary)
                        : ($"({Cs(m.Type)})&{dot}", PUnary);
                }
                // A primitive array member of a GLOBAL (a C# static field, moveable) is a fixed buffer C# will not decay to
                // a pointer outside a `fixed` statement (CS1666; std.MultiArrayList's `for (sizes.bytes, sizes.fields)` over
                // a comptime-evaluated static, task #108): its element pointer through Unsafe.AsPointer, as `&global` is.
                if (m.Type.Unqualified is CType.Array fixedArr && !m.Arrow && RootsAtGlobal(m.Base))
                {
                    return ($"({Cs(fixedArr.FlatElement)}*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref {dot}[0])", PUnary);
                }
                // `list.items` comes as a slice of the element's stand-in; view it at the slice the lowering gives it (GH #481).
                var listOwner = m.Arrow && m.Base.Type.Unqualified is CType.Pointer { Pointee: var owned } ? owned : m.Base.Type;
                if (m.Field == "Items" && listOwner.Unqualified is CType.ZigList { Element: var listed } && _target.HasStandIn(listed)
                    && m.Type.Unqualified is CType.Slice items)
                {
                    return (View(dot, StandSlice(items.Element, false), Cs(m.Type)), PPostfix);
                }
                // A slice of words (a function pointer's, say) stores `nint`s: its data pointer is cast to the element's.
                if (m.Field == "Ptr" && SliceElementOfBase(m) is { } worded && CSharpTarget.SliceOfWords(worded))
                {
                    return ($"({Cs(m.Type)}){dot}", PUnary);
                }
                return QualifiedRead(m, dot, PPostfix);
            }
            case StructInit si: return (StructInitText(si), PPrimary);
            case StackArray sa:
            {
                // An array compound literal `(T[]){…}` is a `stackalloc` — directly
                // assignable to a `T*` only in initializer position. To make it work
                // in ANY expression position (call argument, return, …), hoist it to
                // a block-local pointer temp — C's block-scoped automatic storage —
                // and reference that temp. (Nested literals hoist first: their Expr
                // runs while building this element list, so their temps precede this
                // one in `_pending`.) Code that may run again, or a place no statement
                // can go before (a loop's condition, an arm with a side effect), fills
                // storage the function takes once per call instead.
                if (!_staticInit && _callStorage is { } callStorage
                    && (_perCall || !(_canHoist || _canHoistPure && sa.Elems.All(IsHarmless))))
                {
                    return FilledArray(callStorage, sa.Element, sa.Elems.Count, sa.Elems);
                }
                // Each element stores at the element type, as an array declaration's does (`.{ k, k + 1 }` at a `[3]u8`
                // field: C# promotes `k + 1` to int, CS0266).
                var elemsCs = string.Join(", ", sa.Elems.Select(x => Coerced(x, sa.Element)));
                if (_staticInit) { return ($"Libc.GlobalArrayFrom<{Cs(sa.Element)}>(new {Cs(sa.Element)}[]{{ {elemsCs} }})", PPrimary); }
                var lit = $"stackalloc {Cs(sa.Element)}[]{{ {elemsCs} }}";
                if (_callStorage is null) { return (lit, PPrimary); }
                var name = $"__cl{_clCounter++}";
                _pending.Add($"{Cs(sa.Element)}* {name} = {lit}");
                return (name, PPrimary);
            }
            // zig's void value `{}` where a value is spelled (stored into a `[N]void` element, a `?void` result): the
            // runtime's empty `Unit`, as C# has no void value (task #114). A discarded one emits nothing, as before.
            case DefaultLit { Type.Unqualified: CType.VoidType }: return ("default(Unit)", PPrimary);
            case DefaultLit: return ($"default({Cs(e.Type)})", PPrimary);
            // A promoted malloc → a zero-initialized stack struct value.
            case StackNew sn: return ($"new {Cs(sn.StructType)}()", PPrimary);
            case PinnedArray pa: return (PinnedArrayText(pa), PPrimary);
            case VaArgGet va:
                // va_arg(ap, T): a scalar reads via (T)ap.Next(); a pointer via
                // (T)ap.NextPtr() (NextPtr returns void*, then a standard cast to T*).
                return va.Target.Unqualified is CType.Pointer or CType.Func or CType.Array
                    ? ($"({Cs(va.Target)})({Sub(va.Ap, PPostfix)}.NextPtr())", PUnary)
                    : ($"({Cs(va.Target)})({Sub(va.Ap, PPostfix)}.Next())", PUnary);
            case Call c: return (CallText(c), PPostfix);
            // zig's `if (c) f() else {}` where its `void` is stored: C# has no `void` arm (CS0173), so each gives a `Unit`.
            case CondExpr { Type.Unqualified: CType.VoidType }: return (AsUnit(e), PPrimary);
            case CondExpr t:
                // C-truthy condition, arms isolated by `?`/`:`. The arms are
                // conditional, so they render without hoisting (the condition always
                // evaluates and may hoist). C reconciles arithmetic arms to a common
                // type (the usual conversions — CondExpr.Type); C# requires both arms
                // to already share a type, so an arm that differs is cast to it (e.g.
                // `cond ? sizeT : intExpr` → the int arm casts to the ulong result).
                {
                    // A comparison / logical arm is C-typed `int` but RENDERS as the
                    // CBool value type (CBool→int carries it elsewhere). A plain-int
                    // sibling then gives the two arms different C# types though their
                    // CType agrees, so the arithmetic-mismatch coercion below (keyed on
                    // CType) doesn't fire, and C# cannot type the conditional: CBool and
                    // int each convert to the other (CS0172; CS0121 when target-typed by
                    // an overloaded call such as Cond.B). When the
                    // arms differ in CBool-rendering, decay the CBool one to the int
                    // result type so both arms share a C# type. (chibi srfi/69 hash.c:
                    // `sexp_pointerp(o) ? (tag == SYMBOL) : !sexp_fixnump(o)`.)
                    var cboolMismatch = t.Type.IsArithmetic && CBoolRendered(t.Then) != CBoolRendered(t.Else);
                    // An `unreachable` arm (zig's `x catch unreachable`, lowered to a ternary on the error
                    // test) is a C# throw expression: the void call has no value to give the other arm's type.
                    string ArmValue(CExpr a) =>
                        IsUnreachableCall(a)
                            ? UnreachableThrow(a)
                            : t.Type.Unqualified is CType.Optional or CType.ErrorSetType
                            ? TypedArm(a, t.Type, t.Then, t.Else)
                            : a.Type.Unqualified is CType.VoidType
                            ? AsUnit(a)
                            : cboolMismatch && CBoolRendered(a)
                            ? CoercionCast(a, Cs(t.Type))
                            : t.Type.IsArithmetic && a.Type.IsArithmetic && Cs(a.Type.Unqualified) != Cs(t.Type)
                            ? CoercionCast(a, Cs(t.Type))
                            // A function-designator arm is an untyped method group
                            // (`cond ? &strcasecmp : &strcmp` — chibi's fold-case
                            // reader); C# needs both arms pinned to the common
                            // fn-ptr type before the ternary (or a call) can bind.
                            : IsFnPtrType(t.Type) && UnparenIsFunc(a)
                            ? $"({Cs(t.Type)})({Expr(a)})"
                            : Expr(a);
                    var cond = Truth(t.Cond);
                    var pendingMark = _pending.Count;
                    var delegatesMark = _commaDelegates;
                    var text = $"({Parenthesized(cond, PCond + 1)} ? {NoHoist(() => ArmValue(t.Then))} : {NoHoist(() => ArmValue(t.Else))})";
                    if (_canHoist && _commaDelegates > delegatesMark)
                    {
                        // An arm held a comma that only a closure could evaluate inline (a
                        // void operand: Goose's bounds check `i < n ? i : (fail(...), 0)`).
                        // The statement can take temps here, so the ternary becomes an
                        // if/else over one instead: each arm's comma operands are statements
                        // of its own branch, conditional as C has them, with no closure (which
                        // would move captured locals to the heap and cannot capture a local
                        // whose address is taken, CS1686). Only the arms render again: the
                        // condition's text and what it hoisted stand, or a condition that holds
                        // another such ternary would double the work at every level.
                        _pending.RemoveRange(pendingMark, _pending.Count - pendingMark);
                        return (CondViaTemp(t, cond.Text, ArmValue), PPrimary);
                    }
                    return (text, PPrimary);
                }
            case SwitchExpr sw:
                {
                    // C#'s native switch expression. Each arm's labels are constant patterns
                    // (joined with `or` for a multi-value Zig prong); a null-label arm is the `_`
                    // default (Zig's `else`). Each arm value is coerced to the result type so the
                    // arms share a C# type (C# requires it). The subject is decayed (an enum subject
                    // matches its `EnumType.member` constant-pattern labels). Self-parenthesized and
                    // returned as a primary (like the ternary), so it never needs outer parens.
                    // One label → a constant pattern, or `>= lo and <= hi` for an inclusive range
                    // (Zig `lo...hi`); a multi-value prong joins them with `or`.
                    string LabelPat(SwitchLabel l) =>
                        l.HiExpr is { } hi
                            ? $">= {Sub(DecayEnum(l.CaseExpr!), PCond)} and <= {Sub(DecayEnum(hi), PCond)}"
                            : Sub(DecayEnum(l.CaseExpr!), PCond);
                    string ArmText(SwitchExprArm a) => NoHoist(() =>
                    {
                        // An `unreachable` arm (std.fmt.digitToChar's `else => unreachable`) is a throw expression:
                        // the void call has no value of the switch's type, as in the ternary's arms.
                        var val = IsUnreachableCall(a.Value)
                            ? UnreachableThrow(a.Value)
                            : sw.Type.Unqualified is CType.Optional or CType.ErrorSetType
                            ? TypedArm(a.Value, sw.Type, sw.Arms.Select(arm => arm.Value))
                            // As in the ternary's arms: a switch of bare functions has no C# type where nothing gives it
                            // one, a callee for instance.
                            : IsFnPtrType(sw.Type) && IsFunctionDesignator(a.Value)
                            ? CmpOperand(a.Value, PAssign)
                            : Coerced(a.Value, sw.Type);
                        return a.Labels is null
                            ? $"_ => {val}"
                            : $"{string.Join(" or ", a.Labels.Select(LabelPat))} => {val}";
                    });
                    // The `_` arm goes last wherever the source has its `else`: C# tries the arms in order, and one after `_`
                    // is an error (CS8510). The order of the others changes nothing, since zig's prongs do not overlap.
                    var ordered = sw.Arms.OrderBy(a => a.Labels is null);
                    return ($"({Sub(SwitchSubject(sw.Subject), PPostfix)} switch {{ {string.Join(", ", ordered.Select(ArmText))} }})", PPrimary);
                }
            case CommaSeq cs:
                return (string.Join(", ", cs.Items.Select(it => Sub(it, PAssign))), PComma);
            case CommaOp co:
                // At a hoistable statement position, push the leading (side-effect)
                // operands as statements and become just the value operand (closure-
                // free — no CS1686 on a captured local's address). Otherwise fall back
                // to the inline tuple / IIFE value form.
                return _canHoist ? Render(LastAfterHoisting(co)) : (CommaValue(co), PPrimary);
            // A store into what an optional holds, or into a part of it (GH #560).
            case Assign a when Placed(a.Target) is var place && !ReferenceEquals(place, a.Target):
                return RenderNode(a with { Target = place });
            // A store of a ZERO-SIZE value (task #135, GH #483): a field the struct omits (std.array_hash_map's
            // `result.hash = …` when `Hash` is `void`), or a `void`-as-data element through a pointer, which zig's
            // std.MultiArrayList leaves `undefined` for a zero-size field (`items(.hash)[i] = …`). zig stores nothing,
            // so only the value's own effects remain, as a discard; C#'s one-byte `Unit` would write through that pointer.
            case Assign { Target: var zeroTarget } zeroStore when IsZeroSizeAccess(zeroTarget):
                return ZeroSizeStore(zeroStore);
            // A store to a field of a value that a packed struct's property gives (`v.n.y = 3`) goes through a copy of it.
            case Assign a when StoreThroughProperty(a.Target) is { } through:
                return RenderThroughProperty(a, through);
            case Assign a when a.Target.Type.IsAtomic:
                {
                    // An atomic lvalue stores seq-cst (Atomic.Store, returns the stored
                    // value); a compound op maps to the *Fetch helper that returns the
                    // NEW value (C's `x op= n` result). The rhs is cast to the lvalue
                    // type so the generic Atomic.* call infers one element type.
                    var lv = BareLValue(a.Target);
                    var cs = Cs(a.Target.Type.Unqualified);
                    if (a.CompoundOp is not { } cop)
                    {
                        return ($"Atomic.Store(ref {lv}, ({cs})({Sub(a.Value, PAssign)}))", PPrimary);
                    }
                    if (IsCSharpCompound(a, cop) && AtomicFetchHelper(cop) is { } helper)
                    {
                        return ($"Atomic.{helper}(ref {lv}, ({cs})({Sub(a.Value, PAssign)}))", PPrimary);
                    }
                    // Any other step is written out, over the value read and the right operand (evaluated once), for
                    // the helper's compare-and-swap loop.
                    var step = WrittenOut(a with
                    {
                        Target = new NameRef("__old") { Type = a.Target.Type.Unqualified, IsLValue = true },
                        Value = new NameRef("__arg") { Type = a.Value.Type.Unqualified },
                    }, cop).Value;
                    return ($"Atomic.UpdateFetch<{cs}, {Cs(a.Value.Type.Unqualified)}>(ref {lv}, {Sub(a.Value, PAssign)}, static (__old, __arg) => {Expr(step)})", PPrimary);
                }
            // C's volatile compound assignment is a fenced read, the step, and a fenced write.
            case Assign { CompoundOp: { } wop } a when a.Target.Type.IsVolatile || !IsCSharpCompound(a, wop):
                return RenderNode(WrittenOut(a, wop));
            case Assign a when a.Target.Type.IsVolatile:
                {
                    // A volatile lvalue stores through Volatile.Write(ref lv, …).
                    // (Returns void, so only valid in statement position.)
                    var lv = BareLValue(a.Target);
                    var stored = Coerced(a.Value, a.Target.Type);
                    // A pointer/fn-ptr volatile target can't be a Volatile.Write<T>
                    // type arg (CS0306): reinterpret the slot as `nint` (a global
                    // stored-as-nint already IS a nint field; otherwise via address)
                    // and cast the stored value to nint.
                    if (a.Target.Type.IsPointerLowered)
                    {
                        var slot = StoredAsNint(a.Target) ? lv : $"*(nint*)&{lv}";
                        return ($"global::System.Threading.Volatile.Write(ref {slot}, {NintValue(stored, a.Value)})", PPrimary);
                    }
                    return HasVolatileOverload(a.Target.Type)
                        ? ($"global::System.Threading.Volatile.Write(ref {lv}, {stored})", PPrimary)
                        : ($"Atomic.VolatileStore(ref {lv}, {stored})", PPrimary);
                }
            case Assign a when StoredAsNint(a.Target):
                {
                    // A pointer global stored as `nint`: write the raw field and cast
                    // the value to nint (a value read of the field would re-add a `(T)`
                    // cast, which isn't assignable). A compound op reads back as `(T)`.
                    var lv = BareLValue(a.Target);
                    var pty = Cs(a.Target.Type.Unqualified);
                    var val = a.CompoundOp is { } cop
                        ? $"({pty}){lv} {BinSym(cop)} {Sub(a.Value, Prec(cop) + 1)}"
                        : Coerced(a.Value, a.Target.Type);
                    return ($"{lv} = {(a.CompoundOp is null ? NintValue(val, a.Value) : $"(nint)({val})")}", PAssign);
                }
            case Assign { CompoundOp: { } cop } a:
                {
                    a = a with { Value = DecayBool(a.Value) };
                    // C#'s own operator (IsCSharpCompound) narrows the RESULT back only when
                    // the RHS is implicitly convertible to the target (12.21.4), so `int +=
                    // long`, `long |= ulong` and `byte |= intExpr` are CS0266/CS0019 where C
                    // converts freely: the RHS is cast to the target type. Never for a shift
                    // (whose count is independent) or pointer/non-arithmetic arithmetic.
                    var rhs = Sub(a.Value, PAssign);
                    if (cop is not (BinOp.Shl or BinOp.Shr)
                        && a.Target.Type.IsArithmetic && a.Value.Type.IsArithmetic)
                    {
                        var tt = Cs(a.Target.Type.Unqualified);
                        var vt = Cs(a.Value.Type.Unqualified);
                        if (tt != vt && !CsConvertsFreely(vt, tt))
                        {
                            rhs = CoercionCast(a.Value, tt);
                        }
                    }
                    // C# takes a shift count as an int (`accum >>= remshift` with an unsigned count).
                    if (cop is BinOp.Shl or BinOp.Shr && a.Value.Type.Unqualified is not CType.Prim { Name: "int" })
                    {
                        rhs = $"(int)({Expr(a.Value)})";
                    }
                    return ($"{Sub(a.Target, PUnary)} {BinSym(cop)}= {rhs}", PAssign);
                }
            case Assign a:
                {
                    // Plain `=` coerces the value to the target type (C narrowing /
                    // sign / pointer conversions C# requires explicitly).
                    var rhs = TryCoerceCast(a.Value, a.StoreType, out var ct) ? ct : Sub(a.Value, PAssign);
                    return ($"{Sub(a.Target, PUnary)} = {rhs}", PAssign);
                }
            case Unary u: return RenderUnary(u);
            case Binary b: return RenderBinary(b);
            default: throw new IrUnsupportedException("codegen expr " + e.GetType().Name);
        }
    }

    /// <summary><paramref name="operand"/> behind a unary <paramref name="sign"/>. An operand that starts with the same
    /// sign is parenthesized: <c>-(-5)</c> must not render <c>--5</c>, a decrement, nor <c>+ +x</c> the increment
    /// <c>++x</c>.</summary>
    private string Signed(char sign, CExpr operand)
    {
        var text = Sub(Promoted(DecayEnum(operand)), PUnary);
        return text.StartsWith(sign) ? $"{sign}({text})" : $"{sign}{text}";
    }

    private (string, int) RenderUnary(Unary u)
    {
        // The address of what an optional holds, or of a part of it (GH #560).
        if (u.Op is UnOp.AddrOf or UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec
            && Placed(u.Operand) is var place && !ReferenceEquals(place, u.Operand))
        {
            return u.Op == UnOp.AddrOf && place is Unary { Op: UnOp.Deref, Operand: var held } ? RenderNode(held) : RenderUnary(u with { Operand = place });
        }
        // ++/-- of an atomic lvalue is a seq-cst step: prefix yields the NEW value
        // (AddFetch/SubFetch), postfix the OLD (FetchAdd/FetchSub) — matching C.
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec && u.Operand.Type.IsAtomic)
        {
            var lv = BareLValue(u.Operand);
            var cs = Cs(u.Operand.Type.Unqualified);
            var helper = u.Op switch
            {
                UnOp.PreInc => "AddFetch", UnOp.PreDec => "SubFetch",
                UnOp.PostInc => "FetchAdd", _ => "FetchSub",
            };
            return ($"Atomic.{helper}(ref {lv}, ({cs})1)", PPrimary);
        }
        // ++/-- of a volatile lvalue is `+= 1` / `-= 1` (6.5.3.1p2), whose store returns void:
        // statement position only. Handled before the plain forms.
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec && u.Operand.Type.IsVolatile)
        {
            var one = new LitInt("1", 1) { Type = CType.Int };
            return RenderNode(new Assign(u.Op is UnOp.PreInc or UnOp.PostInc ? BinOp.Add : BinOp.Sub, u.Operand, one) { Type = u.Operand.Type, Pos = u.Pos });
        }
        if (u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec && StepsByAssignment(u.Operand))
        {
            return SteppedValue(u);
        }
        switch (u.Op)
        {
            // C's unary arithmetic treats an enum as its underlying int — decay it
            // (`-EnumName.Member` is invalid C#).
            case UnOp.Plus: return (Signed('+', u.Operand), PUnary);
            // Unary minus on an UNSIGNED operand is modular in C (2^N − x); C#
            // rejects -ulong (CS0023) and silently widens -uint to long. Spell
            // the modular subtraction out.
            case UnOp.Neg when Cs(u.Operand.Type.Unqualified) is "ulong" or "nuint":
                return ($"unchecked(0UL - {Sub(DecayEnum(u.Operand), PUnary)})", PPrimary);
            case UnOp.Neg when Cs(u.Operand.Type.Unqualified) is "uint":
                return ($"unchecked(0u - {Sub(DecayEnum(u.Operand), PUnary)})", PPrimary);
            case UnOp.Neg: return (Signed('-', u.Operand), PUnary);
            case UnOp.BitNot: return ($"~{Sub(Promoted(DecayEnum(u.Operand)), PUnary)}", PUnary);
            // &fn where fn is a function already decays to `&fn` in the VarRef
            // case — don't emit a second `&`.
            case UnOp.AddrOf when u.Operand is VarRef { Sym.Kind: SymKind.Func }: return Render(u.Operand);
            // A field of a packed struct that is a property has no address, nor has anything inside one.
            case UnOp.AddrOf when PropertyIn(u.Operand) is { } property: throw NoAddress(Unparen(u.Operand), property.Property);
            // The address of a flexible or zero-length array member is its element pointer (GH #246).
            case UnOp.AddrOf when Unparen(u.Operand) is Member { Type.Unqualified: CType.Array za } fm && IsZeroSize(za):
                return ($"({Cs(u.Type)}){FlexibleMemberAddress(fm, za)}", PUnary);
            // The address of any other value of size zero is the one the layout gives (GH #483).
            case UnOp.AddrOf when IsZeroSizeAccess(Unparen(u.Operand)): return (ZeroSizeAddress(u.Operand, u.Type), PUnary);
            // A `void` variable has no C# declaration, so its address is the one that the runtime's `create(void)` gives.
            case UnOp.AddrOf when Unparen(u.Operand) is VarRef { Type.Unqualified: CType.VoidType }:
                return ($"({Cs(u.Type)})ulong.MaxValue", PUnary);
            // The address of an array, whichever array it is (a local, a global, a row, a member, a literal, `*p`), is what
            // the array itself renders as: a pointer to an array is its flat element pointer (GH #468).
            case UnOp.AddrOf when Unparen(u.Operand) is { Type.Unqualified: CType.Array } array: return ArrayAddress(u.Type, array);
            // &global — a file-scope global / static local lowers to a C# static
            // field, which is a MOVEABLE variable (`&field` is CS0212). Take its
            // address via Unsafe.AsPointer: dotcc's globals are unmanaged value
            // types in non-moving static storage, so the pointer is stable. (Lua
            // leans on this: &absentkey, &dummynode_.)
            // &global.ptrField — Unsafe.AsPointer cannot take a pointer type argument (CS0306), so the
            // address is the field's through a pointer to the struct that holds it.
            case UnOp.AddrOf when RootsAtGlobal(u.Operand) && IsPointerType(u.Operand.Type) && Unparen(u.Operand) is Member { Arrow: false } pm:
                return ($"({Cs(u.Type)})&(({Cs(pm.Base.Type)}*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref {BareLValue(pm.Base)}))->{DotCC.EmitHelpers.Id(pm.Field)}", PUnary);
            case UnOp.AddrOf when RootsAtGlobal(u.Operand):
                return ($"({Cs(u.Type)})System.Runtime.CompilerServices.Unsafe.AsPointer(ref {BareLValue(u.Operand)})", PUnary);
            // &<rvalue>: a C compound literal `&(T){…}` or a Zig typed struct literal `&T{…}`
            // (both lower to a StructInit rvalue). C# forbids `&new T{…}` (CS0211).
            case UnOp.AddrOf when !ExprOperands.NamesObject(u.Operand) && ObjectOf(u.Operand) is { } unnamed: return ($"&{unnamed}", PUnary);
            // The slot of a pointer that a tuple holds is an `nint`.
            case UnOp.AddrOf when StoredAsNint(u.Operand): return ($"({Cs(u.Type)})&{BareLValue(u.Operand)}", PUnary);
            // BareLValue so `&` of a volatile lvalue takes the address, not the
            // address of a Volatile.Read(...) call.
            case UnOp.AddrOf: return ($"&{BareLValue(u.Operand)}", PUnary);
            // *p where p is a pointer-TO-array: the pointed-to array decays right
            // back to the (same) flat row pointer, so the deref is a no-op here.
            case UnOp.Deref when u.Type.Unqualified is CType.Array: return (Sub(u.Operand, PUnary), PUnary);
            case UnOp.Deref: return QualifiedRead(u, $"*{Sub(u.Operand, PUnary)}", PUnary);
            case UnOp.PreInc: return ($"++{Sub(u.Operand, PUnary)}", PUnary);
            case UnOp.PreDec: return ($"--{Sub(u.Operand, PUnary)}", PUnary);
            case UnOp.PostInc: return ($"{Sub(u.Operand, PPostfix)}++", PPostfix);
            case UnOp.PostDec: return ($"{Sub(u.Operand, PPostfix)}--", PPostfix);
            // C's `!x` yields int 0/1 (never bool): the operand's truth, inverted
            // into an int. Wrapped → atomic.
            case UnOp.LogNot: return ($"({TruthSub(u.Operand, PCond + 1)} ? 0 : 1)", PPrimary);
            default: throw new IrUnsupportedException("unary " + u.Op);
        }
    }

    /// <summary>The address of <paramref name="array"/> as a <paramref name="pointer"/>: the array's own rendering, which
    /// is its element pointer. It is read without the qualifiers of the array, since taking an address reads nothing (no
    /// <c>Volatile.Read</c>), and is cast only where the pointer's spelling differs.</summary>
    private (string, int) ArrayAddress(CType pointer, CExpr array)
    {
        var bare = array.Type.Quals == TypeQual.None ? array : array with { Type = array.Type.Unqualified };
        return Cs(pointer) == Cs(bare.Type) ? Render(bare) : ($"({Cs(pointer)}){Sub(bare, PUnary)}", PUnary);
    }

    // C relational / equality yields int 0/1, NOT bool — `int x = a < b;` is legal
    // C. As a VALUE, lower the result to CBool (the integer-typed _Bool): CBool→int
    // carries it into arithmetic positions. `&&`/`||` likewise yield int 0/1, each
    // operand taken through its truth (Truth). All three forms render fully wrapped,
    // so they're atomic to a parent. In a CONDITION they never get here: Truth
    // renders them as the C# bool they already are.
    private (string, int) RenderBinary(Binary b)
    {
        if (b.Op is BinOp.LogAnd or BinOp.LogOr) { return ($"((CBool)({Truth(b).Text}))", PPrimary); }
        // C treats an enum operand as its underlying integer in every binary
        // context; C# allows few enum operators, so decay each operand first.
        b = DecayOperands(b);
        if (b.Op is BinOp.Shl or BinOp.Shr) { b = b with { Left = Promoted(b.Left), Right = Promoted(b.Right) }; }
        switch (b.Op)
        {
            case BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge:
                return ($"((CBool)({RelationalText(b)}))", PPrimary);
            case BinOp.Shl or BinOp.Shr:
                {
                    // A shift's operands are promoted INDEPENDENTLY (the right operand
                    // doesn't join the left's type), so no reconcile. C# requires the
                    // shift count to be `int`, so cast a non-int count (C allows any
                    // integer; the count is always small).
                    var p = Prec(b.Op);
                    var right = b.Right.Type.Unqualified is CType.Prim { Name: "int" }
                        ? Sub(b.Right, p + 1)
                        : $"(int)({Expr(b.Right)})";
                    return ($"{Sub(b.Left, p)} {BinSym(b.Op)} {right}", p);
                }
            default:
                {
                    // Left-associative: right operand at p+1 so same-precedence
                    // right children (`a - (b - c)`) keep their grouping.
                    var p = Prec(b.Op);
                    if (b.Op is BinOp.Add or BinOp.Sub && RowArithmetic(b) is { } rows) { return rows; }
                    var (l, r) = ReconcileOperands(b.Left, b.Right, p, p + 1);
                    // Unsigned arithmetic wraps (C11 6.2.5p9), but C# folds a constant operation in
                    // checked mode and rejects the overflow (CS0220): longobject.c's
                    // `(unsigned long)0 - (unsigned long)LONG_MIN`.
                    if (UnsignedConstantWraps(b))
                    {
                        return ($"unchecked({l} {BinSym(b.Op)} {r})", PPrimary);
                    }
                    return ($"{l} {BinSym(b.Op)} {r}", p);
                }
        }
    }

    /// <summary>
    /// Render a C condition as a C# <c>bool</c>: the controlling expression of
    /// <c>if</c>, <c>while</c>, <c>do</c>, <c>for</c> and <c>?:</c>, and each operand of
    /// <c>!</c>, <c>&amp;&amp;</c> and <c>||</c>. C's truth is "compares unequal to 0"
    /// (C11 6.8.4.1, 6.5.3.3, 6.5.13); the IR carries each operand's type, so the test
    /// is written out: a comparison is already a bool, <c>!</c>, <c>&amp;&amp;</c> and
    /// <c>||</c> compose truths, a number tests <c>!= 0</c> and a pointer
    /// <c>!= null</c>. Only a value with no such test in C# (a <c>_Bool</c>, which is
    /// <c>CBool</c>; an array; a function designator) goes through <c>Cond.B</c>.
    /// Writing the test out keeps a condition free of calls, which matters where the
    /// JIT inlines nothing: it compiles a method as large as CPython's interpreter loop
    /// without optimization, and there every <c>Cond.B</c> and <c>CBool</c> conversion
    /// was a real call. With <paramref name="negate"/> it renders the condition's
    /// falsity instead, which is how <c>!</c> composes: <c>!n</c> is <c>n == 0</c>,
    /// <c>!!p</c> is <c>p != null</c>. Returns the text and its precedence, as
    /// <see cref="Render"/>.
    /// </summary>
    private (string Text, int Prec) Truth(CExpr e, bool negate = false)
    {
        e = DecayEnum(e);
        while (e is Paren p) { e = DecayEnum(p.Inner); }
        switch (e)
        {
            case LitBool lb:
                return (lb.Value != negate ? "true" : "false", PPrimary);
            case LitInt { Value: { } lit }:
                // `while (1)`, `if (0)`: the literal's truth is known here.
                return ((lit != 0) != negate ? "true" : "false", PPrimary);
            case Unary { Op: UnOp.LogNot } not:
                return Truth(not.Operand, !negate);
            case CommaOp co when _canHoist:
                // At a hoistable position the leading operands become statements (as
                // Render does) and the last one is the condition.
                return Truth(LastAfterHoisting(co), negate);
            case Binary { Op: BinOp.Eq or BinOp.Ne } eq when negate:
                // Inverting equality is exact, NaN included: !(a == b) is a != b.
                return Truth(eq with { Op = eq.Op == BinOp.Eq ? BinOp.Ne : BinOp.Eq });
            case Binary { Op: BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge } rel:
                return Not((RelationalText(DecayOperands(rel)), Prec(rel.Op)));
            case Binary { Op: BinOp.LogAnd or BinOp.LogOr } lg:
            {
                // The right operand is short-circuited: rendered WITHOUT hoisting, so a
                // comma there stays conditional (the left always evaluates).
                var isAnd = lg.Op == BinOp.LogAnd;
                var prec = isAnd ? PLogAnd : PLogOr;
                var left = Truth(lg.Left);
                var pendingMark = _pending.Count;
                var delegatesMark = _commaDelegates;
                var right = NoHoist(() => TruthSub(lg.Right, prec + 1));
                if (_canHoist && _commaDelegates > delegatesMark)
                {
                    // The right operand held a comma only a closure could evaluate inline; the
                    // statement can take temps, so the operator becomes an if over one instead
                    // (as a ternary does, CondViaTemp). Only the right operand renders again: the
                    // left one's text and what it hoisted stand, or a chain of these would double
                    // the work with every operand.
                    _pending.RemoveRange(pendingMark, _pending.Count - pendingMark);
                    return Not((ShortCircuitViaTemp(lg, left.Text), PPrimary));
                }
                return Not(($"{Parenthesized(left, prec)} {(isAnd ? "&&" : "||")} {right}", prec));
            }
        }
        if (IsUntypedMember(e)) { return Not(($"Cond.B({Expr(e)})", PPostfix)); }
        var op = negate ? "==" : "!=";
        return e.Type.Unqualified switch
        {
            CType.Prim { Name: not "_Bool" } => ($"{Sub(Promoted(e), PEq)} {op} 0", PEq),
            CType.Pointer => ($"{Sub(e, PEq)} {op} null", PEq),
            CType.Func when !UnparenIsFunc(e) => ($"{Sub(e, PEq)} {op} null", PEq),
            _ => Not(($"Cond.B({Expr(e)})", PPostfix)),
        };

        (string Text, int Prec) Not((string Text, int Prec) t) =>
            !negate ? t : t.Prec >= PUnary ? ($"!{t.Text}", PUnary) : ($"!({t.Text})", PUnary);
    }

    /// <summary>True when <paramref name="e"/> reads a member of an aggregate the IR has
    /// no field list for. The member's IR type is then a placeholder <c>int</c>, not the
    /// field's type, so <see cref="Truth"/> cannot write the test from it and lets
    /// <c>Cond.B</c>'s overloads pick it. The C runtime's structs all have a field list
    /// since GH #250 (their synthetic headers declare the bodies), so this guards only
    /// the types that still do not.</summary>
    private bool IsUntypedMember(CExpr e)
    {
        if (e is not Member m || _module is not { } module) { return false; }
        var t = m.Base.Type.Unqualified;
        while (t is CType.Pointer p) { t = p.Pointee.Unqualified; }
        return t is CType.Named n && !module.StructFields.ContainsKey(n.Name);
    }

    /// <summary><see cref="Truth"/> as an operand that must bind at least as tightly
    /// as <paramref name="minPrec"/>; parenthesized only when it does not.</summary>
    private string TruthSub(CExpr e, int minPrec) => Parenthesized(Truth(e), minPrec);

    /// <summary>The rendered <paramref name="e"/> as an operand that must bind at least as tightly as
    /// <paramref name="minPrec"/>; parenthesized only when it does not.</summary>
    private static string Parenthesized((string Text, int Prec) e, int minPrec) => e.Prec < minPrec ? $"({e.Text})" : e.Text;

    /// <summary>A relational or equality operator as a C# <c>bool</c> (its operands
    /// already enum-decayed). A function-pointer comparison (<c>fp == fn</c>) casts a
    /// bare function designator, which renders as the untyped method-group address
    /// <c>&amp;fn</c> that C# cannot compare without a target type (CS0019), to its
    /// fn-ptr type (CmpOperand); integer operands keep the usual-arithmetic
    /// reconcile.</summary>
    private string RelationalText(Binary b)
    {
        var p = Prec(b.Op);
        // `==` of an optional over a type of size zero with a value or another such optional (`null` has its own operator):
        // the type has one value, so the two are equal when both or neither hold it.
        if (b.Op is BinOp.Eq or BinOp.Ne && (IsZeroOptional(b.Left.Type) || IsZeroOptional(b.Right.Type))
            && !IsNullPtr(b.Left) && !IsNullPtr(b.Right))
        {
            return $"{HasValueText(b.Left)} {BinSym(b.Op)} {HasValueText(b.Right)}";
        }
        if (IsFnPtrType(b.Left.Type) || IsFnPtrType(b.Right.Type))
        {
            return $"{CmpOperand(b.Left, p)} {BinSym(b.Op)} {CmpOperand(b.Right, p + 1)}";
        }
        var (l, r) = ReconcileOperands(b.Left, b.Right, p, p + 1);
        return $"{l} {BinSym(b.Op)} {r}";
    }

    /// <summary>Whether <paramref name="type"/> is a value optional the runtime holds as <c>ZeroOptional</c>.</summary>
    private bool IsZeroOptional(CType type) => type.Unqualified is CType.Optional { Inner: var inner }
        && inner.Unqualified is not CType.Array && IsZeroSize(inner);

    /// <summary>Whether a side of such a comparison holds the value: a plain value does, after it is evaluated.</summary>
    private string HasValueText(CExpr side) => IsZeroOptional(side.Type) ? $"{Sub(side, PPostfix)}.HasValue"
        : !HasEffect(side) ? "true"
        : $"Unit.Holds({AsUnit(side)})";

    /// <summary>Render the two operands of an arithmetic / bitwise / relational
    /// binary operator, inserting C's usual-arithmetic conversion cast only where
    /// C# diverges from C. C# performs most of §6.3.1.8 implicitly; it diverges
    /// when the common type is unsigned (C# has no implicit signed→unsigned
    /// conversion — <c>ulong * int</c> is CS0034, <c>uint op int</c> would widen
    /// to <c>long</c> instead of C's <c>uint</c>). The common type comes from the
    /// type system (<see cref="CType.UsualArithmetic"/>); a per-operand cast is
    /// emitted exactly when <see cref="CsImplicitInt"/> says C# wouldn't convert
    /// it for free — so signed-only and float pairs stay untouched.</summary>
    private (string Left, string Right) ReconcileOperands(CExpr left, CExpr right, int lp, int rp)
    {
        if (CType.UsualArithmetic(left.Type, right.Type) == CType.Int) { (left, right) = (Promoted(left), Promoted(right)); }
        if (left.Type.Unqualified is CType.Prim { Integer: true } lt
            && right.Type.Unqualified is CType.Prim { Integer: true } rt
            && CType.UsualArithmetic(lt, rt) is CType.Prim common)
        {
            return (ReconcileOne(left, Cs(lt), Cs(common), lp),
                    ReconcileOne(right, Cs(rt), Cs(common), rp));
        }
        return (Sub(left, lp), Sub(right, rp));
    }

    /// <summary>An operand that C# promotes to <c>int</c>, without a cast that only gave it its narrow type back
    /// (<see cref="Cast.UndoesPromotion"/>): <c>(byte)(a + b) * c</c> is <c>(a + b) * c</c>.</summary>
    private static CExpr Promoted(CExpr e) => e switch
    {
        Cast { UndoesPromotion: true } c => c.Operand,
        Paren p when Promoted(p.Inner) is var inner && !ReferenceEquals(inner, p.Inner) => p with { Inner = inner, Type = inner.Type },
        _ => e,
    };

    /// <summary>True when <paramref name="t"/> is a function pointer: in dotcc's IR a
    /// fn-ptr is a bare <see cref="CType.Func"/> (rendered as a <c>delegate*&lt;…&gt;</c>),
    /// and <c>&amp;f</c> of a function designator has that type too; <c>Pointer(Func)</c>
    /// is a pointer to a function pointer.</summary>
    private static bool IsFnPtrType(CType t) => t.Unqualified is CType.Func;

    /// <summary>True when the expression (under parens / <c>&amp;</c>) is a bare
    /// function designator — i.e. it renders as an untyped method group.</summary>
    private static bool UnparenIsFunc(CExpr e)
    {
        while (true)
        {
            switch (e)
            {
                case Paren p: e = p.Inner; continue;
                case Unary { Op: UnOp.AddrOf, Operand: { } o }: e = o; continue;
                case VarRef { Sym.Kind: SymKind.Func }: return true;
                default: return false;
            }
        }
    }

    /// <summary>Render a comparison operand. A bare function designator
    /// (<see cref="VarRef"/> of a function, possibly parenthesised) renders as the
    /// method-group address <c>&amp;fn</c>, which C# leaves untyped until a target
    /// type is supplied — a comparison has none, so cast it to its own function-
    /// pointer type. Every other operand passes through unchanged. A function called as it is named has no
    /// target type either, so a callee renders the same way.</summary>
    private string CmpOperand(CExpr e, int p)
        => IsFunctionDesignator(e) ? $"({Cs(e.Type)})({Sub(e, PUnary)})" : Sub(e, p);

    private string ReconcileOne(CExpr e, string from, string to, int p) =>
        from == to || CsImplicitInt(from, to) ? Sub(e, p) : CoercionCast(e, to);

    /// <summary>An emitter-INSERTED conversion cast <c>(to)(e)</c> — usual-arithmetic
    /// operand reconciliation, ternary-arm reconciliation. Applies the same CS0221
    /// rule as <see cref="RenderCast"/>: a constant out of an integer target's range
    /// (<c>x &amp; (ulong)(~1)</c>, <c>cond ? (ulong)(-1) : …</c> — chibi's tag masks)
    /// must be wrapped in <c>unchecked</c>. Cast binds at PUnary — no outer parens.</summary>
    private string CoercionCast(CExpr e, string to)
    {
        e = Promoted(e);
        var text = $"({to})({Sub(e, PUnary)})";
        return IsIntegerCs(to) && IsConstExpr(e) && (HasPromotingUnary(e) || !ConstProvenToFit(e, to))
            ? $"unchecked({text})"
            : text;
    }

    /// <summary>Render a cast. A constant-expression cast to a narrower / unsigned
    /// integer type whose value C# can't prove in range is CS0221 unless wrapped
    /// in <c>unchecked</c> (C# rejects only CONSTANT out-of-range casts; a runtime
    /// cast truncates silently — Lua's <c>cast_byte(~mask)</c>, <c>(size_t)-1</c>,
    /// <c>cast_int(MAX_SIZET / sizeof(t))</c>). A fitting folded constant stays
    /// bare so common output keeps clean; an unfoldable constant expression (a
    /// uint-modular shift, a ulong-wide divide) is wrapped on the
    /// <see cref="IsConstExpr"/> flag alone.</summary>
    private (string, int) RenderCast(Cast c)
    {
        // A void cast outside statement position (where RenderStmtExpr peels it) renders its
        // operand: C# has no void cast, and nothing reads the value.
        if (c.Target.Unqualified is CType.VoidType) { return Render(c.Operand); }
        // A cast that only says the type its operand has already is not needed in C#.
        if (c.UndoesPromotion && c.Target.Unqualified.Equals(c.Operand.Type.Unqualified)) { return Render(c.Operand); }
        // A null pointer converted to an integer is 0 (C11 6.3.2.3p6 leaves the value to the
        // implementation, 0 on every target dotcc models; obmalloc.c's `(uintptr_t)NULL`).
        if (c.Target.Unqualified is CType.Prim { Integer: true } && IsNullPtr(c.Operand))
        {
            return ($"({Cs(c.Target.Unqualified)})0", PUnary);
        }
        // A C cast of a function designator — `(sexp_proc3)fn`, `(sexp)&fn`,
        // chibi's opcode tables — reaches C# as a METHOD-GROUP cast, which only
        // converts to the function's exactly-matching delegate* type (CS8757 on
        // a different shape, CS8812 on an object pointer). Pin the group to its
        // own type first; delegate*→delegate* and delegate*→T* are both legal
        // explicit pointer conversions from there.
        var des = c.Operand;
        while (des is Paren dp) { des = dp.Inner; }
        if (des is Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } } da) { des = da.Operand; }
        if (des is VarRef { Sym.Kind: SymKind.Func } fv && Cs(c.Target) != Cs(fv.Type))
        {
            return ($"({Cs(c.Target)})({Cs(fv.Type)})&{fv.Sym.TargetName}", PUnary);
        }
        if (RenderFloat128Conversion(c) is { } quad) { return quad; }
        // A complex converted to a real type is its real part (C11 6.3.1.7p2), and to _Bool
        // whether either part is not zero (6.3.1.2): System.Numerics.Complex converts to neither.
        if (c.Operand.Type.Unqualified is CType.ComplexType && c.Target.Unqualified is not CType.ComplexType)
        {
            return c.Target.Unqualified is CType.Prim { Name: "_Bool" }
                ? ($"(CBool)({Sub(c.Operand, PPostfix)} != System.Numerics.Complex.Zero)", PUnary)
                : ($"({Cs(c.Target)}){Sub(c.Operand, PPostfix)}.Real", PUnary);
        }
        if (IsNativeToManagedFnPtr(c.Target, c.Operand)) { return (FnPtrConversion(c.Target.Unqualified, c.Operand), PUnary); }
        if (!c.InRange && c.Target.Unqualified is CType.Prim { Integer: true, FillsStorage: false } narrow && RenderWrap(c.Operand, narrow) is { } wrapped)
        {
            return wrapped;
        }
        if (c.Target.Unqualified is CType.Prim to)
        {
            c = c with { Operand = Promoted(c.Operand) };
            if (to.Name != "_Bool") { c = c with { Operand = DecayBool(c.Operand) }; }
        }
        var operandText = Sub(c.Operand, PUnary);
        var targetText = Cs(c.Target);
        // `(System.UInt128)*a` parses as a MULTIPLICATION in C#: a cast to a NON-keyword type followed by a unary
        // `*`, `-`, `+` or `&` is ambiguous with the binary operator, so the operand is parenthesized there (a keyword
        // type, `(ulong)-1`, is unambiguous and keeps its shape).
        if (operandText.Length > 0 && operandText[0] is '*' or '-' or '+' or '&' && IsBareTypeName(targetText))
        {
            operandText = $"({operandText})";
        }
        var text = $"({targetText}){operandText}";
        if (c.Target.Unqualified is CType.Prim { Integer: true } pt
            && IsConstExpr(c.Operand)
            && (HasPromotingUnary(c.Operand) || !ConstProvenToFit(c.Operand, Cs(pt))))
        {
            return ($"unchecked({text})", PPrimary);
        }
        return (text, PUnary);
    }

    /// <summary>A conversion to an integer type narrower than the C# type that carries it (zig's <c>u5</c> in a
    /// <c>byte</c>), which wraps at its own width: the low bits, masked out, or for a signed type shifted up to the sign bit
    /// of what C# computes in and back. Null when the type of <paramref name="value"/> or the constant it is says that it
    /// fits, so a plain cast does.</summary>
    private (string, int)? RenderWrap(CExpr value, CType.Prim to)
    {
        if (value.Type.Unqualified is not CType.Prim { Integer: true } own || CType.Widens(own, to)) { return null; }
        value = Promoted(value);
        var from = value.Type;
        if (TryConstInt(value, out var k) || TryConstIntExact(value, out k))
        {
            return to.Holds(k) ? null : ($"({Cs(to)}){to.Wrap(k)}", PUnary);
        }
        var (inv, computed) = (System.Globalization.CultureInfo.InvariantCulture, to.Computed);
        // The operand in the type C# computes in. A mask below `int` applies to any type, and the cast to the carrier follows.
        string Operand(int prec) => Cs(from) == Cs(computed) || !to.Signed && to.Bytes < 4 ? Sub(value, prec) : $"({Cs(computed)}){Sub(value, PUnary)}";
        string text;
        int textPrec;
        if (to.Signed)
        {
            var shift = (computed.Bits - to.Bits).ToString(inv);
            (text, textPrec) = ($"{Operand(PShift)} << {shift} >> {shift}", PShift);
        }
        else
        {
            var mask = to.Bits switch
            {
                < 32 => to.Range.Max.ToString(inv) + (Cs(from) == "System.UInt128" ? "u" : ""),
                < 64 => to.Range.Max.ToString(inv) + "UL",
                _ => $"((System.UInt128.One << {to.Bits.ToString(inv)}) - 1)",
            };
            (text, textPrec) = ($"{Operand(PBitAnd)} & {mask}", PBitAnd);
        }
        if (IsConstExpr(value)) { (text, textPrec) = ($"unchecked({text})", PPrimary); }
        return to.Bytes < 4 ? ($"({Cs(to)}){(textPrec < PUnary ? $"({text})" : text)}", PUnary) : (text, textPrec);
    }

    /// <summary>A conversion to or from the runtime's binary128 <c>Float128</c> that its C# conversion operators would get
    /// wrong (task #214), or <c>null</c> for one they get right. Its operators convert through <c>long</c> and
    /// <c>double</c>, so a <c>u64</c> above 2^53 would reach it through <c>double</c> (losing bits), a 128-bit integer
    /// has no route, and <c>(float)q</c> resolves to the <c>long</c> operator (truncating the fraction). Those use the
    /// runtime's exact named conversions instead; <c>f128</c> to <c>f32</c> goes through <c>double</c>, whose 53 bits
    /// (at least twice <c>float</c>'s 24, plus 2) make the double rounding innocuous.</summary>
    private (string, int)? RenderFloat128Conversion(Cast c)
    {
        var to = c.Target.Unqualified;
        var from = c.Operand.Type?.Unqualified;
        static string? Wide(CType? t) => t switch
        {
            CType.Prim { Integer: true, Bytes: 16, Signed: true } => "Int128",
            CType.Prim { Integer: true, Bytes: 16, Signed: false } => "UInt128",
            CType.Prim { Integer: true, Bytes: 8, Signed: false } => "UInt64",
            _ => null,
        };
        if (to is CType.Float128Type && Wide(from) is { } fromWide)
        {
            return ($"Float128.From{fromWide}({Sub(c.Operand, PAssign)})", PPrimary);
        }
        if (from is CType.Float128Type && Wide(to) is { } toWide)
        {
            return ($"Float128.To{toWide}({Sub(c.Operand, PAssign)})", PPrimary);
        }
        if (from is CType.Float128Type && to == CType.Float)
        {
            return ($"(float)(double){Sub(c.Operand, PUnary)}", PUnary);
        }
        return null;
    }

    /// <summary>True when a constant expression applies <c>~</c>: C# evaluates it on the operand PROMOTED to <c>int</c>
    /// (<c>~(byte)0</c> is <c>-1</c>, zig's <c>~@as(u8, 0)</c> is 255), and the folder cannot see through the inner cast to
    /// prove it fits, so the narrowing cast is wrapped in <c>unchecked</c> (std.bit_set's
    /// <c>.full = .{ .mask = ~@as(MaskInt, 0) }</c>). A negation folds the way C# computes it, so it needs no such rule.</summary>
    private static bool HasPromotingUnary(CExpr e) => e switch
    {
        Unary { Op: UnOp.BitNot } => true,
        Unary u => HasPromotingUnary(u.Operand),
        Paren p => HasPromotingUnary(p.Inner),
        Cast c => HasPromotingUnary(c.Operand),
        Binary b => HasPromotingUnary(b.Left) || HasPromotingUnary(b.Right),
        _ => false,
    };

    /// <summary>True when <paramref name="e"/> is a C constant expression — only
    /// literals, enum constants, <c>sizeof</c>, and operators over constant
    /// operands; no variable reads or calls. Gates the <c>unchecked</c> wrapper
    /// above for constants the folder can't reduce to a value.</summary>
    private static bool IsConstExpr(CExpr e) => e switch
    {
        LitInt or LitFloat or SizeOfExpr or EnumConstRef => true,
        Paren p => IsConstExpr(p.Inner),
        ComptimeFold cf => cf.Resolved is { } r && IsConstExpr(r),
        Cast c => IsConstExpr(c.Operand),
        Unary u => u.Op is UnOp.Plus or UnOp.Neg or UnOp.BitNot or UnOp.LogNot && IsConstExpr(u.Operand),
        Binary { Op: not (BinOp.LogAnd or BinOp.LogOr) } b => IsConstExpr(b.Left) && IsConstExpr(b.Right),
        CondExpr t => IsConstExpr(t.Cond) && IsConstExpr(t.Then) && IsConstExpr(t.Else),
        _ => false,
    };

    /// <summary>Render a pinned global/static array's backing store. A scalar /
    /// struct element uses the generic <c>GlobalArrayFrom&lt;T&gt;</c> /
    /// <c>GlobalArrayZeroed&lt;T&gt;</c>; a pointer element (a C# generic type
    /// argument can't be a pointer — CS0306) round-trips through a pinned
    /// <c>nint[]</c> reinterpreted as <c>T**</c>; a function-pointer element uses
    /// the non-generic <c>PinFnPtrArray</c> (delegate* can't be a type argument
    /// either).</summary>
    private string PinnedArrayText(PinnedArray pa)
    {
        var elemCs = Cs(pa.Element);
        if (pa.Elems is null)
        {
            return ZeroedArrayText(pa.Element, pa.Count is { } c ? Expr(c) : "0");
        }
        if (pa.Element.Unqualified is CType.Func)
        {
            // The array interpreter zero-fills a short initializer with integer 0,
            // which a delegate* slot can't take implicitly, so spell it null.
            var fns = pa.Elems.Select(e => e is LitInt { Value: 0 } ? "null" : Expr(e));
            return $"({elemCs}*)Libc.PinFnPtrArray(new {elemCs}[]{{ {string.Join(", ", fns)} }})";
        }
        if (pa.Element.Unqualified is CType.Pointer)
        {
            var ptr = string.Join(", ", pa.Elems.Select(e => $"(nint)({Expr(e)})"));
            return $"({elemCs}*)Libc.GlobalArrayFrom<nint>(new nint[]{{ {ptr} }})";
        }
        var vals = string.Join(", ", pa.Elems.Select(e => Coerced(e, pa.Element)));
        // const-driven RVA: a const primitive array (incl. a const #embed blob) is
        // read-only, so point straight at the PE .rodata blob via Libc.L — the
        // zero-copy string-literal path (Roslyn RVA-folds an all-constant
        // `new T[]{…}` in a ReadOnlySpan<T> position: no alloc, no GC root, no
        // startup copy) — instead of the writable GlobalArrayFrom POH copy. Both
        // forms return T*, so the global's type and every use are unchanged. Sound
        // because writing to a const object is UB and the const-correctness check
        // rejects in-source writes; reads / sizeof / address-of are unaffected.
        // GUARD: only when every element is a compile-time constant — otherwise
        // Roslyn allocates a transient heap array and L() would return a pointer
        // into it (dangling). `byte` keeps the non-generic L (the string-literal
        // form); other primitives use the generic L<T> (LP64 little-endian).
        if (pa.Element.IsConst && pa.Element.Unqualified is CType.Prim && pa.Elems.All(IsRvaConstant))
        {
            return elemCs == "byte"
                ? $"Libc.L(new byte[]{{ {vals} }})"
                : $"Libc.L<{elemCs}>(new {elemCs}[]{{ {vals} }})";
        }
        return $"Libc.GlobalArrayFrom<{elemCs}>(new {elemCs}[]{{ {vals} }})";
    }

    /// <summary>A pinned, zeroed global array of <paramref name="count"/> elements of
    /// <paramref name="element"/> type. A pointer or function-pointer element can't be a
    /// type argument (CS0306); both are pointer-sized, so a zeroed <c>nint</c> block
    /// reinterprets cleanly.</summary>
    internal string ZeroedArrayText(CType element, string count)
    {
        var elemCs = Cs(element);
        return element.Unqualified is CType.Pointer or CType.Func
            ? $"({elemCs}*)Libc.GlobalArrayZeroed<nint>({count})"
            : $"Libc.GlobalArrayZeroed<{elemCs}>({count})";
    }

    /// <summary>Store <paramref name="pa"/>'s elements into the array storage at
    /// <paramref name="at"/>, allocated earlier by <see cref="ZeroedArrayText"/>: the
    /// deferred half of a global array whose elements mention objects. A pointer or
    /// function-pointer element goes through <c>nint</c>, as the storage does.</summary>
    internal string ArrayFillText(PinnedArray pa, string at)
    {
        var prev = _staticInit;
        _staticInit = true;
        try
        {
            var elems = pa.Elems ?? [];
            if (IsPointerType(pa.Element))
            {
                var ptrs = string.Join(", ", elems.Select(e => ArrayMemberElem(e, pa.Element)));
                return $"Libc.GlobalArrayFill<nint>((nint*){at}, new nint[]{{ {ptrs} }})";
            }
            var elemCs = Cs(pa.Element);
            var vals = string.Join(", ", elems.Select(e => Coerced(e, pa.Element)));
            return $"Libc.GlobalArrayFill<{elemCs}>({at}, new {elemCs}[]{{ {vals} }})";
        }
        finally { _staticInit = prev; }
    }

    /// <summary>True when a static initializer mentions an object (a variable, not a
    /// function or constant) anywhere: in C only by address (C11 6.6p9), so its storage
    /// must exist before the initializer runs. Conservative: a node this does not know
    /// counts as mentioning one, which only defers the initializer.</summary>
    private static bool MentionsObject(CExpr e) => e switch
    {
        VarRef v => v.Sym.Type.Unqualified is not CType.Func,
        LitInt or LitFloat or LitBool or LitStr or LitU16Str or LitU32Str or EnumConstRef or NullPtr or DefaultLit
            or SizeOfExpr or OffsetOf or IrBuilder.EmbedData => false,
        Paren p => MentionsObject(p.Inner),
        ComptimeFold cf => MentionsObject(cf.Inner),
        Cast c => MentionsObject(c.Operand),
        BitCast bc => MentionsObject(bc.Operand),
        Unary u => MentionsObject(u.Operand),
        Binary b => MentionsObject(b.Left) || MentionsObject(b.Right),
        CondExpr t => MentionsObject(t.Cond) || MentionsObject(t.Then) || MentionsObject(t.Else),
        Index ix => MentionsObject(ix.Base) || MentionsObject(ix.Idx),
        Member m => MentionsObject(m.Base),
        CommaOp co => co.Items.Any(MentionsObject),
        CommaSeq cs => cs.Items.Any(MentionsObject),
        StructInit si => si.Members.Any(m => MentionsObject(m.Value)),
        ArrayValue av => av.Elems.Any(MentionsObject),
        PinnedArray pa => pa.Elems is { } es && es.Any(MentionsObject),
        _ => true,
    };

    /// <summary>An array element that lowers to a C# compile-time constant — the
    /// precondition for Roslyn to RVA-fold the backing <c>new T[]{…}</c> into the
    /// PE data section (so <see cref="PinnedArrayText"/> can point at it via
    /// <c>Libc.L</c>). Numeric literals only; anything else keeps the writable copy.</summary>
    private static bool IsRvaConstant(CExpr e) => e is LitInt or LitFloat;

    /// <summary>Render a positional aggregate initializer as a C# object
    /// initializer — <c>new Point { x = 3, y = 4 }</c>. Each value is coerced to
    /// its field type (C's implicit store conversion); unsupplied trailing fields
    /// are omitted, so C# zero-fills them (C's partial-init rule).</summary>
    private string StructInitText(StructInit si)
    {
        var sb = new StringBuilder("new ").Append(Cs(si.Type)).Append(" { ");
        var written = 0;
        for (var i = 0; i < si.Members.Count; i++)
        {
            var m = si.Members[i];
            // A field of size zero (`void` included) has no storage, but its value's effects run at its place in the initializer
            // (GH #483), through the setter that stores nothing (StructText).
            if (IsZeroSize(m.FieldType))
            {
                if (!HasEffect(m.Value) || si.Type.Unqualified is not CType.Named holder) { continue; }
                _zeroInitFields.Add((holder.Name, m.Name));
                if (written++ > 0) { sb.Append(", "); }
                sb.Append(DotCC.EmitHelpers.Id(m.Name)).Append(" = ").Append(ZeroSizeInitValue(m));
                continue;
            }
            if (m.FieldType.Unqualified is CType.Array) { continue; }   // an array member goes through the init helper below
            if (written++ > 0) { sb.Append(", "); }
            sb.Append(DotCC.EmitHelpers.Id(m.Name)).Append(" = ").Append(Coerced(m.Value, m.FieldType));
        }
        var obj = sb.Append(" }").ToString();
        // Array members can't be assigned in an object initializer; route their
        // contents through the struct's init helper (see ArrayMemberInitHelper).
        // A flexible or zero-length array member has no storage: an empty initializer for
        // it stores nothing, and elements for it are split off a static object's
        // initializer (GlobalVar.Flexible) or rejected elsewhere before codegen.
        if (si.Members.Any(m => m.FieldType.Unqualified is CType.Array za && FlatCount(za) == 0 && !IsZeroSize(za.FlatElement)
                && m.Value is ArrayValue { Elems.Count: > 0 }))
        {
            throw new IrUnsupportedException("initialized flexible array member outside a static object");
        }
        var arrays = si.Members.Where(m => m.FieldType.Unqualified is CType.Array && !IsZeroSize(m.FieldType)).ToList();
        if (arrays.Count == 0) { return obj; }
        if (si.Type.Unqualified is CType.Named named) { _arrayInitTypes.Add(named.Name); }
        var spans = arrays.Select(m => $"{DotCC.EmitHelpers.Id(m.Name)}: {ArrayMemberSpan(m)}");
        return $"{Cs(si.Type)}.{ArrayInitHelper}({obj}, {string.Join(", ", spans)})";
    }

    /// <summary>The value the setter of a left-out field takes: the value itself, or for an array the elements, each
    /// evaluated in order.</summary>
    private string ZeroSizeInitValue(FieldInit member) => member.FieldType.Unqualified switch
    {
        CType.VoidType => AsUnit(member.Value),
        CType.Array when member.Value is ArrayValue av => $"Unit.Of({string.Join(", ", av.Elems.Select(e =>
            e.Type.Unqualified is CType.VoidType ? AsUnit(e) : Coerced(e, av.Element)))})",
        CType.Array => $"Unit.Of((nint)({Expr(member.Value)}))",
        _ => Coerced(member.Value, member.FieldType),
    };

    /// <summary><paramref name="value"/> as a value C# can pass on. A <c>void</c> one, which C# has no value for, is run at
    /// its own place among the operands around it and gives a <c>Unit</c>. A pointer, an array of no elements included, is no
    /// C# type argument, so it goes as its word.</summary>
    private string AsUnit(CExpr value) => value.Type.Unqualified switch
    {
        CType.VoidType => VoidAsUnit(PeelDiscard(value)),
        CType.Array or CType.Pointer or CType.Func => $"Unit.Of((nint)({Expr(value)}))",
        _ => $"Unit.Of({Expr(value)})",
    };

    /// <summary>A <c>void</c> value as a <c>Unit</c> (<see cref="AsUnit"/>), taken apart rather than put into a lambda: one
    /// that captured a local whose address is taken would not compile (CS1686), and <c>bump(&amp;c)</c> has such a local
    /// wherever it stands (<c>try bump(&amp;c)</c>, <c>if (x) bump(&amp;c) else {}</c>). A shape with no such form is
    /// refused.</summary>
    private string VoidAsUnit(CExpr value)
    {
        switch (value)
        {
            case { Type.Unqualified: not CType.VoidType }: return AsUnit(value);
            case var trap when IsUnreachableCall(trap):
                return $"(true ? {UnreachableThrow(trap)} : default({IrModule.UnitName}))";
            // Neither arm may be hoisted, and the condition runs after the operands to its left.
            case CondExpr choice:
                return NoHoist(() => $"({Parenthesized(Truth(choice.Cond), PCond + 1)} ? {AsUnit(choice.Then)} : {AsUnit(choice.Else)})");
            case CommaOp comma: return UnitSequence(comma.Items);
            case var call when IsStmtExpr(call):
                return UnitCall(call) ?? throw new IrUnsupportedException(
                    $"a `void` call of this shape (more than {MaxFuncParams} operands, or no plain call) where its value is stored: "
                    + "make the call a statement of its own, and store `{}`");
            // What is left has a `Unit` in the runtime: `try`, `catch`, `orelse`, `.?`.
            default: return HasEffect(value) ? Expr(value) : $"default({IrModule.UnitName})";
        }
    }

    /// <summary>The effects of <paramref name="values"/> in order, as one expression that gives a <c>Unit</c>.</summary>
    private string UnitSequence(IEnumerable<CExpr> values)
    {
        var units = values.Where(HasEffect).Select(AsUnit).ToList();
        if (units.Count == 0) { return $"default({IrModule.UnitName})"; }
        var text = units[^1];
        for (var i = units.Count - 2; i >= 0; i--) { text = $"Unit.After({units[i]}, {text})"; }
        return text;
    }

    /// <summary>The most parameters a <c>System.Func</c> takes.</summary>
    private const int MaxFuncParams = 16;

    /// <summary>A <c>void</c> call, of a function or of a runtime helper, as an expression whose value is a <c>Unit</c>: a
    /// static lambda makes the call, and takes its operands (and a computed callee) as parameters, evaluated in their order,
    /// each at the type that the function or the helper takes it at.
    /// It captures nothing, since a lambda may not capture a local whose address is taken (CS1686), as <c>bump(&amp;c)</c>
    /// does with <c>c</c>. A pointer travels as <c>nint</c>, being no C# type argument. Null for an expression that is not
    /// such a call, or one with more operands than a <c>System.Func</c> has parameters.</summary>
    private string? UnitCall(CExpr value)
    {
        var lambdaTypes = new List<string>();
        var passed = new List<string>();
        var call = Unparen(value) switch
        {
            // A function pointer in a variable is a value to pass on, as a computed callee is.
            Call { CalleeSym: { Kind: SymKind.Var or SymKind.Param } variable } c
                => Indirect(new VarRef(variable) { Type = variable.Type, IsLValue = true }, c.Args, c.ParamTypes),
            Call { ElementArg: null } c => c with { Args = PassAll(c.Args, c.ParamTypes) },
            IndirectCall ic => Indirect(ic.Callee, ic.Args, ic.ParamTypes),
            ZigMemCall zm => zm with { Args = zm.Args.Select((a, i) => PassAt(a, i == 1 && zm.Method == "Set" ? zm.Element : null)).ToList() },
            ZigListCall zl => zl with { Recv = PassReceiver(zl.Recv), Args = zl.Args.Select((a, i) => PassAt(a, ListParameter(zl, i))).ToList() },
            FreeCall fc => fc with { Receiver = PassOptional(fc.Receiver), FbaCtx = PassOptional(fc.FbaCtx), SliceExpr = PassOwn(fc.SliceExpr) },
            DestroyCall dc => dc with { Receiver = PassOptional(dc.Receiver), FbaCtx = PassOptional(dc.FbaCtx), Ptr = PassOwn(dc.Ptr) },
            _ => (CExpr?)null,
        };
        if (call is null || passed.Count > MaxFuncParams) { return null; }

        // Nothing of the body may be hoisted: it names the lambda's parameters.
        var body = NoHoist(() => Expr(call));
        var names = string.Join(", ", passed.Select((_, i) => $"__a{i}"));
        return $"((System.Func<{string.Join(", ", lambdaTypes.Append(IrModule.UnitName))}>)(static ({names}) => {{ {body}; return default; }}))({string.Join(", ", passed)})";

        // An operand at the type its parameter has.
        CExpr Pass(CExpr operand, CType type)
        {
            var name = $"__a{passed.Count}";
            var pointer = type.IsPointerLowered || type.Unqualified is CType.Array;   // an array goes as the pointer to its elements
            lambdaTypes.Add(pointer ? "nint" : Cs(type.Unqualified));
            passed.Add(pointer ? $"(nint)({CoercedArg(operand, type)})" : IsVoidParam(operand.Type) ? AsUnit(operand) : CoercedArg(operand, type));
            return pointer ? new Cast(type, new NameRef(name) { Type = CType.ULong }) { Type = type } : new NameRef(name) { Type = type };
        }

        // An operand of a runtime helper, at its own type where the helper's is not known. A constant stays where it is, for
        // the helper to convert. A `void` element is a `Unit` to the helper.
        CExpr PassAt(CExpr operand, CType? type)
            => IsConstantOperand(operand) || type is null && IsVoidParam(operand.Type) ? operand
                : Pass(operand, IsVoidParam(operand.Type) ? new CType.Named(IrModule.UnitName) : type?.Unqualified ?? operand.Type);

        CExpr PassOwn(CExpr operand) => PassAt(operand, null);

        CExpr? PassOptional(CExpr? operand) => operand is null ? null : PassOwn(operand);

        // C# has no `void` parameter, so a call leaves such an argument out (CallText).
        List<CExpr> PassAll(IReadOnlyList<CExpr> args, IReadOnlyList<CType>? types)
            => args.Select((a, i) => types is null || i >= types.Count ? PassOwn(a) : IsVoidParam(types[i]) ? a : Pass(a, types[i])).ToList();

        IndirectCall Indirect(CExpr callee, IReadOnlyList<CExpr> args, IReadOnlyList<CType>? types)
        {
            types ??= FuncParams(callee.Type);
            return new IndirectCall(Pass(callee, callee.Type), PassAll(args, types), types) { Type = value.Type };
        }

        // A list the call changes in place goes by its address.
        CExpr PassReceiver(CExpr receiver)
        {
            if (receiver.Type.Unqualified is CType.Pointer || !ExprOperands.NamesObject(receiver)) { return PassOwn(receiver); }
            var pointer = new CType.Pointer(receiver.Type);
            return new Unary(UnOp.Deref, Pass(new Unary(UnOp.AddrOf, receiver) { Type = pointer }, pointer)) { Type = receiver.Type, IsLValue = true };
        }
    }

    /// <summary>Whether <paramref name="e"/> is a constant or names something of the runtime (<c>stderr</c>), so a static
    /// lambda can evaluate it.</summary>
    private static bool IsConstantOperand(CExpr e) => e switch
    {
        LitInt or LitFloat or LitBool or LitStr or LitU16Str or LitU32Str or EnumConstRef or NullPtr or DefaultLit or SizeOfExpr => true,
        VarRef v => v.Sym is { IsGlobal: true, FromSystemHeader: true },
        Paren p => IsConstantOperand(p.Inner),
        Cast c => IsConstantOperand(c.Operand),
        _ => false,
    };

    /// <summary>The parameter types of a function or function pointer type, or null when <paramref name="type"/> is neither.</summary>
    private static IReadOnlyList<CType>? FuncParams(CType type) => type.Unqualified switch
    {
        CType.Func f => f.Params,
        CType.Pointer { Pointee.Unqualified: CType.Func f } => f.Params,
        _ => null,
    };

    /// <summary>The contents an array member is given, as the span its init helper copies in: the elements of an
    /// <see cref="ArrayValue"/>, or, for an array that lives somewhere (zig copies one by value, <c>.k = table</c>), a view
    /// of its storage.</summary>
    private string ArrayMemberSpan(FieldInit member)
    {
        if (member.Value is ArrayValue av)
        {
            return $"[{string.Join(", ", av.Elems.Select(e => ArrayMemberElem(e, av.Element)))}]";
        }
        var flat = ((CType.Array)member.FieldType.Unqualified).FlatElement;
        var elem = IsPointerType(flat) ? "nint" : Cs(flat);
        return $"new System.ReadOnlySpan<{elem}>({Expr(member.Value)}, {FlatCount(member.FieldType)})";
    }

    /// <summary>The runtime's <c>terminator</c> argument for a slice that owns an element past its length.</summary>
    private static string TerminatorArg(bool terminated) => terminated ? ", 1" : "";

    /// <summary>The element pointer of a flexible or zero-length array member (GH #246):
    /// the object's address plus the member's offset in the layout model, which places it
    /// after the members before it, aligned to its element. The base is a pointer
    /// (<c>p-&gt;fam</c>), a global (through <c>Unsafe.AsPointer</c>, as <c>&amp;global</c>
    /// is) or an addressable local.</summary>
    private string FlexibleMemberAddress(Member m, CType.Array member)
    {
        var owner = (m.Arrow ? (m.Base.Type.Unqualified as CType.Pointer)?.Pointee : m.Base.Type)?.Unqualified as CType.Named
            ?? throw new IrUnsupportedException($"a left-out member '{m.Field}' of a non-struct");
        var offset = MemberOffset(owner.Name, m.Field);
        var at = m.Arrow ? $"(byte*){Sub(m.Base, PUnary)}"
            // A base that is itself left out (`u.__payload.z`, `s.r[1].e`) is reached by its own address.
            : IsZeroSizeAccess(Unparen(m.Base)) ? $"(byte*){ZeroSizeAddress(m.Base, new CType.Pointer(m.Base.Type))}"
            : RootsAtGlobal(m.Base) ? $"(byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref {BareLValue(m.Base)})"
            : m.Base.IsLValue ? $"(byte*)&{BareLValue(m.Base)}"
            : throw new IrUnsupportedException(member.Slots is null or 0 && _module?.FieldOf(m)?.Type.Unqualified is not CType.Array
                ? $"the address of field '{m.Field}' of size zero of a struct value that has no address"
                : $"flexible array member '{m.Field}' of a struct value that has no address");
        return $"({Cs(member.FlatElement)}*)({at} + {offset})";
    }

    /// <summary>A static object whose initializer gives its flexible array member
    /// elements (GH #246): a zeroed native block sized for the struct and the elements
    /// (at least the struct's size), and the C variable as a ref-returning property over
    /// it, so reads, stores, <c>&amp;x</c> and member access go through the reference; both
    /// go to <paramref name="storage"/>. A helper stores the struct part at the block's
    /// start and each element at the member's offset, called from a field in
    /// <paramref name="globals"/>, since its values may take other objects'
    /// addresses.</summary>
    private void FlexibleGlobal(GlobalVar g, FlexibleTail flex, string fieldType, string? initText,
        StringBuilder storage, StringBuilder globals)
    {
        var owner = g.Sym.Type.Unqualified as CType.Named
            ?? throw new IrUnsupportedException($"'{g.Sym.Name}': a flexible array member initializer for a non-struct");
        var offset = MemberOffset(owner.Name, flex.Field);
        var elemSize = _module?.SizeOfConst(flex.Element) ?? 0;
        var size = System.Math.Max(_module?.SizeOfConst(g.Sym.Type) ?? 0, offset + elemSize * flex.Elems.Count);
        var mem = "__fam_" + g.Sym.TargetName;
        var elem = Cs(flex.Element);
        storage.Append($"    private static readonly unsafe byte* {mem} = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed({size});\n");
        storage.Append($"    public static unsafe ref {fieldType} {g.Sym.TargetName} => ref *({fieldType}*){mem};\n");
        globals.Append($"    private static unsafe bool {mem}_init()\n    {{\n");
        globals.Append($"        var p = {mem};\n");
        if (initText is not null) { globals.Append($"        *({fieldType}*)p = {initText};\n"); }
        globals.Append($"        var tail = ({elem}*)(p + {offset});\n");
        for (var i = 0; i < flex.Elems.Count; i++)
        {
            globals.Append($"        tail[{i}] = {StaticInit(flex.Elems[i], flex.Element)};\n");
        }
        globals.Append("        return true;\n    }\n");
        globals.Append($"    internal static readonly bool {mem}_filled = {mem}_init();\n");
    }

    /// <summary>The most stores <see cref="InPlaceStructInit"/> puts in one method. A compiler's
    /// cost grows faster than a method's size: CPython's runtime state, 13,000 stores in one
    /// method (twice), took clang 25 GB when the browser build compiled it ahead of time.</summary>
    private const int StoresPerInitPart = 512;

    /// <summary>A static struct or union object's initializer as stores into its storage: a
    /// helper that stores each member through a pointer to the object, called from a field in
    /// <paramref name="globals"/> so it runs at the object's place in the initialization order.
    /// The object's storage is zero before any initializer runs (C11 6.7.9p10), so a zero
    /// member stores nothing. Past <see cref="StoresPerInitPart"/> stores the helper calls parts
    /// <c>{name}__init1</c>, <c>{name}__init2</c>, ..., each storing a slice through the pointer
    /// it is handed.</summary>
    private void InPlaceStructInit(string name, string fieldType, StructInit si, StringBuilder globals)
    {
        var stores = new List<string>();
        StoreMembers(stores, "__o->", si);
        globals.Append($"    private static unsafe bool {name}__init()\n    {{\n");
        globals.Append($"        var __o = ({fieldType}*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref {name});\n");
        if (stores.Count <= StoresPerInitPart)
        {
            foreach (var store in stores) { globals.Append($"        {store}\n"); }
            globals.Append("        return true;\n    }\n");
        }
        else
        {
            var parts = (stores.Count + StoresPerInitPart - 1) / StoresPerInitPart;
            for (var p = 1; p <= parts; p++) { globals.Append($"        {name}__init{p}(__o);\n"); }
            globals.Append("        return true;\n    }\n");
            for (var p = 1; p <= parts; p++)
            {
                globals.Append($"    private static unsafe void {name}__init{p}({fieldType}* __o)\n    {{\n");
                foreach (var store in stores.Skip((p - 1) * StoresPerInitPart).Take(StoresPerInitPart)) { globals.Append($"        {store}\n"); }
                globals.Append("    }\n");
            }
        }
        globals.Append($"    internal static readonly bool {name}__filled = {name}__init();\n");
    }

    /// <summary>The stores <see cref="InPlaceStructInit"/> makes for one aggregate, one statement each
    /// into <paramref name="stores"/>: each member of
    /// <paramref name="si"/> is stored at <paramref name="prefix"/> plus its name, a nested
    /// struct or union member member by member, an array member element by element (a
    /// <c>fixed</c> buffer indexed directly, an <c>[InlineArray]</c> through its element
    /// pointer, as <see cref="ArrayMemberInitHelper"/> does).</summary>
    private void StoreMembers(List<string> stores, string prefix, StructInit si)
    {
        foreach (var m in si.Members)
        {
            // A field of size zero stores nothing, but its value's effects run at its place (GH #483).
            if (IsZeroSize(m.FieldType))
            {
                var values = m.Value is ArrayValue zeroes ? zeroes.Elems.Select(e => (e, zeroes.Element)) : [(m.Value, m.FieldType)];
                foreach (var (value, type) in values)
                {
                    if (!HasEffect(value)) { continue; }
                    var text = StaticInit(value, type);
                    stores.Add(value is Call or IndirectCall ? $"{text};" : $"_ = {text};");
                }
                continue;
            }
            var at = prefix + DotCC.EmitHelpers.Id(m.Name);
            switch (m.Value)
            {
                // Not into a packed property: C# gives a copy of its value, so that one is stored whole (the default).
                case StructInit nested when m.FieldType.Unqualified is CType.Named && !IsPackedProperty(si.Type, m.Name):
                    StoreMembers(stores, at + ".", nested);
                    break;
                case ArrayValue av:
                    if (FlatCount(m.FieldType) == 0)
                    {
                        if (av.Elems.Count > 0) { throw new IrUnsupportedException("initialized flexible array member outside a static object"); }
                        break;
                    }
                    var elemCs = Cs(av.Element);
                    var slot = IsFixedBufferType(elemCs) ? at : $"(({elemCs}*)&{at})";
                    if (elemCs is "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
                        && ConstantRun(av) is { } run)
                    {
                        // One copy from read-only data (`L` over a u8 literal or a constant array of a
                        // C# primitive is the PE's own bytes) instead of a store per element: a string's
                        // characters in CPython's static objects were 6,700 single-byte stores in one
                        // method. A byte run that is ASCII is spelled as the string it is.
                        var elems = av.Elems.Take(run).ToList();
                        var source = av.Element.SizeOf == 1
                            && DotCC.EmitHelpers.U8Literal(elems.Select(e => (int)((((LitInt)e).Value ?? 0) & 0xFF)).ToList()) is { } u8
                                ? u8
                                : $"new {elemCs}[] {{ {string.Join(", ", elems.Select(e => StaticInit(e, av.Element)))} }}";
                        stores.Add($"System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned({slot}, L({source}), {run} * (uint)sizeof({elemCs}));");
                        break;
                    }
                    for (var i = 0; i < av.Elems.Count; i++)
                    {
                        var e = av.Elems[i];
                        if (e is StructInit esi) { StoreMembers(stores, $"{slot}[{i}].", esi); }
                        else if (!IsZeroStore(e)) { stores.Add($"{slot}[{i}] = {StaticInit(e, av.Element)};"); }
                    }
                    break;
                // An array that lives somewhere (a zig constant's static), copied as `ArrayMemberSpan` copies one.
                case var source when m.FieldType.Unqualified is CType.Array { FlatElement: var cell }:
                    var cellCs = Cs(cell);
                    var into = IsFixedBufferType(cellCs) ? at : $"&{at}";
                    stores.Add($"System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned({into}, {StaticInit(source, source.Type)}, {FlatCount(m.FieldType)} * (uint)sizeof({cellCs}));");
                    break;
                default:
                    if (!IsZeroStore(m.Value)) { stores.Add($"{at} = {StaticInit(m.Value, m.FieldType)};"); }
                    break;
            }
        }
    }

    /// <summary>The element count up to the last non-zero element of an integer array member whose
    /// elements are all integer constants, when there are at least two (one copy reaches the member
    /// once where each store walks its whole member path again); null otherwise. The zero tail past
    /// it is left to the object's zeroed storage.</summary>
    private static int? ConstantRun(ArrayValue av)
    {
        const int MinRun = 2;
        if (av.Element.Unqualified is not CType.Prim { IsInteger: true } || av.Elems.Count < MinRun) { return null; }
        var run = 0;
        for (var i = 0; i < av.Elems.Count; i++)
        {
            if (av.Elems[i] is not LitInt li) { return null; }
            if (li.Value != 0) { run = i + 1; }
        }
        return run >= MinRun ? run : null;
    }

    /// <summary>Whether a static member's value is an integer zero or a null pointer, which the
    /// object's zeroed storage already holds.</summary>
    private static bool IsZeroStore(CExpr e) => e is LitInt { Value: 0 } || IsNullPtr(e);

    /// <summary>One element of an array member's init span, coerced to the element
    /// type, or carried as <c>nint</c> for a pointer / function-pointer element.</summary>
    private string ArrayMemberElem(CExpr e, CType elem)
    {
        if (!IsPointerType(elem)) { return Coerced(e, elem); }
        // Through the element's own pointer type first: `&fn` has no type until it
        // meets a function-pointer target (CS8812).
        return e is LitInt { Value: 0 } ? "0" : $"(nint)({Cs(elem)})({Coerced(e, elem)})";
    }

    // ---- comma operator --------------------------------------------------

    /// <summary>True when a pointer-shaped type can't be a ValueTuple element or a
    /// <c>Func&lt;&gt;</c> type argument (CS0306) — it must round-trip through
    /// <c>nint</c> in those forms. Covers raw pointers, function pointers, and a
    /// decayed array.</summary>
    /// <summary>A cast target C# may read as an EXPRESSION: an identifier or dotted name (<c>System.UInt128</c>), not a
    /// keyword type (<c>ulong</c>) or a pointer / generic type (<c>byte*</c>), which only a type can be.</summary>
    private static bool IsBareTypeName(string t) =>
        !CSharpKeywordTypes.Contains(t) && t.Length > 0 && (char.IsLetter(t[0]) || t[0] == '_')
        && t.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '.');

    /// <summary>The C# keyword type names, after which a cast parses unambiguously whatever the operand.</summary>
    private static readonly HashSet<string> CSharpKeywordTypes = new(System.StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint",
        "float", "double", "decimal", "char", "object", "string",
    };

    private static bool IsPointerType(CType t) => t.Unqualified is CType.Pointer or CType.Func or CType.Array;

    /// <summary>Render a comma operand standing in statement position — for the
    /// hoisted statement-comma and the leading operands of the delegate form. A
    /// call / assignment / <c>++</c>/<c>--</c> is already a valid C#
    /// statement-expression; any other (a discarded value, incl. a <c>(void)x</c>
    /// the binder re-typed to void) is consumed by a discard so C# accepts it.</summary>
    private string RenderStmtExpr(CExpr e)
    {
        // Outer parens never matter for a statement-expression (a macro body like
        // `((c) ? a() : b())` arrives parenthesized), nor does a void cast, whose value is
        // discarded here anyway — strip them to see the shape.
        e = PeelDiscard(e);
        // A comma in statement position discards every operand's value (the whole
        // comma's value is unused here), so emit each operand as its own statement
        // rather than a value tuple/delegate. This is also the ONLY correct lowering
        // when the comma's value is void (`api_check` = `((void)l, lua_assert(...))`,
        // `lua_lock` = `((void)0)`), where a Func<void>/tuple element is illegal C#.
        if (e is CommaOp co)
        {
            return _canHoist ? RenderStmtExpr(LastAfterHoisting(co)) : string.Join("; ", co.Items.Select(RenderStmtExpr));
        }
        // A void-typed conditional (`c ? voidA() : voidB()`) has no C# value form
        // (CS0173) — in statement/discard position it IS an if/else. Arms recurse
        // (a nested void `?:`); each arm renders in statement position too.
        if (e is CondExpr ct && ct.Type.Unqualified is CType.VoidType)
        {
            var test = Truth(ct.Cond).Text;
            return $"if ({test}) {Branch(() => RenderStmtExpr(ct.Then))} else {Branch(() => RenderStmtExpr(ct.Else))}";
        }
        return IsStmtExpr(e) ? Effect(e) : $"_ = {Sub(e, PAssign)}";
    }

    /// <summary>Hoist every operand of the comma <paramref name="co"/> but the last, each after what it hoists itself, so that
    /// they run in order; the last is returned, for the caller to render in the comma's place.</summary>
    private CExpr LastAfterHoisting(CommaOp co)
    {
        foreach (var operand in co.Items.SkipLast(1)) { _pending.Add(RenderStmtExpr(operand)); }
        return co.Items[^1];
    }

    /// <summary>A block of the statement <paramref name="render"/> returns, after those it hoists: code that runs only when
    /// its branch is taken keeps them inside that branch.</summary>
    private string Branch(System.Func<string> render)
    {
        var start = _pending.Count;
        var last = render();
        var hoisted = string.Concat(_pending.Skip(start).Select(p => p + "; "));
        _pending.RemoveRange(start, _pending.Count - start);
        return $"{{ {hoisted}{last}; }}";
    }

    /// <summary>An object that holds the value of <paramref name="e"/>, as the text that names it: C gives one to a compound
    /// literal (C11 6.5.2.5p5) and to a returned struct whose array member is used (6.2.4p8), where C# has only the value.
    /// It is a local of its block when a statement can go before this one. A loop's condition, one arm of a conditional or an
    /// element of an array's initializer has no such place, so the function takes storage for the object once per call and
    /// fills it here. At file scope it lives as long as the program.</summary>
    private string? ObjectOf(CExpr e)
    {
        if (_canHoist)
        {
            var name = $"__cl{_clCounter++}";
            _pending.Add($"{Cs(e.Type)} {name} = {Expr(e)}");
            return name;
        }
        var one = _staticInit ? PinnedArrayText(new PinnedArray(e.Type, [e], null) { Type = new CType.Pointer(e.Type) })
            : _callStorage is { } storage ? FilledArray(storage, e.Type, 1, [e]).Text
            : null;
        // An array of pointers comes as a cast, since a pointer cannot be a C# type argument.
        return one is null ? null : IsPointerType(e.Type) ? $"({one})[0]" : $"{one}[0]";
    }

    /// <summary>An expression whose value is discarded, without the parentheses and
    /// <c>(void)</c> casts around it: C# has no void cast, so in statement position the
    /// operand itself is the statement.</summary>
    private static CExpr PeelDiscard(CExpr e)
    {
        while (true)
        {
            if (e is Paren p) { e = p.Inner; }
            else if (e is Cast { Target.Unqualified: CType.VoidType } vc) { e = vc.Operand; }
            else { return e; }
        }
    }

    private static bool IsStmtExpr(CExpr e) => e switch
    {
        // A Zig allocator alloc/free/create/destroy (Milestones F/U) renders as a method call — a
        // valid statement expression. FreeCall/DestroyCall are void, so they MUST be recognized here
        // (a `_ = <void>` discard is a C# error); a discarded AllocCall/CreateCall is a normal
        // `_ = recv.Alloc(...)`, also fine as a stmt.
        // A curated std.mem / mem-builtin call renders as a method call. The void forms
        // (CopyForwards / Set) MUST be recognized (a `_ = <void>` discard is a C# error);
        // an invocation-expression is a legal C# statement whatever its return type.
        // ZigListCall likewise — deinit/clearRetainingCapacity are void statements.
        Assign or Call or IndirectCall or AllocCall or FreeCall or CreateCall or DestroyCall or ReallocCall or ResizeCall or RemapCall or ZigMemCall or ZigListCall => true,
        Unary u => u.Op is UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec,
        Paren p => IsStmtExpr(p.Inner),
        _ => false,
    };

    /// <summary>Render a value-context comma. With no <c>void</c> leading operand
    /// (and ≤7 operands) a ValueTuple is enough — C# evaluates its elements
    /// left-to-right and <c>.ItemN</c> picks the last (the comma's value). A
    /// <c>void</c> leading operand (or an over-long chain) needs the
    /// immediately-invoked delegate, the only form that both swallows a void
    /// side effect and stays lazy inside a short-circuit.</summary>
    private string CommaValue(CommaOp co)
    {
        // Shed leading operands with no side effects (e.g. the `(void)0` an
        // asserts-off `lua_assert`/`check_exp` leaves behind): they don't change the
        // comma's value, and dropping them often collapses the chain to its value
        // operand alone — sidestepping the tuple/IIFE entirely (and the CS1686 the
        // IIFE hits when the value operand takes a local's address).
        var items = co.Items;
        if (items.Count > 1)
        {
            var kept = new List<CExpr>();
            for (var i = 0; i < items.Count - 1; i++) { if (!IsPure(items[i])) { kept.Add(items[i]); } }
            kept.Add(items[^1]);
            items = kept;
        }
        if (items.Count == 1) { return $"({Expr(items[0])})"; }
        var leadingVoid = false;
        for (var i = 0; i < items.Count - 1; i++)
        {
            if (items[i].Type.Unqualified is CType.VoidType || RendersVoid(items[i])) { leadingVoid = true; break; }
        }
        return !leadingVoid && items.Count <= 7 ? CommaTuple(items) : CommaDelegate(items);
    }

    /// <summary>True when an expression with a value in C renders as a void C# call: a store to,
    /// or <c>++</c>/<c>--</c> of, a volatile (not atomic) lvalue, which goes through
    /// <c>Volatile.Write</c>. A tuple cannot hold it (CS8210), so a comma operand of that shape
    /// renders as a statement of the delegate form (bufferedio's ENTER_BUFFERED:
    /// <c>(self-&gt;owner = PyThread_get_thread_ident(), 1)</c>).</summary>
    private static bool RendersVoid(CExpr e) => e switch
    {
        Assign a => a.Target.Type.IsVolatile && !a.Target.Type.IsAtomic,
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } u =>
            u.Operand.Type.IsVolatile && !u.Operand.Type.IsAtomic,
        Paren p => RendersVoid(p.Inner),
        _ => false,
    };

    /// <summary>True when an expression has no side effects — so a non-final comma
    /// operand can be dropped without changing observable behavior. Conservative:
    /// reads (literals, variables, member/index/deref), pure operators, sizeof and
    /// address-of are pure; calls, assignments, and ++/-- are not.</summary>
    private static bool IsPure(CExpr e) => e switch
    {
        // A volatile/atomic read is itself an observable access — never drop it.
        _ when e.Type.IsVolatile || e.Type.IsAtomic => false,
        LitInt or LitFloat or LitStr or NullPtr or NameRef or DefaultLit or VarRef or SizeOfExpr or OffsetOf => true,
        Paren p => IsPure(p.Inner),
        Cast c => IsPure(c.Operand),
        BitCast bc => IsPure(bc.Operand),
        // `.?` of a null optional panics.
        Member m => !IsOptionalValue(m) && IsPure(m.Base),
        Index ix => IsPure(ix.Base) && IsPure(ix.Idx),
        Unary u => u.Op is not (UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec)
                   && IsPure(u.Operand),
        Binary b => IsPure(b.Left) && IsPure(b.Right),
        CondExpr t => IsPure(t.Cond) && IsPure(t.Then) && IsPure(t.Else),
        SwitchExpr sw => IsPure(sw.Subject) && sw.Arms.All(a => IsPure(a.Value)),
        CommaOp co => co.Items.All(IsPure),
        _ => false,   // Call / IndirectCall / Assign / StructInit / VaArgGet / …
    };

    private string CommaTuple(IReadOnlyList<CExpr> items)
    {
        // A pointer operand can't be a tuple type argument — cast it to nint for the
        // tuple; if the VALUE (last) is a pointer, cast .ItemN back to its type.
        var elems = items.Select(e =>
            IsPointerType(e.Type) ? $"(nint)({Sub(e, PUnary)})" : Sub(e, PAssign));
        var pick = $"({string.Join(", ", elems)}).Item{items.Count}";
        return IsPointerType(items[^1].Type) ? $"(({Cs(items[^1].Type)})({pick}))" : $"({pick})";
    }

    /// <summary>Lower the ternary <paramref name="t"/> at a statement that can take temps
    /// to an if/else that assigns a fresh temp, which becomes the ternary's value.
    /// <paramref name="cond"/> is the condition, rendered with hoisting on as the statement's
    /// other operands are; each arm renders with hoisting on too, its hoisted operands kept
    /// inside its own branch. <paramref name="armValue"/>
    /// renders an arm coerced to the ternary's type, as the inline form does; an arm that is
    /// a C23 <c>unreachable()</c> becomes the throw statement.</summary>
    private string CondViaTemp(CondExpr t, string cond, System.Func<CExpr, string> armValue)
    {
        var temp = $"__ct{_condTemps++}";
        _pending.Add($"{Cs(t.Type)} {temp}");
        string Arm(CExpr arm) => Branch(() => IsUnreachableCall(arm)
            ? UnreachableThrow(arm)
            : $"{temp} = {armValue(arm)}");
        _pending.Add($"if ({cond}) {Arm(t.Then)} else {Arm(t.Else)}");
        return temp;
    }

    /// <summary>Lower <c>a &amp;&amp; b</c> or <c>a || b</c> at a statement that can take temps to a
    /// <c>bool</c> temp holding <c>a</c>'s truth and an if that, when <c>b</c> is still to decide
    /// (<c>a</c> true for <c>&amp;&amp;</c>, false for <c>||</c>), runs <c>b</c>'s hoisted operands and
    /// stores its truth. <paramref name="left"/> is <c>a</c>'s truth, rendered with hoisting on, as it
    /// always evaluates; <c>b</c>'s hoisted operands stay inside the if, conditional as C has them.
    /// Returns the temp.</summary>
    private string ShortCircuitViaTemp(Binary lg, string left)
    {
        var temp = $"__ct{_condTemps++}";
        _pending.Add($"bool {temp} = {left}");
        _pending.Add($"if ({(lg.Op == BinOp.LogAnd ? temp : "!" + temp)}) {Branch(() => $"{temp} = {Truth(lg.Right).Text}")}");
        return temp;
    }

    /// <summary>A loop condition rendered with hoisting on: the statements its commas and
    /// temps hoisted, and the condition's text, for a loop that evaluates them anew on each
    /// iteration (<c>while (true) { stmts; if (!cond) break; ... }</c>). Used only when the
    /// plain rendering needed a closure (<see cref="_commaDelegates"/>).</summary>
    private (List<string> Stmts, string Cond) HoistLoopCondition(CExpr cond)
    {
        var prev = _canHoist;
        _canHoist = true;
        var mark = _pending.Count;
        var text = Truth(cond).Text;
        var stmts = _pending.GetRange(mark, _pending.Count - mark);
        _pending.RemoveRange(mark, _pending.Count - mark);
        _canHoist = prev;
        return (stmts, text);
    }

    /// <summary>The top of a loop whose condition hoists: its hoisted statements, then the exit
    /// test, each a statement of the loop's block at <paramref name="ind"/>.</summary>
    private static void LoopConditionTest(StringBuilder sb, (List<string> Stmts, string Cond) hoisted, int ind)
    {
        foreach (var st in hoisted.Stmts) { sb.Append(Pad(ind)).Append(st).Append(";\n"); }
        sb.Append(Pad(ind)).Append("if (!(").Append(hoisted.Cond).Append(")) break;\n");
    }

    /// <summary>When set, a <c>continue</c> renders as <c>goto &lt;this&gt;</c>: in the body of a
    /// do-while whose condition hoists, which then moved into the loop's block after the body
    /// (<c>continue</c> must still reach it). Cleared inside a nested loop.</summary>
    private string? _continueAsGoto;

    /// <summary>Whether a <c>continue</c> rendered as <see cref="_continueAsGoto"/>, so the label
    /// it jumps to is needed.</summary>
    private bool _continueGotoUsed;

    /// <summary>How many comma operators this backend has rendered as an immediately
    /// invoked delegate (<see cref="CommaDelegate"/>), so a ternary can tell that one of
    /// its arms needed one.</summary>
    private int _commaDelegates;

    /// <summary>Counter naming the temps <see cref="CondViaTemp"/> introduces
    /// (<c>__ct0</c>, <c>__ct1</c>, …). Never reset, so unique in any scope.</summary>
    private int _condTemps;

    private string CommaDelegate(IReadOnlyList<CExpr> items)
    {
        _commaDelegates++;
        var body = new StringBuilder();
        for (var i = 0; i < items.Count - 1; i++) { body.Append(RenderStmtExpr(items[i])).Append("; "); }
        var last = items[^1];
        // A pointer value can't be a Func<> type argument either — round-trip nint.
        return IsPointerType(last.Type)
            ? $"(({Cs(last.Type)})((System.Func<nint>)(() => {{ {body}return (nint)({Expr(last)}); }}))())"
            : $"((System.Func<{(last.Type.Unqualified is CType.VoidType ? IrModule.UnitName : Cs(last.Type))}>)(() => {{ {body}return {Expr(last)}; }}))()";
    }

    // ---- <stdatomic.h> generic functions ---------------------------------
    // C11's atomic_* "generic functions" are type-generic in a real header; dotcc
    // intercepts them by NAME and lowers onto the seq-cst Atomic.* helpers
    // (DotCC.Libc/AtomicLib.cs). arg0 is always a pointer to the atomic object —
    // `*(arg0)` is the location, and its pointee type casts the value args (C's
    // int→uint/float conversions aren't implicit in C#). The `_explicit` variants'
    // trailing memory_order args are ignored (every order maps to a full barrier —
    // the safe over-approximation, same as volatile).

    /// <summary>C# types Atomic.* covers: the 1-, 2-, 4- and 8-byte scalars.</summary>
    private static readonly HashSet<string> _atomicEligible = new(StringComparer.Ordinal)
    {
        "byte", "sbyte", "short", "ushort", "char", "CBool",
        "int", "uint", "long", "ulong", "nint", "nuint", "float", "double",
    };

    /// <summary>Lower a recognised <c>atomic_*</c> generic function to its
    /// <c>Atomic.*</c> form, or null when <paramref name="c"/> isn't one (so the
    /// normal call path runs).</summary>
    private string? LowerAtomicCall(Call c)
    {
        if (c.Callee.StartsWith("__atomic_", StringComparison.Ordinal)) { return LowerGnuAtomicCall(c); }
        if (!c.Callee.StartsWith("atomic_", StringComparison.Ordinal)) { return null; }
        var args = c.Args;
        var name = c.Callee.EndsWith("_explicit", StringComparison.Ordinal)
            ? c.Callee[..^"_explicit".Length] : c.Callee;

        // Pointee C# type of arg0 (a `T*`), or null if undeterminable.
        string? Pointee() => args.Count > 0 && args[0].Type.Unqualified is CType.Pointer p
            ? Cs(p.Pointee.Unqualified) : null;
        // The atomic object as a ref-able location: `*(arg0)`.
        string Obj() => $"*({Expr(args[0])})";
        bool Eligible() => Pointee() is string p && _atomicEligible.Contains(p);
        // Cast a value arg to the element type so the generic Atomic.* call infers T.
        string Cast(int i) => Pointee() is string p ? $"({p})({Expr(args[i])})" : Expr(args[i]);

        switch (name)
        {
            case "atomic_load":
                return Eligible() ? $"Atomic.Load(ref {Obj()})" : $"({Obj()})";
            case "atomic_store":
            case "atomic_init":   // init is a (non-atomic) plain store in C anyway
                // The plain-store form is a bare assignment (void in C, so only ever
                // in statement position) — no outer parens (CS0201 wraps `(x = y);`).
                return name == "atomic_init" || !Eligible()
                    ? $"{Obj()} = {Cast(1)}"
                    : $"Atomic.Store(ref {Obj()}, {Cast(1)})";
            case "atomic_exchange":
                return $"Atomic.Exchange(ref {Obj()}, {Cast(1)})";
            case "atomic_compare_exchange_strong":
            case "atomic_compare_exchange_weak":
                return $"((CBool)Atomic.CompareExchange(ref {Obj()}, ref *({Expr(args[1])}), {Cast(2)}))";
            case "atomic_fetch_add": return $"Atomic.FetchAdd(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_sub": return $"Atomic.FetchSub(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_or":  return $"Atomic.FetchOr(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_and": return $"Atomic.FetchAnd(ref {Obj()}, {Cast(1)})";
            case "atomic_fetch_xor": return $"Atomic.FetchXor(ref {Obj()}, {Cast(1)})";
            // atomic_flag — dotcc models the opaque flag as an int (see <stdatomic.h>).
            case "atomic_flag_test_and_set": return $"((CBool)(Atomic.Exchange(ref {Obj()}, 1) != 0))";
            case "atomic_flag_clear": return $"Atomic.Store(ref {Obj()}, 0)";
            case "atomic_thread_fence": return "Atomic.ThreadFence()";
            case "atomic_signal_fence": return "Atomic.SignalFence()";
            // Our eligible atomics are always lock-free; report 1, else 0.
            case "atomic_is_lock_free": return Eligible() ? "1" : "0";
            default: return null;
        }
    }

    /// <summary>Lower one of GCC's <c>__atomic_*</c> builtins onto the same <c>Atomic.*</c>
    /// helpers as the C11 generic functions: the <c>_n</c> loads, stores and exchanges, the
    /// fetch-and-op and op-and-fetch arithmetic, the compare-exchange (always strong, which a
    /// weak one may be), the byte flag's test-and-set and clear, the fences, and the lock-free
    /// queries (true for 1, 2, 4 and 8 bytes). The memory-order arguments are ignored, every
    /// order being a full barrier, as for <c>&lt;stdatomic.h&gt;</c>. Null for any other
    /// <c>__atomic_</c> name, which then lowers as an ordinary call.</summary>
    private string? LowerGnuAtomicCall(Call c)
    {
        var args = c.Args;
        string? Pointee() => args.Count > 0 && args[0].Type.Unqualified is CType.Pointer p ? Cs(p.Pointee.Unqualified) : null;
        string Obj() => $"*({Expr(args[0])})";
        bool Eligible() => Pointee() is string p && _atomicEligible.Contains(p);
        string Cast(int i) => Pointee() is string p ? $"({p})({Expr(args[i])})" : Expr(args[i]);
        // The flag of __atomic_test_and_set / __atomic_clear is one byte, whatever its pointer's type.
        string Flag() => $"*(byte*)({Expr(args[0])})";
        string LockFree() => _module?.ConstEval(args[0]) is { } size
            ? size is 1 or 2 or 4 or 8 ? "true" : "false"
            : $"({Expr(args[0])} is 1 or 2 or 4 or 8)";
        return c.Callee switch
        {
            "__atomic_load_n" => Eligible() ? $"Atomic.Load(ref {Obj()})" : $"({Obj()})",
            "__atomic_store_n" => Eligible() ? $"Atomic.Store(ref {Obj()}, {Cast(1)})" : $"{Obj()} = {Cast(1)}",
            "__atomic_exchange_n" => $"Atomic.Exchange(ref {Obj()}, {Cast(1)})",
            "__atomic_compare_exchange_n" => $"((CBool)Atomic.CompareExchange(ref {Obj()}, ref *({Expr(args[1])}), {Cast(2)}))",
            "__atomic_fetch_add" => $"Atomic.FetchAdd(ref {Obj()}, {Cast(1)})",
            "__atomic_fetch_sub" => $"Atomic.FetchSub(ref {Obj()}, {Cast(1)})",
            "__atomic_fetch_and" => $"Atomic.FetchAnd(ref {Obj()}, {Cast(1)})",
            "__atomic_fetch_or" => $"Atomic.FetchOr(ref {Obj()}, {Cast(1)})",
            "__atomic_fetch_xor" => $"Atomic.FetchXor(ref {Obj()}, {Cast(1)})",
            "__atomic_add_fetch" => $"Atomic.AddFetch(ref {Obj()}, {Cast(1)})",
            "__atomic_sub_fetch" => $"Atomic.SubFetch(ref {Obj()}, {Cast(1)})",
            "__atomic_and_fetch" => $"Atomic.AndFetch(ref {Obj()}, {Cast(1)})",
            "__atomic_or_fetch" => $"Atomic.OrFetch(ref {Obj()}, {Cast(1)})",
            "__atomic_xor_fetch" => $"Atomic.XorFetch(ref {Obj()}, {Cast(1)})",
            "__atomic_test_and_set" => $"((CBool)(Atomic.Exchange(ref {Flag()}, (byte)1) != 0))",
            "__atomic_clear" => $"Atomic.Store(ref {Flag()}, (byte)0)",
            "__atomic_thread_fence" => "Atomic.ThreadFence()",
            "__atomic_signal_fence" => "Atomic.SignalFence()",
            "__atomic_always_lock_free" or "__atomic_is_lock_free" => $"((CBool){LockFree()})",
            _ => null,
        };
    }

    /// <summary>Lower the <c>&lt;stdarg.h&gt;</c> control macros onto the
    /// <c>VaList</c> runtime: <c>va_start(ap, last)</c> → <c>ap = new VaList(_va)</c>
    /// (the synthesized params array; <c>last</c> is ignored), <c>va_end(ap)</c> →
    /// <c>ap.End()</c>, <c>va_copy(d, s)</c> → <c>d = s</c>. <c>va_arg</c> is a
    /// dedicated node (its 2nd operand is a type). Null when not a va_* call.</summary>
    private string? LowerVaCall(Call c) => c.Callee switch
    {
        "va_start" => $"{Expr(c.Args[0])} = new VaList(_va)",
        "va_end" => $"{Sub(c.Args[0], PPostfix)}.End()",
        "va_copy" => $"{Expr(c.Args[0])} = {Sub(c.Args[1], PAssign)}",
        _ => null,
    };

    /// <summary>A tuple literal as a <c>ValueTuple</c> of the elements that take room. An element of size zero is left
    /// out (GH #483), and what evaluating it does runs at its place among the others.</summary>
    private string TupleNewText(TupleNew tn)
    {
        var tt = (CType.Tuple)tn.TupleType.Unqualified;
        var types = new List<CType>();
        var vals = new List<string>();
        var before = new List<string>();   // the effects waiting for the next stored element
        for (var i = 0; i < tn.Elements.Count; i++)
        {
            var (e, type) = (tn.Elements[i], tt.Elements[i]);
            if (!_target.StoresTupleElement(type))
            {
                if (HasEffect(e)) { before.Add(AsUnit(e)); }
                continue;
            }
            var text = type.IsPointerLowered
                ? NintValue(Coerced(e, type), e)   // a pointer-like element rides as nint (CS0306)
                : Coerced(e, type);
            // The cast gives C# the element's type to infer: a bare `5` would make it an int.
            if (before.Count > 0) { text = $"({_target.TypeArgument(type)})({text})"; }
            for (var k = before.Count - 1; k >= 0; k--) { text = $"Unit.After({before[k]}, {text})"; }
            before.Clear();
            types.Add(type);
            vals.Add(text);
        }
        // Effects with no stored element after them follow the last one, or the empty tuple.
        if (vals.Count > 0 && before.Count > 0)
        {
            vals[^1] = $"({_target.TypeArgument(types[^1])})({vals[^1]})";
            foreach (var effect in before) { vals[^1] = $"Unit.Then({vals[^1]}, {effect})"; }
        }
        var ctor = BuildValueTupleCtor(types, vals);
        if (vals.Count == 0) { foreach (var effect in before) { ctor = $"Unit.Then({ctor}, {effect})"; } }
        return ctor;
    }

    /// <summary>Build a <c>System.ValueTuple</c> constructor of arbitrary arity from the element
    /// types + already-rendered element values: empty → <c>default(System.ValueTuple)</c>; 1..7 → a
    /// flat <c>new ValueTuple&lt;…&gt;(…)</c>; &gt; 7 → the first 7 plus an 8th <c>TRest</c> argument
    /// that is itself a nested ValueTuple ctor of the remaining elements (C#'s ValueTuple nesting).</summary>
    private string BuildValueTupleCtor(IReadOnlyList<CType> types, IReadOnlyList<string> vals)
    {
        if (types.Count == 0) { return "default(System.ValueTuple)"; }
        if (types.Count <= 7)
        {
            var ta = string.Join(", ", types.Select(_target.TypeArgument));
            return $"new System.ValueTuple<{ta}>({string.Join(", ", vals)})";
        }
        var headTypes = string.Join(", ", types.Take(7).Select(_target.TypeArgument));
        var restTypes = types.Skip(7).ToList();
        var restTypeStr = Cs(new CType.Tuple(restTypes));   // the nested TRest ValueTuple type
        var headVals = string.Join(", ", vals.Take(7));
        var restCtor = BuildValueTupleCtor(restTypes, vals.Skip(7).ToList());
        return $"new System.ValueTuple<{headTypes}, {restTypeStr}>({headVals}, {restCtor})";
    }

    /// <summary>True for a zig <c>void</c> parameter (or argument) type, which the C# emit erases: C# has
    /// no void parameter, and zig's void carries no data. A C <c>f(void)</c> never reaches here as a
    /// parameter (the C binder reads it as an empty list).</summary>
    internal static bool IsVoidParam(CType t) => t.Unqualified is CType.VoidType;

    private string CallText(Call c)
    {
        if (c.CalleeSym is { FromSystemHeader: true } && c.Type.Unqualified is CType.Pointer { Pointee: var pointee }
            && pointee.Unqualified is CType.Named { Name: var owned } && ProgramDefinesType(owned))
        {
            return $"(({Cs(c.Type.Unqualified)}){RuntimeCallText(c)})";
        }
        return RuntimeCallText(c);
    }

    /// <summary>The struct and union names the program itself emits, which the runtime cannot name.</summary>
    private HashSet<string>? _programTypes;

    /// <summary>Whether the program defines <paramref name="name"/> (a <c>struct dirent</c> or
    /// <c>DIR</c> that <c>&lt;dirent.h&gt;</c> declares with a body), rather than the runtime.</summary>
    private bool ProgramDefinesType(string name)
    {
        _programTypes ??= new HashSet<string>(_module?.Types.Where(t => !t.IsRuntimeOwned).Select(t => t.Name) ?? [], StringComparer.Ordinal);
        return _programTypes.Contains(name);
    }

    /// <summary>A call's text, before any cast of its result.</summary>
    private string RuntimeCallText(Call c)
    {
        if (LowerAtomicCall(c) is { } atomic) { return atomic; }
        if (LowerVaCall(c) is { } va) { return va; }
        if (c.ElementArg is { } element) { return AllocHelperText(c, element); }
        // Coerce each argument to its parameter type (C's implicit conversion at
        // a call C# requires explicit) when the callee's signature is known; the
        // variadic tail (index ≥ fixed-param count) and unknown-signature callees
        // pass through unchanged.
        var a = new List<string>(c.Args.Count);
        for (var i = 0; i < c.Args.Count; i++)
        {
            // malloc's size arg: a bare `sizeof(T)` is already a C# int, so emit it
            // directly — `malloc(sizeof(T))` — not the size_t-wrapped form
            // `malloc((int)((ulong)(sizeof(T))))` the generic int-param coercion gives.
            if (c.Callee == "malloc" && c.Args[i] is SizeOfExpr so)
            {
                a.Add(SizeofText(so.Of));
                continue;
            }
            // A known parameter coerces the arg to its type; a variadic-tail or
            // unknown-signature arg takes C's default argument promotions — notably
            // an enum decays to its underlying int (C# has no enum→int for `.Arg`).
            if (c.ParamTypes is { } vpts && i < vpts.Count && IsVoidParam(vpts[i])) { continue; }   // erased (see Func)
            a.Add(c.ParamTypes is { } pts && i < pts.Count
                ? CoercedArg(c.Args[i], pts[i])
                // A function in a variadic tail (Py_BuildValue's "O&" converter) travels as a
                // pointer: a VaArg converts from void*, never from a method group.
                : c.Args[i].Type.Unqualified is CType.Func ? CoercedArg(c.Args[i], new CType.Pointer(CType.Void))
                : Sub(DecayEnum(c.Args[i]), PAssign));
        }
        if (IsPrintfFamily(c.Callee) || IsScanfFamily(c.Callee))
        {
            // Format-family fluent lowering — matches the runtime contract:
            // printf(fmt).Arg(x).Arg(y).Done()  /  fprintf(stream, fmt)…  /
            // sscanf(src, fmt).Read(p).Read(q).Done()  etc.
            var (fixedCount, head) = c.Callee switch
            {
                // A string-literal format goes over as its `"…\0"u8` span (Libc.printf(ReadOnlySpan<byte>)): no
                // pointer, so the call needs no unsafe context (NeedsUnsafe).
                "printf" when LiteralFormat(c) is { } lit => (1, $"printf({DotCC.EmitHelpers.EncodeStringSpan(lit.Segments, out _)})"),
                "printf" => (1, $"printf({Arg(a, 0)})"),
                "fprintf" => (2, $"fprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "sprintf" => (2, $"sprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "snprintf" => (3, $"snprintf({Arg(a, 0)}, {Arg(a, 1)}, {Arg(a, 2)})"),
                "scanf" => (1, $"scanf({Arg(a, 0)})"),
                "fscanf" => (2, $"fscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                "sscanf" => (2, $"sscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                // Wide formatted I/O — the same fluent lowering into the same
                // PrintfBuilder/ScanfReader, which read a wide format as it
                // stands (a wide %s/%c arg is a char*).
                "wprintf" => (1, $"wprintf({Arg(a, 0)})"),
                "fwprintf" => (2, $"fwprintf({Arg(a, 0)}, {Arg(a, 1)})"),
                "swprintf" => (3, $"swprintf({Arg(a, 0)}, {Arg(a, 1)}, {Arg(a, 2)})"),
                "wscanf" => (1, $"wscanf({Arg(a, 0)})"),
                "fwscanf" => (2, $"fwscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                "swscanf" => (2, $"swscanf({Arg(a, 0)}, {Arg(a, 1)})"),
                _ => (a.Count, $"{c.Callee}({string.Join(", ", a)})"),
            };
            var chain = IsScanfFamily(c.Callee) ? ".Read(" : ".Arg(";
            var sb = new StringBuilder(head);
            for (var i = fixedCount; i < a.Count; i++)
            {
                // A string literal passed to printf goes over as its `"…\0"u8` span too (PrintfBuilder.Arg(ReadOnlySpan<byte>)),
                // so the call keeps no pointer (NeedsUnsafe). One argument per lowered argument here, as for printf.
                var arg = c.Callee == "printf" && a.Count == c.Args.Count && LiteralString(c.Args[i]) is { } litArg
                    ? DotCC.EmitHelpers.EncodeStringSpan(litArg.Segments, out _)
                    : a[i];
                sb.Append(chain).Append(arg).Append(')');
            }
            sb.Append(".Done()");
            return sb.ToString();
        }
        // Emit the resolved symbol's TargetName when known — identical to
        // Id(Callee) for every normal function (the C# legalizer's Escape IS
        // EmitHelpers.Id), differing only for a static renamed out of the way of a
        // same-named external (BuildFuncDef). Falls back to the escaped raw name
        // for libc builtins / unresolved callees. A fn-ptr variable callee spells
        // like any other reference to it (a static local's mangled field, a
        // type-shadowed global's DotCcGlobals qualification). One stored as an nint slot
        // (an external fn-pointer global in an object, CPython's PyOS_InputHook) is read
        // back to its pointer type first.
        var target = c.CalleeSym is { Kind: SymKind.Var or SymKind.Param } v
                ? NintStorage(v) ? $"({Expr(new VarRef(v) { Type = v.Type, IsLValue = true })})" : GlobalName(v)
            : c.CalleeSym?.TargetName ?? DotCC.EmitHelpers.Id(c.Callee);
        return $"{target}({string.Join(", ", a)})";
    }

    /// <summary>The element type of the slice <paramref name="m"/> reads a field of, or null when its base is no slice.</summary>
    private static CType? SliceElementOfBase(Member m) => m.Base.Type.Unqualified switch
    {
        CType.Slice s => s.Element,
        CType.Pointer { Pointee.Unqualified: CType.Slice s } when m.Arrow => s.Element,
        _ => null,
    };

    /// <summary><paramref name="text"/>, a value of the C# type <paramref name="from"/>, viewed as <paramref name="to"/>.
    /// The two are one layout (a slice over an element and over its stand-in, or an error union or Nullable of them), so
    /// the view is a bit cast.</summary>
    private static string View(string text, string from, string to) => from == to
        ? text
        : $"System.Runtime.CompilerServices.Unsafe.BitCast<{from}, {to}>({text})";

    /// <summary>The slice over the stand-in of <paramref name="element"/> that a runtime helper takes and returns.</summary>
    private string StandSlice(CType element, bool isConst)
        => (isConst ? "ConstSlice<" : "Slice<") + _target.TypeArgument(element) + ">";

    /// <summary>The C# type the rendered <paramref name="slice"/> has.</summary>
    private string SliceShape(CExpr slice) => slice switch
    {
        SliceNew sn => _target.SliceType(sn.Element.Unqualified, sn.Const),
        Paren p => SliceShape(p.Inner),
        _ => Cs(slice.Type.Unqualified),
    };

    /// <summary>A slice argument of an allocator or list helper, as a slice of its element's stand-in (GH #481).</summary>
    private string StandSliceArg(CExpr slice, CType element, bool isConst = false)
        => _target.HasStandIn(element) ? View(Expr(slice), SliceShape(slice), StandSlice(element, isConst)) : Expr(slice);

    /// <summary>A helper's <c>ErrUnion&lt;Slice&lt;stand-in&gt;&gt;</c>, viewed as the error union of the slice the lowering
    /// gives it (<paramref name="resultType"/>).</summary>
    private string ViewErrSlice(string call, CType element, CType resultType)
        => _target.HasStandIn(element) ? View(call, $"ErrUnion<{StandSlice(element, false)}>", Cs(resultType)) : call;

    /// <summary>Whether <paramref name="call"/> has to run over the stand-in of its element: an array, or a pointer for
    /// which the runtime has no <c>PtrSlice</c> overload. Only a copy between two slices and a fill of a slice have one, so
    /// <c>std.mem.eql(*u8, a, b)</c> compares the words.</summary>
    private bool NeedsStandInHelper(ZigMemCall call)
    {
        // An element of size zero is read by no helper, so it runs over its stand-in (GH #416).
        if (call.Element.Unqualified is CType.Array || IsZeroSize(call.Element)) { return true; }
        if (!call.Element.IsPointerLowered) { return false; }
        var overloaded = call.Method switch
        {
            "CopyForwards" or "Move" => call.Args.All(a => a.Type.Unqualified is CType.Slice),
            "Set" => call.Args[0].Type.Unqualified is CType.Slice,
            _ => false,
        };
        return !overloaded || CSharpTarget.PtrSliceTarget(call.Element.Unqualified) is null;
    }

    /// <summary>zig's <c>a orelse b</c> as C#'s <c>??</c>, which takes <paramref name="right"/> only when it is wanted.
    /// <paramref name="left"/> is an optional of <paramref name="payload"/>, converted as such where the whole, of type
    /// <paramref name="type"/>, is or holds another number or slice.</summary>
    private string Coalesced(string left, CType payload, CExpr right, CType type)
    {
        var wanted = type.Unqualified is CType.Optional { Inner: var inner } ? inner : type;
        if (IsZeroOptional(new CType.Optional(payload))) { return CoalescedZero(left, payload, right, type); }
        if (Cs(wanted) != Cs(payload)) { left = $"({Cs(new CType.Optional(wanted.Unqualified))}){left}"; }
        if (IsNullPtr(right)) { return left; }
        // zig's `x orelse unreachable`: a throw expression is legal on the right of `??` whatever the payload.
        return $"({left} ?? {(IsUnreachableCall(right) ? UnreachableThrow(right) : NoHoist(() => Coerced(right, type)))})";
    }

    /// <summary><see cref="Coalesced"/> over a <paramref name="payload"/> of size zero, whose <c>ZeroOptional</c> C#'s <c>??</c>
    /// does not take (GH #483). The payload is a constant, so <paramref name="left"/> is still read once.</summary>
    private string CoalescedZero(string left, CType payload, CExpr right, CType type)
    {
        var whole = type.Unqualified is CType.VoidType ? IrModule.UnitName : Cs(type.Unqualified);
        if (IsNullPtr(right) && whole == Cs(new CType.Optional(payload.Unqualified))) { return left; }
        var own = _target.ZeroPayloadName(payload);
        var some = whole == own ? $"default({own})" : $"({whole})default({own})";
        var none = IsNullPtr(right) ? "null"
            : IsUnreachableCall(right) ? UnreachableThrow(right)
            // The fallback runs only when the left side is null, so nothing of it goes ahead of the statement.
            : right.Type.Unqualified is CType.VoidType ? NoHoist(() => AsUnit(right))
            // C# takes the wider of the two arms' types, which is an `int` for a constant beside a `byte`.
            : type.Unqualified is CType.Prim ? $"({whole})({NoHoist(() => Coerced(right, type))})"
            : NoHoist(() => Coerced(right, type));
        return $"({left}.HasValue ? {some} : {none})";
    }

    /// <summary>One arm of a conditional or a switch expression of the zig optional or error value <paramref name="type"/>. C#
    /// goes by the arms alone for the type of the whole, so a plain value says that it is an optional (<c>(byte?)k</c>), and so
    /// does a <c>null</c> when none of the <paramref name="arms"/> has a type. An error's code, a bare number, says what it
    /// is. A <c>void</c> arm, which C# has no value for, is the value of a <c>?void</c>.</summary>
    private string TypedArm(CExpr arm, CType type, params IEnumerable<CExpr> arms)
        => arm.Type.Unqualified is CType.VoidType ? $"({Cs(type.Unqualified)}){AsUnit(arm)}"
            : IsNullPtr(arm) && !arms.All(a => IsNullPtr(a) || IsUnreachableCall(a)) ? "null"
            : arm is not LitInt && Cs(arm.Type.Unqualified) == Cs(type.Unqualified) ? Expr(arm)
            : $"({Cs(type.Unqualified)}){Sub(arm, PUnary)}";

    /// <summary>A pointer or function pointer <paramref name="value"/> as the <c>nint</c> word standing for it. It is
    /// written at its own type first, which a <c>&amp;function</c> needs (C# converts no method group to <c>nint</c>).</summary>
    private string StandWord(CExpr value, CType element) => $"(nint)({Cs(element.Unqualified)})({Coerced(value, element.Unqualified)})";

    /// <summary>One element <paramref name="value"/> as the stand-in of <paramref name="element"/> that a runtime helper
    /// takes: a pointer as its word, an array as its value type, and a value of size zero viewed as one.</summary>
    private string StandValue(CExpr value, CType element)
    {
        if (element.Unqualified is CType.Pointer or CType.Func) { return StandWord(value, element); }
        // C# has no `void` argument, so an element that is one goes as a `Unit`.
        if (IsVoidParam(value.Type)) { return AsUnit(value); }
        var stand = _target.TypeArgument(element);
        return element.Unqualified is CType.Array
            ? $"({stand}){Sub(value, PUnary)}"
            : View(Coerced(value, element.Unqualified), Cs(element.Unqualified), stand);
    }

    /// <summary>A success payload as the <c>ErrUnion</c> takes it (GH #482): a pointer as its <c>nint</c> word, an array
    /// as its generated value type, which copies the elements in while the function that owns them is still running.</summary>
    private string ErrPayloadStand(CExpr value, CType payload) => payload.Unqualified switch
    {
        CType.Pointer or CType.Func => StandWord(value, payload),
        CType.Array array => $"({_target.ErrorPayloadArg(array)})({Coerced(value, payload)})",
        _ => Coerced(value, payload),
    };

    /// <summary>The one reading of an error union's payload (GH #482): <paramref name="held"/> is its stand-in, as
    /// <c>.Value</c>, <c>try</c> or <c>catch</c> give it. A pointer is cast back. An array is copied into storage of its
    /// own, taken once per call and one per reading site, so a loop takes no new stack and no two reads share.</summary>
    private (string Text, int Prec) ErrPayloadRead(string held, CType.ErrorUnion union)
    {
        switch (union.Payload.Unqualified)
        {
            case CType.Pointer or CType.Func:
                return ($"({Cs(union.Payload.Unqualified)}){held}", PUnary);
            case CType.Array array:
                if (_staticInit || _callStorage is not { } storage)
                {
                    throw new IrUnsupportedException(
                        $"zig `{union.Describe()}`: an array read out of an error union outside a function");
                }
                CType element = array;
                long count = 1;
                while (element.Unqualified is CType.Array { Slots: { } slots } rows)
                {
                    count *= slots;
                    element = rows.Element;
                }
                var into = CallArray(storage, element.Unqualified, count);
                return ($"{_target.ErrorPayloadArg(array)}.CopyTo({held}, {into})", PPostfix);
            default:
                return (held, PPostfix);
        }
    }

    /// <summary>A <c>ZigMem</c> call over the stand-in of its element: a slice argument is viewed, a many-item pointer
    /// and a value are converted, and a slice it returns is viewed back.</summary>
    private string StandInMemCall(ZigMemCall zm)
    {
        var stand = _target.TypeArgument(zm.Element);
        var args = new List<string>(zm.Args.Count);
        for (var i = 0; i < zm.Args.Count; i++)
        {
            var arg = zm.Args[i];
            if (i == 1 && zm.Method is "Set" or "SliceTo" or "SliceToSentinel")   // the element VALUE
            {
                args.Add(StandValue(arg, zm.Element));
            }
            else if (arg.Type.Unqualified is CType.Slice slice)
            {
                // A destination is written, so it is a mutable slice whatever its element says (a function pointer
                // element is const-qualified).
                var written = i == 0 && zm.Method is "Set" or "CopyForwards" or "Move";
                var constant = !written && (slice.Element.IsConst || arg is SliceNew { Const: true });
                args.Add(View(Expr(arg), SliceShape(arg), StandSlice(zm.Element, constant)));
            }
            else
            {
                args.Add($"({stand}*){Sub(arg, PUnary)}");
            }
        }
        var call = $"ZigMem.{zm.Method}<{stand}>({string.Join(", ", args)})";
        return zm.Type.Unqualified is CType.Slice result
            ? View(call, StandSlice(zm.Element, result.Element.IsConst), Cs(zm.Type))
            : call;
    }

    /// <summary>A zig allocator helper naming its element (<c>Dupe</c>, <c>DupeSentinel</c>, <c>AllocSentinel</c>):
    /// the element's stand-in is the type argument, a slice source and the returned slice are viewed, and a sentinel is
    /// converted to it.</summary>
    private string AllocHelperText(Call c, CType element)
    {
        var stand = _target.TypeArgument(element);
        var args = new List<string>(c.Args.Count);
        for (var i = 0; i < c.Args.Count; i++)
        {
            var arg = c.Args[i];
            if (i == 1 && arg.Type.Unqualified is CType.Slice)
            {
                args.Add(StandSliceArg(arg, element, isConst: true));
            }
            else if (i == 2 && c.Callee is "ZigAlloc.DupeSentinel" or "ZigAlloc.AllocSentinel" && _target.HasStandIn(element))
            {
                args.Add(StandValue(arg, element));
            }
            else
            {
                args.Add(Sub(DecayEnum(arg), PAssign));
            }
        }
        var call = $"{c.Callee}<{stand}>({string.Join(", ", args)})";
        return c.Type.Unqualified is CType.ErrorUnion ? ViewErrSlice(call, element, c.Type) : call;
    }

    /// <summary>Whether argument <paramref name="index"/> of the runtime's list <paramref name="method"/> is an item.</summary>
    private static bool IsListItem(string method, int index) => (method, index) is
        ("Append" or "AppendNTimes", 1) or ("AppendAssumeCapacity" or "AppendNTimesAssumeCapacity", 0) or ("Insert", 2);

    /// <summary>The type at which a runtime list method takes argument <paramref name="index"/>: the element's for an item,
    /// <c>usize</c> for an index or a count, and null for one that goes as it is.</summary>
    private static CType? ListParameter(ZigListCall call, int index)
    {
        if (IsListItem(call.Method, index))
        {
            var list = call.Recv.Type.Unqualified is CType.Pointer { Pointee: var pointee } ? pointee : call.Recv.Type;
            return (list.Unqualified as CType.ZigList)?.Element;
        }
        return (call.Method, index) is ("AppendNTimesAssumeCapacity", 1) or ("AppendNTimes", 2)
                or ("ReplaceRangeAssumeCapacity", 0 or 1) or ("ReplaceRange", 1 or 2) or ("Insert" or "InsertSlice", 1)
                or ("ShrinkRetainingCapacity" or "OrderedRemove" or "SwapRemove", 0) or ("EnsureTotalCapacity" or "EnsureUnusedCapacity", 1)
            ? CType.ULong
            : null;
    }

    /// <summary>A <c>std.ArrayList(T)</c> member call. For an element with a stand-in (GH #481) the list is a
    /// <c>ZigList</c> of the stand-in: an item goes in as one and comes out converted back, a slice goes in viewed, and
    /// <c>pop</c> / <c>getLast</c> of a pointer are the bare nullable pointer.</summary>
    private string ListCallText(ZigListCall zl)
    {
        var listType = zl.Recv.Type.Unqualified is CType.Pointer { Pointee: var pointee } ? pointee.Unqualified : zl.Recv.Type.Unqualified;
        var recv = Sub(Placed(zl.Recv), PPostfix);
        if (listType is not CType.ZigList { Element: var element } || !_target.HasStandIn(element))
        {
            return $"{recv}.{zl.Method}({string.Join(", ", zl.Args.Select((x, i) => ListParameter(zl, i) is { } type ? Coerced(x, type) : Expr(x)))})";
        }
        var stand = _target.TypeArgument(element);
        var array = element.Unqualified as CType.Array;
        var word = element.Unqualified is CType.Pointer or CType.Func;
        var args = new List<string>(zl.Args.Count);
        for (var i = 0; i < zl.Args.Count; i++)
        {
            var arg = zl.Args[i];
            var isItem = IsListItem(zl.Method, i);
            var isSlice = zl.Method switch
            {
                "AppendSlice" => i == 1,
                "InsertSlice" => i == 2,
                "ReplaceRange" => i == 3,
                "ReplaceRangeAssumeCapacity" => i == 2,
                _ => false,
            };
            args.Add(isSlice ? View(Expr(arg), SliceShape(arg), StandSlice(element, true))
                : !isItem ? ListParameter(zl, i) is { } count ? Coerced(arg, count) : Expr(arg)
                : StandValue(arg, element));
        }
        var joined = string.Join(", ", args);
        var call = $"{recv}.{zl.Method}({joined})";
        return zl.Method switch
        {
            // zig's `?*T` is the pointer itself, null when the list is empty.
            "Pop" or "GetLast" when word => $"(({Cs(element.Unqualified)}){recv}.{zl.Method}Pointer())",
            "Pop" or "GetLast" when array is { } rows => $"{_target.ArrayValueToOptional(rows)}({call})",
            // An optional of an element of size zero is the flag alone, so it is no bit cast of the Nullable.
            "Pop" or "GetLast" when IsZeroSize(element) => $"{Cs(zl.Type)}.Of({call})",
            "Pop" or "GetLast" => View(call, stand + "?", Cs(zl.Type)),
            "OrderedRemove" or "SwapRemove" when word => $"(({Cs(element.Unqualified)}){call})",
            "OrderedRemove" or "SwapRemove" when array is not null => $"{stand}.Own({call})",
            "OrderedRemove" or "SwapRemove" => View(call, stand, Cs(element.Unqualified)),
            _ => call,
        };
    }

    /// <summary>The libc names the C# backend lowers to the fluent
    /// <c>printf(fmt).Arg(x).Done()</c> form (variadic format functions) — narrow
    /// plus the wide <c>w*printf</c> family (same lowering).</summary>
    /// <summary>The string literal a <c>printf</c> call's format is, or null (a format from a variable).</summary>
    private static LitStr? LiteralFormat(Call c) => c.Args.Count == 0 ? null : LiteralString(c.Args[0]);

    /// <summary>The string literal <paramref name="e"/> is, through parentheses, or null.</summary>
    private static LitStr? LiteralString(CExpr e)
    {
        while (e is Paren p) { e = p.Inner; }
        return e as LitStr;
    }

    private static bool IsPrintfFamily(string callee) =>
        callee is "printf" or "fprintf" or "sprintf" or "snprintf"
               or "wprintf" or "fwprintf" or "swprintf";

    /// <summary>The scanf side of the same lowering — fluent
    /// <c>.Read(ptr)</c> chain into <c>ScanfReader</c> — narrow plus the wide
    /// <c>w*scanf</c> family.</summary>
    private static bool IsScanfFamily(string callee) =>
        callee is "scanf" or "fscanf" or "sscanf"
               or "wscanf" or "fwscanf" or "swscanf";

    private static string Arg(List<string> a, int i) => i < a.Count ? a[i] : "";

    /// <summary>The C precedence of a binary operator (see the P* constants).</summary>
    private static int Prec(BinOp op) => op switch
    {
        BinOp.Mul or BinOp.Div or BinOp.Mod => PMul,
        BinOp.Add or BinOp.Sub => PAdd,
        BinOp.Shl or BinOp.Shr => PShift,
        BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge => PRel,
        BinOp.Eq or BinOp.Ne => PEq,
        BinOp.BitAnd => PBitAnd,
        BinOp.BitXor => PBitXor,
        BinOp.BitOr => PBitOr,
        BinOp.LogAnd => PLogAnd,
        BinOp.LogOr => PLogOr,
        _ => PPrimary,
    };

    private static string BinSym(BinOp op) => op switch
    {
        BinOp.Add => "+", BinOp.Sub => "-", BinOp.Mul => "*", BinOp.Div => "/", BinOp.Mod => "%",
        BinOp.Shl => "<<", BinOp.Shr => ">>", BinOp.BitAnd => "&", BinOp.BitOr => "|", BinOp.BitXor => "^",
        BinOp.Lt => "<", BinOp.Gt => ">", BinOp.Le => "<=", BinOp.Ge => ">=", BinOp.Eq => "==", BinOp.Ne => "!=",
        BinOp.LogAnd => "&&", BinOp.LogOr => "||",
        _ => throw new IrUnsupportedException("binop " + op),
    };

    /// <summary>The C# <c>sizeof</c> text for a type, recursing through array
    /// dimensions (<c>int[2][3]</c> → <c>(2 * (3 * sizeof(int)))</c>). A struct
    /// element bottoms out at C#'s <c>sizeof(T)</c> so the real aligned layout is
    /// used; a scalar/pointer likewise.</summary>
    private string SizeofText(CType t) => t.Unqualified is CType.Array { Slots: { } n } a
        ? $"({n} * {SizeofText(a.Element)})"
        // C# gives an empty struct one byte, where zig and GNU C give it none (GH #483). `void` keeps C's own answer.
        : t.Unqualified is not CType.VoidType && IsZeroSize(t) ? "0"
        : $"sizeof({Cs(t)})";

    /// <summary>The number of flat (innermost-scalar) elements an array type holds —
    /// the stride, in elements, of one row when a multi-dim array is flattened.</summary>
    private static int FlatCount(CType t) => t.Unqualified is CType.Array a ? (a.Slots ?? 0) * FlatCount(a.Element) : 1;

    private static string Pad(int ind) => new string(' ', ind * 4);
}
