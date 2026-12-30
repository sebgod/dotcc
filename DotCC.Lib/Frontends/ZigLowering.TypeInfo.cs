#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Comptime reflection — <c>@typeInfo(T)</c> and the <c>switch</c> over it, folded at
/// LOWERING time (road-to-zig-std S5). The <c>std.builtin.Type</c> value is synthesized directly
/// from the resolved <see cref="CType"/>, never by compiling <c>std/lang.zig</c> for its layout:
/// the union is compiler-known, exactly as the real compiler treats it (its own doc comment says
/// so). Nothing here reaches the IR — a folded field is a literal, a folded <c>switch</c> lowers
/// only the taken prong — so the comptime interpreter keeps its value/type firewall (no
/// <c>TypeVal</c>), the W1/W4 lowering-tier tradition the whole wall was built on.
///
/// <para><b>The fidelity rule.</b> A field is answered only when it is EXACTLY recoverable.
/// <c>signedness</c>, <c>bits</c>, <c>child</c>, <c>is_const</c> and <c>len</c> are read straight off the
/// <see cref="CType"/>, whichever way the type was come by: a spelling, a <c>comptime T: type</c>
/// parameter, or <c>@TypeOf(x)</c>.</para>
///
/// <para>This file covers the scalar kinds and the tag of every kind, so a <c>switch</c> over
/// <c>@typeInfo(T)</c> dispatches on ANY type. The aggregate kinds' member LISTS
/// (<c>field_names</c> / <c>field_types</c> / <c>field_values</c>) live in
/// <c>ZigLowering.TypeInfo.Lists.cs</c> (S5c).</para>
///
/// <para><b>Version note.</b> dotcc models zig <b>0.17-dev</b>'s <c>std.builtin.Type</c> — the
/// version whose std the campaign compiles from source. 0.16 and earlier expose
/// <c>fields</c>/<c>decls</c> as slices of field STRUCTS instead of the parallel arrays; the CI
/// oracle pins 0.16.0 (the newest DURABLE tag — dev tarballs are GC'd off the download index), so
/// the member-list surface is validated by emit pins plus a by-hand 0.17-dev run rather than a CI
/// differential. See the note in <c>ZigOracleTests</c>.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>A folded <c>@typeInfo(T)</c> value: the active <c>std.builtin.Type</c> union TAG
    /// (<c>int</c>, <c>pointer</c>, <c>@"struct"</c> — the quoted tags arrive here already folded to
    /// their inner text by <see cref="NormalizeIdent"/>) and the type it describes.
    /// One record serves both the whole union value and the payload of its active
    /// field — <c>@typeInfo(T)</c>, <c>@typeInfo(T).int</c> and the <c>|i|</c> captured by
    /// <c>.int =&gt; |i|</c> are the same folded thing, which is what lets one map bind all three.</summary>
    /// <remarks>A pointer's spelled size class (<see cref="PointerSizeOfTypeArg"/>) rides in <c>PointerSize</c>, for
    /// <c>.pointer.size</c>.</remarks>
    private sealed record ZigTypeInfo(string Tag, CType Type, string? PointerSize = null, ZigSentinel? Sentinel = null);

    /// <summary>Each name bound to a folded <c>@typeInfo</c> value — a <c>const i = @typeInfo(T);</c>
    /// or <c>const i = @typeInfo(T).int;</c> (no runtime decl is emitted: the value is comptime-only),
    /// and the <c>|i|</c> capture of a folded comptime <c>switch</c> prong. The switch capture shadow-saves through <see cref="_typeInfoShadows"/> so a prong's
    /// binding does not leak past its arm.</summary>
    private readonly ZigNameFacts<ZigTypeInfo> _typeInfoBindings;

    /// <summary>Each name bound to a comptime enum TAG read off a <c>@typeInfo</c> payload (<c>const signedness =
    /// @typeInfo(T).int.signedness;</c>), for <see cref="TryEvalComptimeTag"/>. Like
    /// <see cref="_typeInfoBindings"/>.</summary>
    private readonly ZigNameFacts<string> _comptimeTagBindings;

    /// <summary>Name → previous <see cref="_typeInfoBindings"/> entry shadowed by a folded comptime
    /// <c>switch</c> prong's <c>|i|</c> capture, restored when the arm is done — the proven W2/W3b
    /// shadow pattern applied to the reflection bindings.</summary>
    private readonly List<(string Name, ZigTypeInfo? Prev)> _typeInfoShadows = new();

    /// <summary>Each function's parameter list with raw type ASTs, so its body can give every pointer parameter
    /// symbol the size class its type spelled (<see cref="RecordParamPtrSizes"/>).</summary>
    private readonly Dictionary<Symbol, IReadOnlyList<ParamInfo>> _fnParamInfos = new();

    /// <summary>Give each pointer parameter symbol of <paramref name="fn"/>'s body the size class its type spelled (read
    /// with the body's comptime seeds live, so <c>x: T</c> is <c>T</c>'s), or, for an `anytype`
    /// parameter of an instance, the one its call-site argument carried.</summary>
    private void RecordParamPtrSizes(Symbol fn, IReadOnlyList<Symbol> paramSyms)
    {
        if (!_fnParamInfos.TryGetValue(fn, out var infos)) { return; }
        foreach (var ps in paramSyms)
        {
            if (infos.FirstOrDefault(i => i.Name == ps.Name) is not { Name: not null } info) { continue; }
            if (info.Kind == ParamKind.AnyType)
            {
                if (_instanceAnytypePtrSize.TryGetValue(fn, out var anySizes) && anySizes.TryGetValue(ps.Name, out var anySize))
                {
                    _valuePtrSize[ps] = anySize;
                }
            }
            else if (info.Kind == ParamKind.Runtime && ps.Type?.Unqualified is CType.Pointer)
            {
                RecordValuePtrSize(ps, PointerSizeOfTypeArg(info.TypeAst));
            }
        }
    }

    /// <summary>The <c>std.builtin.Type</c> union tag for a resolved type — what a
    /// <c>switch (@typeInfo(T))</c> prong matches. Tags are spelled as
    /// <see cref="NormalizeIdent"/> leaves them, so the quoted source forms <c>.@"struct"</c> /
    /// <c>.@"enum"</c> / <c>.@"union"</c> / <c>.@"fn"</c> compare as their inner text. A slice is
    /// zig's <c>pointer</c> kind (with <c>size</c> <c>.slice</c>), matching how the real
    /// <c>@typeInfo</c> reports one.</summary>
    private string TypeInfoTag(CType type) => type.Unqualified switch
    {
        // `_Bool` is an INTEGER prim in the C type model (CType.Bool == Prim("_Bool", 1, true, false)),
        // so it must be recognized before the integer arm or every `bool` would report `int`.
        CType.Prim { Name: "_Bool" } => "bool",
        CType.Prim { IsComptimeInt: true } => "comptime_int",
        CType.Prim { Integer: true } => "int",
        CType.Prim => "float",
        // zig's f128, the runtime's software binary128 (task #214).
        CType.Float128Type => "float",
        CType.VoidType => "void",
        CType.Pointer or CType.Slice => "pointer",
        CType.Optional => "optional",
        CType.Array => "array",
        CType.Vector => "vector",
        CType.Enum => "enum",
        // A function type is `.fn`; a function pointer, the same CType.Func unmarked, is a `.pointer` to one.
        CType.Func { IsFunctionType: true } => "fn",
        CType.Func => "pointer",
        CType.ErrorUnion => "error_union",
        CType.ErrorSetType => "error_set",
        // A named aggregate is a struct unless it was registered as a `union(enum)`; the tuple /
        // curated-runtime types (ArrayList, Allocator) are structs in zig too.
        CType.Named n when _unions.ContainsKey(n.Name) => "union",
        // An untagged `union { … }` is an overlay struct in the IR, but a union to @typeInfo (its tag_type is null,
        // task #142).
        CType.Named n when _ir.StructIsUnion.GetValueOrDefault(n.Name) => "union",
        CType.Named or CType.Tuple or CType.ZigList or CType.Allocator => "struct",
        _ => throw new IrUnsupportedException(
            $"zig `@typeInfo`: no `std.builtin.Type` tag is modeled for {type.Describe()} (road-to-zig-std S5)"),
    };

    /// <summary>Evaluate an expression to a folded <c>@typeInfo</c> value. Four forms, all comptime:
    /// the <c>@typeInfo(T)</c> builtin itself, a parenthesized one, a name bound to one
    /// (<see cref="_typeInfoBindings"/> — a <c>const</c> or a folded prong capture), and a payload
    /// access <c>&lt;info&gt;.int</c> that names the ACTIVE tag. Naming an inactive tag
    /// (<c>@typeInfo(u8).float</c>) is a loud error, exactly as zig rejects reading an inactive union
    /// field. Non-throwing for a non-<c>@typeInfo</c> expression (returns false) so every caller can
    /// probe speculatively before its own lowering.</summary>
    private bool TryEvalTypeInfo(Item expr, out ZigTypeInfo info)
    {
        info = null!;
        switch (expr.Content)
        {
            case Zig.Grouped g:
                return TryEvalTypeInfo(g.Arg1, out info);

            // A name bound to a folded value. Guarded on the name NOT resolving to a real symbol, so a
            // `switch (info)` over an ordinary local lowers instead of folding. A dropped comptime binding declares
            // no symbol, so the guard never rejects a genuine one.
            case Zig.Ident id when _symbols.Resolve(Tok(id.Arg0)) is null
                                   && _typeInfoBindings.TryGetValue(Tok(id.Arg0), out var bound):
                info = bound;
                return true;

            case Zig.BuiltinCall { Arg2: not null } b when Tok(b.Arg0) == "@typeInfo":
            {
                var args = Flatten(b.Arg2);
                if (args.Count != 1)
                {
                    throw new IrUnsupportedException($"zig `@typeInfo` expects (type); got {args.Count} argument(s)");
                }
                var t = LowerType(args[0]);
                info = new ZigTypeInfo(TypeInfoTag(t), t,
                                       t.Unqualified is CType.Pointer ? PointerSizeOfTypeArg(args[0]) : null,
                                       t.Unqualified switch
                                       {
                                           CType.Array { Sentinel: var last } => new ZigSentinel(last),
                                           CType.Pointer or CType.Slice => SentinelOfTypeArg(args[0]),
                                           _ => null,
                                       });
                return true;
            }

            // `switch (@typeInfo(T)) { .pointer => |p| p, else => @compileError(…) }` (std.mem.ReverseIterator, task #147):
            // the selected prong yields its own capture, the active payload, which is the same folded record. A selected
            // `@compileError` prong fires as it lowers.
            case Zig.SwitchExpr:
            {
                var (swSubject, swProngs) = expr.Content is Zig.SwitchExpr se ? (se.Arg2, se.Arg5) : throw new System.InvalidOperationException();
                if (!TryEvalTypeInfo(swSubject, out var switchedInfo)) { return false; }
                if (SelectComptimeProng(swSubject, swProngs, out _) is not { Expr: { } yielded } chosen) { return false; }
                if (chosen.CaptureName is { } capture && yielded.Content is Zig.Ident { Arg0: var yieldedTok } && Tok(yieldedTok) == capture)
                {
                    info = switchedInfo;
                    return true;
                }
                if (yielded.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var ceTok } && Tok(ceTok) == "@compileError") { LowerExpr(yielded); }
                return false;
            }

            // `<info>.int` — the payload of the ACTIVE union field. Yields the same folded record (the
            // payload and the union value describe one type), after checking the tag really is active.
            case Zig.Field f when TryEvalTypeInfo(f.Arg0, out var baseInfo):
            {
                var tag = Tok(f.Arg2);
                if (tag == baseInfo.Tag) { info = baseInfo; return true; }
                // Not a tag at all → let the caller try a payload FIELD (`.bits`, `.child`, …).
                if (!IsTypeInfoTag(tag)) { return false; }
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({baseInfo.Type.Describe()}).{tag}`: the active `std.builtin.Type` field is "
                    + $"`{baseInfo.Tag}`, not `{tag}`");
            }
        }
        return false;
    }

    /// <summary>True for a name that is a <c>std.builtin.Type</c> union TAG rather than a payload
    /// field, so <see cref="TryEvalTypeInfo"/> can tell "you named an inactive tag" (an error) from
    /// "you named a payload field" (fall through to the field fold). This is zig's whole list, in its
    /// order, and not only the tags <see cref="TypeInfoTag"/> produces: a kind modeled there and
    /// forgotten here had its payload step (<c>info.vector</c>) taken for a field (GH #362).</summary>
    private static bool IsTypeInfoTag(string name) => name is
        "type" or "void" or "bool" or "noreturn" or "int" or "float" or "pointer" or "array" or "struct"
        or "comptime_float" or "comptime_int" or "undefined" or "null" or "optional" or "error_union" or "error_set"
        or "enum" or "union" or "fn" or "opaque" or "frame" or "anyframe" or "vector" or "enum_literal";

    /// <summary>Fold a <c>@typeInfo</c> payload field that yields a VALUE — <c>bits</c>,
    /// <c>is_const</c>, <c>len</c>. Returns false when the expression is not such an access, so the
    /// ordinary member lowering runs. A field that exists in zig but is not exactly recoverable here
    /// (<c>size</c>) or needs comptime aggregates (<c>fields</c>, <c>decls</c>) is a loud cut naming
    /// the brick that lands it. <c>signedness</c> is not a value: it is an enum literal, folded by
    /// <see cref="TryEvalComptimeTag"/> for the <c>==</c> / <c>switch</c> positions it is actually
    /// used in.</summary>
    private bool TryFoldTypeInfoValue(Item expr, out CExpr value)
    {
        value = null!;
        // `info.attrs.@"const"` (zig 0.17-dev's `std.builtin.Type.Pointer.Attributes`; std.json.static's
        // `if (ptrInfo.attrs.@"const")`, task #213): the answers the older `is_const` / `is_volatile` give.
        if (expr.Content is Zig.Field { Arg0.Content: Zig.Field { Arg2: var attrsTok } attrsField } attrField
            && Tok(attrsTok) == "attrs" && TryEvalTypeInfo(attrsField.Arg0, out var attrInfo) && attrInfo.Tag == "pointer")
        {
            var attrPointee = attrInfo.Type.Unqualified switch
            {
                CType.Pointer p => p.Pointee,
                CType.Slice s => s.Element,
                _ => CType.Void,
            };
            value = Tok(attrField.Arg2) switch
            {
                "const" => new LitBool(attrPointee.IsConst || attrInfo.Type.Unqualified is CType.Func) { Type = CType.Bool },
                "volatile" => new LitBool((attrPointee.Quals & TypeQual.Volatile) != 0) { Type = CType.Bool },
                var other => throw new IrUnsupportedException(
                    $"zig `@typeInfo({attrInfo.Type.Describe()}).pointer.attrs.{other}` is not modeled (only `const` and `volatile`)"),
            };
            return true;
        }
        if (expr.Content is not Zig.Field f || !TryEvalTypeInfo(f.Arg0, out var info)) { return false; }
        var field = Tok(f.Arg2);
        // `@typeInfo(P).pointer` / `info.pointer` is the union's PAYLOAD step, not a value field
        // (std.mem.AsBytesReturnType binds `const pointer = @typeInfo(P).pointer;`): not folded here.
        if (IsTypeInfoTag(field)) { return false; }
        switch (info.Tag, field)
        {
            case ("int", "bits") or ("float", "bits"):
                var bits = info.Type.Unqualified is CType.Prim number ? number.Bits : 128;   // `f128`, the runtime's Float128 (task #214)
                value = IntegerLiteral(bits, CType.UShort);
                return true;

            // `info.is_tuple` (std.Io.Writer.printValue's struct arm, task #121): a tuple is a struct whose fields are positions.
            case ("struct", "is_tuple"):
                value = new LitBool(info.Type.Unqualified is CType.Tuple) { Type = CType.Bool };
                return true;

            case ("pointer", "is_const"):
                var pointee = info.Type.Unqualified switch
                {
                    CType.Pointer p => p.Pointee,
                    CType.Slice s => s.Element,
                    _ => CType.Void,
                };
                // A function pointer is `*const` always.
                value = new LitBool(pointee.IsConst || info.Type.Unqualified is CType.Func) { Type = CType.Bool };
                return true;

            case ("vector", "len"):
                var lanes = ((CType.Vector)info.Type.Unqualified).Count;
                value = new LitInt(lanes.ToString(System.Globalization.CultureInfo.InvariantCulture), lanes) { Type = CType.Int };
                return true;

            case ("array", "len"):
                if (info.Type.Unqualified is not CType.Array { Count: { } count })
                {
                    throw new IrUnsupportedException(
                        $"zig `@typeInfo({info.Type.Describe()}).array.len`: the array has no comptime-known length");
                }
                // Typed `int`, not the `usize` zig gives `.len`, for the same reason BindFoldedCapture
                // narrows a folded capture: the literal then renders bare (`4`, not `4UL`) and C#'s
                // implicit CONSTANT conversion lets it land in any integer sink — a `4UL` would not
                // assign to a `u8`/`u16` annotation (CS0266). The value always fits.
                value = new LitInt(count.ToString(System.Globalization.CultureInfo.InvariantCulture), count) { Type = CType.Int };
                return true;

            // `field_names` as a VALUE (`std.meta.fieldNames(E)` returns it): comptime memory a zig slice may point
            // into at runtime too, so it is the names in a pinned, program-lifetime array of string slices.
            case (_, "field_names") when TryFoldTypeInfoList(expr, out var namesList) && namesList.Strings is { } names:
                value = NameListSlice(names);
                return true;

            // The member LISTS (road-to-zig-std S5c) fold in their own path — reaching here means one
            // was used as a bare VALUE, which it cannot be: a comptime list has no runtime form.
            case (_, "field_names") or (_, "field_types") or (_, "field_values"):
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.{field}` is a comptime member LIST with no runtime "
                    + "representation — read its `.len`, index it at a comptime index, walk it with `inline for` "
                    + "(a plain `for` cannot: there is nothing to iterate at runtime), or bind it to a `const`");

            // `fields` / `decls` are the OLDER `std.builtin.Type` shape (a slice of field STRUCTS). The
            // pinned zig replaced them with the parallel `field_names` / `field_types` / `field_values`
            // arrays, so pointing at those is more useful than implementing a shape zig no longer has.
            case (_, "fields") or (_, "decls"):
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.{field}`: dotcc models zig 0.17-dev's "
                    + "`std.builtin.Type`, which replaced the `fields`/`decls` slice-of-structs with the parallel "
                    + "arrays `field_names` / `field_types` / `field_values` — use those. (Zig 0.16 and earlier "
                    + "spell it the old way; dotcc tracks 0.17-dev, the version whose std it compiles.)");

            case ("pointer", "size"):
                throw new IrUnsupportedException(
                    "zig `@typeInfo(T).pointer.size`: dotcc lowers `*T`, `[*]T` and `[*c]T` to one C pointer, so the "
                    + "pointer SIZE class is not recoverable from the lowered type (road-to-zig-std S5)");

            case (_, "signedness"):
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.signedness`: only an `int` carries a signedness");

            case ("int", "child") or ("float", "child") or ("bool", "child") or ("void", "child"):
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.child`: a scalar kind has no child type");
        }
        // `.child` on a pointer/optional/array is a TYPE, not a value — handled by
        // TryFoldTypeInfoType from the type positions; reaching here means it was used as a value.
        if (field == "child")
        {
            throw new IrUnsupportedException(
                $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.child` is a TYPE — use it in a type position "
                + "(`const C = @typeInfo(T).pointer.child;`), not as a value");
        }
        throw new IrUnsupportedException(
            $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.{field}`: no such `std.builtin.Type` field is modeled "
            + "(road-to-zig-std S5)");
    }

    /// <summary>Fold a <c>@typeInfo</c> payload field that yields a TYPE — <c>child</c> on a pointer,
    /// slice, optional or array. Consulted from the TYPE positions (<see cref="LowerType"/> and the
    /// type-alias RHS), so <c>const C = @typeInfo(T).pointer.child;</c> and a <c>child</c>-typed
    /// annotation resolve. Returns false for any other expression.</summary>
    private bool TryFoldTypeInfoType(Item expr, out CType type)
    {
        type = CType.Void;
        if (expr.Content is Zig.Grouped g) { return TryFoldTypeInfoType(g.Arg1, out type); }
        if (expr.Content is not Zig.Field f || Tok(f.Arg2) != "child" || !TryEvalTypeInfo(f.Arg0, out var info))
        {
            return false;
        }
        var child = info.Type.Unqualified switch
        {
            CType.Pointer p => p.Pointee,
            CType.Slice s => s.Element,
            CType.Optional o => o.Inner,
            CType.Array a => a.Element,
            CType.Vector v => v.Element,
            CType.Func target => target with { IsFunctionType = true },
            _ => null,
        };
        if (child is null)
        {
            throw new IrUnsupportedException(
                $"zig `@typeInfo({info.Type.Describe()}).{info.Tag}.child`: only a pointer / slice / optional / array "
                + "kind has a child type");
        }
        type = ValueTypeOf(child);
        return true;
    }

    /// <summary>The zig type of the value held at a <paramref name="place"/> (what a pointer or a slice points at, a
    /// dereferenced or indexed operand). In zig <c>const</c> and <c>volatile</c> are attributes of the pointer, never of a
    /// type; dotcc keeps them on the pointee as C does, so a type read off a place sheds them (GH #158:
    /// <c>@typeInfo([]const u8).pointer.child</c> is <c>u8</c>, and a <c>*child</c> is written through). An array has them on
    /// its elements. What the value itself points at keeps its own.</summary>
    private static CType ValueTypeOf(CType place) => place.Unqualified switch
    {
        CType.Array { Element: var element } array => array with { Element = ValueTypeOf(element) },
        var value => value,
    };

    /// <summary>Evaluate an expression to a comptime enum-literal TAG — the two positions a tag is
    /// legal in: the subject of a <c>switch</c> and an <c>==</c>/<c>!=</c> against a <c>.name</c>
    /// literal. Two producers: a folded <c>@typeInfo</c> value (its union tag, so
    /// <c>switch (@typeInfo(T))</c> dispatches) and an <c>int</c> payload's <c>signedness</c>
    /// (<c>signed</c>/<c>unsigned</c>, which IS exactly recoverable — dotcc's width widening never
    /// changes a type's signedness). Yields the payload alongside, so a prong capture can bind it.</summary>
    private bool TryEvalComptimeTag(Item expr, out string tag, out ZigTypeInfo? payload)
    {
        tag = "";
        payload = null;
        if (expr.Content is Zig.Grouped g) { return TryEvalComptimeTag(g.Arg1, out tag, out payload); }
        // A name bound to a comptime tag (`const signedness = @typeInfo(T).int.signedness;`).
        if (expr.Content is Zig.Ident tagId && _symbols.Resolve(Tok(tagId.Arg0)) is null
            && _comptimeTagBindings.TryGetValue(Tok(tagId.Arg0), out var boundTag))
        {
            tag = boundTag;
            return true;
        }
        // `<info>.signedness` — checked BEFORE the whole-value case so the field wins over the record.
        if (expr.Content is Zig.Field f && Tok(f.Arg2) == "signedness" && TryEvalTypeInfo(f.Arg0, out var sInfo))
        {
            if (sInfo.Tag != "int")
            {
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({sInfo.Type.Describe()}).{sInfo.Tag}.signedness`: only an `int` carries a signedness");
            }
            tag = sInfo.Type.Unqualified is CType.Prim { Signed: true } ? "signed" : "unsigned";
            return true;
        }
        // `<info>.layout` of a struct or union (std.meta.eql's `if (info.layout == .@"packed") return a == b;`):
        // `.auto` / `.@"extern"` / `.@"packed"`, off the layout the aggregate was registered with.
        if (expr.Content is Zig.Field lf && Tok(lf.Arg2) == "layout" && TryEvalTypeInfo(lf.Arg0, out var lInfo))
        {
            if (lInfo.Tag is not ("struct" or "union"))
            {
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({lInfo.Type.Describe()}).{lInfo.Tag}.layout`: only a struct or union carries a layout");
            }
            var layout = lInfo.Type.Unqualified is CType.Named ln
                ? _ir.Types.Find(d => d.Name == ln.Name)?.Layout ?? AggregateLayout.Default
                : AggregateLayout.Default;
            tag = layout switch
            {
                AggregateLayout.Packed => "packed",
                AggregateLayout.Sequential => "extern",
                _ => "auto",
            };
            return true;
        }
        // `<info>.mode` of an enum (std.enums.EnumIndexer's `if (@typeInfo(E).@"enum".mode == .nonexhaustive)`).
        if (expr.Content is Zig.Field mf && Tok(mf.Arg2) == "mode" && TryEvalTypeInfo(mf.Arg0, out var mInfo) && mInfo.Tag == "enum")
        {
            tag = mInfo.Type.Unqualified is CType.Enum me && _nonExhaustiveEnums.Contains(me.Name) ? "nonexhaustive" : "exhaustive";
            return true;
        }
        // `<info>.size` on a SLICE — `.slice`, the one pointer size class dotcc's lowering keeps (a slice is
        // its own `CType.Slice`). `*T` / `[*]T` / `[*c]T` share one C pointer, so for those the size is the class
        // the source SPELLED (task #119: std.Random.init's `@typeInfo(Ptr).pointer.size == .one`), and where no
        // spelling gives one it stays the loud cut TryFoldTypeInfoValue raises (std.meta.Elem switches on it).
        // A pointer to an ARRAY with no spelled class is `*[N]T` (`&arr`), `.one` (std.mem.reverseIterator(&arr), task #147).
        if (expr.Content is Zig.Field sz && Tok(sz.Arg2) == "size" && TryEvalTypeInfo(sz.Arg0, out var zInfo)
            && zInfo.Tag == "pointer"
            && (zInfo.Type.Unqualified is CType.Slice ? "slice"
                : zInfo.PointerSize ?? (zInfo.Type.Unqualified is CType.Func or CType.Pointer { Pointee.Unqualified: CType.Array } ? "one" : null)) is { } sizeClass)
        {
            tag = sizeClass;
            return true;
        }
        if (TryEvalTypeInfo(expr, out var info))
        {
            tag = info.Tag;
            payload = info;
            return true;
        }
        // A comptime AGGREGATE field holding an enum literal (road-to-zig-std S3a) — `builtin.cpu.arch`,
        // `builtin.os.tag`, `builtin.mode`. This is what makes a platform conditional FOLD instead of
        // lowering both arms, which matters because the untaken arm is the inline asm / syscall /
        // per-arch code the branch exists to avoid. Checked after the `@typeInfo` producers, which are
        // the more specific shapes.
        if (TryReadComptimeAggregateField(expr) is { Tag: { } aggTag })
        {
            tag = aggTag;
            return true;
        }
        // A module-level alias of one (std.crypto.keccak_p's `const mode = @import("builtin").mode;`, task #161), read
        // through its declaration as TryFoldComptimeCondition reads a module-level bool (zig forbids a local shadowing a
        // declaration, so the name is it).
        if (expr.Content is Zig.Ident { Arg0: var aliasTok } && Tok(aliasTok) is var aliasName
            && _symbols.Resolve(aliasName) is null or { IsGlobal: true }
            && _topLevelConstRhs.TryGetValue(aliasName, out var aliasRhs) && _foldingTopLevelConsts.Add(aliasName))
        {
            try
            {
                if (TryEvalComptimeTag(aliasRhs, out tag, out payload)) { return true; }
            }
            finally
            {
                _foldingTopLevelConsts.Remove(aliasName);
            }
        }
        // A comptime ENUM variable (`const signedness: Signedness = if (from < 0) .signed else .unsigned;` in
        // std.math.IntFittingRange's type body): its value mapped back to the member's name.
        if (expr.Content is Zig.Ident { Arg0: var enumTok } && _symbols.Resolve(Tok(enumTok)) is { } enumSym
            && _comptimeVars.TryGetValue(enumSym, out var enumVar) && enumVar.Type.Unqualified is CType.Enum varEnum
            && _enumMembers.TryGetValue(varEnum.Name, out var varMembers)
            && varMembers.FirstOrDefault(m => m.Value.ConstValue == enumVar.Value).Key is { } memberName)
        {
            tag = memberName;
            return true;
        }
        // A comptime tagged-UNION value (`comptime switch (placeholder.arg)` in std.Io.Writer.print, the
        // Placeholder a comptime call returned): its active variant is the tag, its payload the capture.
        if (TryEvalComptimeUnion(expr, out var unionTag, out var unionPayload))
        {
            tag = unionTag;
            _comptimeUnionPayload = unionPayload;
            return true;
        }
        // A method of a comptime aggregate returning an enum (`builtin.cpu.arch.endian()`, read through a module-level alias
        // such as `native_endian`; std.hash.XxHash3's `swap` asks `native_endian == .big`, task #180): the interpreter runs the
        // method, and its value maps back to the member, so the question folds and the untaken arm is never lowered.
        if (expr.Content is Zig.CallArgs && IsRootedAtComptimeAggregate(expr))
        {
            CExpr? called = null;
            try
            {
                using (EnterThrowawayHoist()) { called = LowerExpr(expr); }
            }
            catch (IrUnsupportedException) { }
            if (called?.Type.Unqualified is CType.Enum calledEnum && Foresee(called) is IrModule.CtInt { Value: var calledValue }
                && _enumMembers.TryGetValue(calledEnum.Name, out var calledMembers)
                && calledMembers.FirstOrDefault(m => (System.Int128)m.Value.ConstValue == calledValue).Key is { } calledMember)
            {
                tag = calledMember;
                return true;
            }
        }
        return false;
    }

    /// <summary>The payload of the comptime union <see cref="TryEvalComptimeTag"/> last matched, spliced to a
    /// literal, for the selected prong's <c>|v|</c> capture (<see cref="EnterComptimeProng"/>). The void value for a
    /// void variant.</summary>
    private CExpr? _comptimeUnionPayload;

    /// <summary>What each <see cref="EnterComptimeProng"/> bound for a comptime union's capture in
    /// <see cref="_comptimeValues"/> (an empty name when nothing), restored by <see cref="ExitComptimeProng"/>.</summary>
    private readonly List<(string Name, CExpr? Prev)> _unionCaptureShadows = new();

    /// <summary>Read a comptime tagged-union value: <paramref name="expr"/> is rooted at a comptime aggregate
    /// (<c>const placeholder = comptime Placeholder.parse(…)</c>, held by the interpreter), and evaluates to a
    /// union. Yields the active variant's name and its payload spliced to a literal (the void value for a void
    /// variant).
    /// Anything else is false, so the switch lowers at runtime as before.</summary>
    private bool TryEvalComptimeUnion(Item expr, out string variant, out CExpr? payload)
    {
        variant = "";
        payload = null;
        var root = expr;
        while (root.Content is Zig.Field or Zig.Grouped)
        {
            root = root.Content is Zig.Field rf ? rf.Arg0 : ((Zig.Grouped)root.Content).Arg1;
        }
        if (root.Content is not Zig.Ident rid || _symbols.Resolve(Tok(rid.Arg0)) is not { } rootSym
            || !_ir.ComptimeGlobals.ContainsKey(rootSym))
        {
            return false;
        }
        CExpr lowered;
        using (EnterThrowawayHoist()) { lowered = LowerExpr(expr); }
        if (_ir.EvalComptimeValue(lowered) is not IrModule.CtStruct value
            || value.Type.Unqualified is not CType.Named { Name: var unionName }
            || !_unions.TryGetValue(unionName, out var info)
            || !value.Fields.TryGetValue(info.TagFieldName, out var tagValue) || tagValue is not IrModule.CtInt tagInt
            || info.TagType.Unqualified is not CType.Enum tagEnum
            || !_enumMembers.TryGetValue(tagEnum.Name, out var members))
        {
            return false;
        }
        var match = members.FirstOrDefault(m => m.Value.ConstValue == (long)tagInt.Value);
        if (match.Key is not { } name) { return false; }
        variant = name;
        if (info.Variants.TryGetValue(name, out var variantType) && variantType.Unqualified is CType.VoidType)
        {
            payload = new DefaultLit { Type = CType.Void };
        }
        else if (value.Fields.GetValueOrDefault(info.PayloadFieldName) is IrModule.CtStruct payloadStruct
            && payloadStruct.Fields.TryGetValue(name, out var payloadValue))
        {
            payload = _ir.SpliceComptimeValue(payloadValue);
        }
        return true;
    }

    /// <summary>Fold <c>&lt;comptime tag&gt; == .name</c> / <c>!=</c> to a boolean literal — the
    /// non-<c>switch</c> half of how a tag is consumed (<c>info.signedness == .unsigned</c>). Either
    /// operand may be the tag. Returns false when this is not a tag comparison, so the ordinary
    /// binary lowering runs.</summary>
    private bool TryFoldComptimeTagCompare(Item leftItem, Item rightItem, bool negate, out CExpr value)
    {
        value = null!;
        string? tag = null;
        string? lit = null;
        if (TryEvalComptimeTag(leftItem, out var lt, out _) && rightItem.Content is Zig.EnumLit rel)
        {
            tag = lt;
            lit = Tok(rel.Arg1);
        }
        else if (TryEvalComptimeTag(rightItem, out var rt, out _) && leftItem.Content is Zig.EnumLit lel)
        {
            tag = rt;
            lit = Tok(lel.Arg1);
        }
        if (tag is null || lit is null) { return false; }
        var equal = tag == lit;
        value = new LitBool(negate ? !equal : equal) { Type = CType.Bool };
        return true;
    }

    /// <summary>One decomposed <c>switch</c> prong (zig's <c>SwitchCase =&gt; PtrIndexPayload? AssignExpr</c>): its case-value
    /// list, an optional payload capture (by value or by reference, with an optional tag name), and exactly one body form: a
    /// braced block (<see cref="Comptime"/> for <c>comptime { … }</c>), a value expression, a <c>return [v]</c>, a jump, an
    /// or assignment. Every switch position reads prongs through this view.</summary>
    private sealed record ZigProng(Item CaseVals, string? CaptureName, Item? Block, Item? Expr, Item? Return, bool ReturnsVoid,
        Item? Jump = null, (Item Target, Item Op, Item Value)? Assign = null, string? Cut = null,
        bool ByRef = false, string? TagName = null, bool Comptime = false)
    {
        /// <summary>True for a prong with a payload capture that binds a name (<c>|_|</c> binds none).</summary>
        public bool Captures => CaptureName is { } c && c != "_";
    }

    /// <summary>Decompose a prong into <see cref="ZigProng"/>; an <c>inline</c> prong decomposes as the prong it wraps.</summary>
    private static ZigProng DecomposeProng(Item prong) => prong.Content switch
    {
        Zig.InlineProng p => DecomposeProng(p.Arg1),
        Zig.Prong p => ProngOf(p.Arg0, p.Arg2, p.Arg3),
        _ => throw new IrUnsupportedException("zig switch prong: " + (prong.Content?.GetType().Name ?? "null")),
    };

    /// <summary>The parts of an optional payload capture (zig's PtrIndexPayload): <c>|x|</c>, <c>|*x|</c>, <c>|x, i|</c>. All
    /// null / false for no payload.</summary>
    private static (string? Name, bool ByRef, string? Tag) PayloadParts(Item? payload) => payload?.Content is Zig.Payload pl
        ? (Tok(pl.Arg2), pl.Arg1 is not null, pl.Arg3?.Content is Zig.PayloadTag t ? Tok(t.Arg1) : null)
        : (null, false, null);

    /// <summary>The <see cref="ZigProng"/> view of <c>caseVals =&gt; payload? body</c>, the body classified by what it is.</summary>
    private static ZigProng ProngOf(Item caseVals, Item? payload, Item body)
    {
        var (capture, byRef, tag) = PayloadParts(payload);
        var view = new ZigProng(caseVals, capture, null, null, null, false, ByRef: byRef, TagName: tag);
        return body.Content switch
        {
            Zig.Block => view with { Block = body },
            Zig.ProngComptimeBlock c => view with { Block = c.Arg1, Comptime = true },
            Zig.ProngAssign a => view with { Assign = (a.Arg0, a.Arg1, a.Arg2) },
            Zig.ReturnExpr { Arg1: null } => view with { ReturnsVoid = true },
            Zig.ReturnExpr r => view with { Return = r.Arg1 },
            Zig.FbBreak or Zig.FbBreakLabel or Zig.FbBreakLabelValue or Zig.FbBreakValue
                or Zig.FbContinue or Zig.FbContinueLabel or Zig.FbContinueLabelValue => view with { Jump = body },
            _ => view with { Expr = body },
        };
    }

    /// <summary><c>info.sentinel()</c> over a folded <c>@typeInfo</c> pointer or array payload, as a comptime optional
    /// (task #213): the spelled sentinel (<see cref="ZigSentinel"/>), or null for a type spelled without one. The lowered
    /// type erases a sentinel, so a type whose spelling is not in reach (no type argument, alias or struct field spelled it)
    /// is a loud cut rather than a guess; so is a sentinel that is not an integer.</summary>
    private bool TryTypeInfoSentinel(Item expr, out (bool HasValue, long Value, CType Inner) info)
    {
        info = default;
        if (expr.Content is not Zig.CallArgs { Arg2: null, Arg0.Content: Zig.Field { Arg2: var methodTok } receiver }
            || Tok(methodTok) != "sentinel"
            || !TryEvalTypeInfo(receiver.Arg0, out var typeInfo) || typeInfo.Tag is not ("pointer" or "array"))
        {
            return false;
        }
        var element = typeInfo.Type.Unqualified switch
        {
            CType.Pointer p => p.Pointee,
            CType.Slice s => s.Element,
            CType.Array a => a.Element,
            _ => CType.Void,
        };
        switch (typeInfo.Sentinel)
        {
            case null:
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({typeInfo.Type.Describe()}).{typeInfo.Tag}.sentinel()`: dotcc erases a sentinel in the "
                    + "lowered type, and nothing that spelled this one is in reach (a type argument, a type alias or a struct "
                    + "field spelled `[:0]T` or `[]T` carries it)");
            case { End: null }:
                info = (false, 0, element.Unqualified);
                return true;
            case { End.Value: { } sentinel } when sentinel >= long.MinValue && sentinel <= long.MaxValue:
                info = (true, (long)sentinel, element.Unqualified);
                return true;
            default:
                throw new IrUnsupportedException(
                    $"zig `@typeInfo({typeInfo.Type.Describe()}).{typeInfo.Tag}.sentinel()`: a sentinel that is not an integer "
                    + "is not modeled");
        }
    }

    /// <summary>The tag an enum literal names: <c>.int</c>, and the keyword-named <c>.undefined</c> / <c>.null</c> (the
    /// same record, spelled by its token); null for any other node.</summary>
    private static string? EnumLitName(Item lit) => lit.Content is Zig.EnumLit el ? Tok(el.Arg1) : null;

    /// <summary>Select the prong a <c>switch</c> over a COMPTIME TAG takes, or null when the subject
    /// is not comptime-known (the caller then lowers an ordinary runtime switch). The tag is matched
    /// against each prong's <c>.name</c> case values, with an <c>else</c> prong as the fallback —
    /// only the selected prong is then lowered, so the arms that do not apply never instantiate a
    /// generic, never demand a field the type does not have, and never fail to compile. That is the
    /// whole point of the fold: <c>switch (@typeInfo(T))</c> is how std asks "which kind is T", and
    /// every non-taken arm is written for a different kind.</summary>
    private ZigProng? SelectComptimeProng(Item subjectItem, Item prongsItem, out ZigTypeInfo? payload)
    {
        _comptimeUnionPayload = null;
        _typeSwitchSubject = null;
        // A switch over a TYPE (std.Io.Writer.printInt's `switch (@TypeOf(value)) { isize, usize => {}, comptime_int =>
        // …, else => … }`): prongs are types, matched by type equality.
        if (TrySelectTypeProng(subjectItem, prongsItem) is { } typeProng)
        {
            payload = null;
            // A captured prong (`else => |U| U`) binds the subject type; EnterComptimeProng reads it.
            if (typeProng.CaptureName is { } && TryTypeAliasRhs(subjectItem, out var capturedType))
            {
                _typeSwitchSubject = capturedType;
            }
            return typeProng;
        }
        // A comptime BOOL subject whose prongs are `true` / `false` (`switch (wide) { true => u32, false => u8 }`, task #84).
        if (TrySelectBoolProng(subjectItem, prongsItem) is { } boolProng) { payload = null; return boolProng; }
        if (!TryEvalComptimeTag(subjectItem, out var tag, out payload)) { return null; }
        ZigProng? elseProng = null;
        foreach (var prongItem in Flatten(prongsItem))
        {
            var prong = DecomposeProng(prongItem);
            if (prong.ByRef)
            {
                throw new IrUnsupportedException(
                    "zig `switch (@typeInfo(T)) { … => |*x| … }`: a comptime `std.builtin.Type` value has no storage, so it "
                    + "cannot be captured by reference");
            }
            if (prong.CaseVals.Content is Zig.CaseElse) { elseProng = prong; continue; }
            foreach (var (lo, hi) in WalkCaseValItems(prong.CaseVals))
            {
                if (hi is not null)
                {
                    throw new IrUnsupportedException(
                        "zig `switch (@typeInfo(T))`: a `lo...hi` range is not a tag — prongs match `.int` / `.pointer` / "
                        + "`.@\"struct\"` literals or `else`");
                }
                if (EnumLitName(lo) is not { } litName)
                {
                    throw new IrUnsupportedException(
                        "zig `switch (@typeInfo(T))`: a prong's case value must be a `.tag` enum literal or `else`");
                }
                if (litName == tag) { return prong.Cut is { } cut ? throw new IrUnsupportedException(cut) : prong; }
            }
        }
        if (elseProng is not null) { return elseProng.Cut is { } elseCut ? throw new IrUnsupportedException(elseCut) : elseProng; }
        throw new IrUnsupportedException(
            $"zig `switch` over a comptime `.{tag}`: no prong matches it and there is no `else` "
            + "(real zig would reject the switch as non-exhaustive)");
    }

    /// <summary>The prong a switch over a comptime-known BOOL selects, when every case value is <c>true</c> / <c>false</c>
    /// (or <c>else</c>). Null when the prongs are not bool literals or the subject is not known at compile time.</summary>
    private ZigProng? TrySelectBoolProng(Item subjectItem, Item prongsItem)
    {
        // Any switch passes through here; one whose prongs a comptime fold cannot take (a `|*x|` by-reference capture) is
        // simply not a comptime bool switch.
        List<ZigProng> prongs;
        try { prongs = Flatten(prongsItem).Select(DecomposeProng).ToList(); }
        catch (IrUnsupportedException) { return null; }
        bool? Lit(Item it) => it.Content switch
        {
            Zig.TrueLit => true,
            Zig.FalseLit => false,
            _ => null,
        };
        var allBool = prongs.All(p => p.CaseVals.Content is Zig.CaseElse
            || WalkCaseValItems(p.CaseVals).All(v => v.Hi is null && Lit(v.Lo) is not null));
        if (!allBool || prongs.All(p => p.CaseVals.Content is Zig.CaseElse)) { return null; }
        if (TryFoldTypeIfCondition(subjectItem) is not { } value) { return null; }
        var chosen = prongs.FirstOrDefault(p => p.CaseVals.Content is not Zig.CaseElse
                                                && WalkCaseValItems(p.CaseVals).Any(v => Lit(v.Lo) == value))
                     ?? prongs.FirstOrDefault(p => p.CaseVals.Content is Zig.CaseElse);
        return chosen is { Cut: { } cut } ? throw new IrUnsupportedException(cut) : chosen;
    }

    /// <summary>The prong a switch over a TYPE subject selects: <c>@TypeOf(x)</c> or a type binding, each prong's case
    /// values compared as types (<see cref="TryFoldTypeEquality"/>). Null when the subject is not a type, or a case
    /// value does not answer as one.</summary>
    private ZigProng? TrySelectTypeProng(Item subjectItem, Item prongsItem)
    {
        var subject = subjectItem;
        while (subject.Content is Zig.Grouped g) { subject = g.Arg1; }
        var isType = subject.Content is Zig.BuiltinCall { Arg2: not null, Arg0: var tb } && Tok(tb) == "@TypeOf"
                     || subject.Content is Zig.Ident ti && _typeAliases.ContainsKey(Tok(ti.Arg0)) && _symbols.Resolve(Tok(ti.Arg0)) is null;
        if (!isType || !TryTypeAliasRhs(subject, out _)) { return null; }
        ZigProng? elseProng = null;
        foreach (var prongItem in Flatten(prongsItem))
        {
            var prong = DecomposeProng(prongItem);
            if (prong.CaseVals.Content is Zig.CaseElse) { elseProng = prong; continue; }
            foreach (var (lo, hi) in WalkCaseValItems(prong.CaseVals))
            {
                if (hi is not null) { return null; }
                // A case type dotcc does not lower (std.fmt.parse_float's `f16, f32, f64 => u64, f80, f128 => u128`)
                // is not the subject's, which did lower: it cannot match, so it is passed over.
                if (TryFoldTypeEquality(subject, lo) is true) { return prong.Cut is { } cut ? throw new IrUnsupportedException(cut) : prong; }
            }
        }
        if (elseProng is not null) { return elseProng.Cut is { } elseCut ? throw new IrUnsupportedException(elseCut) : elseProng; }
        throw new IrUnsupportedException("zig `switch` over a comptime TYPE: no prong matches it and there is no `else`");
    }

    /// <summary>Bind a folded prong's <c>|i|</c> capture to the switch subject's payload for the
    /// duration of that arm, shadow-saving any previous binding of the name. <c>_</c> binds nothing;
    /// a capture on a subject with no payload (a bare <c>signedness</c> tag) is a loud cut. Paired
    /// with <see cref="ExitComptimeProng"/>.</summary>
    private void EnterComptimeProng(ZigProng prong, ZigTypeInfo? payload)
    {
        // An empty name is the "bound nothing" marker, so Enter/Exit always pair one-for-one whether or
        // not this prong actually captures.
        _typeInfoShadows.Add(("", null));
        _unionCaptureShadows.Add(("", null));
        _typeCaptureShadows.Add(("", null));
        if (prong.CaptureName is not { } name || name == "_") { return; }
        // `else => |U| U` over a TYPE subject (task #86): the capture is the subject type, bound as an alias for the arm.
        if (payload is null && _typeSwitchSubject is { } subjectType)
        {
            _typeCaptureShadows[^1] = (name, _typeAliases.TryGetValue(name, out var prevType) ? prevType : null);
            _typeAliases[name] = subjectType;
            return;
        }
        // A comptime union's variant payload (TryEvalComptimeUnion): the capture is that literal.
        if (payload is null && _comptimeUnionPayload is { } unionPayload)
        {
            _unionCaptureShadows[^1] = (name, _comptimeValues.GetValueOrDefault(name));
            _comptimeValues[name] = unionPayload;
            return;
        }
        if (payload is null)
        {
            throw new IrUnsupportedException(
                $"zig `switch` prong capture `|{name}|`: this comptime tag carries no payload to bind");
        }
        _typeInfoShadows[^1] = (name, _typeInfoBindings.GetValueOrDefault(name));
        _typeInfoBindings[name] = payload;
    }

    /// <summary>The subject type of the type switch <see cref="SelectComptimeProng"/> last selected a captured prong of, for
    /// <see cref="EnterComptimeProng"/> to bind the capture to; null otherwise.</summary>
    private CType? _typeSwitchSubject;

    /// <summary>Type aliases a type switch's prong capture shadowed, restored by <see cref="ExitComptimeProng"/>.</summary>
    private readonly List<(string Name, CType? Prev)> _typeCaptureShadows = new();

    /// <summary>Restore what <see cref="EnterComptimeProng"/> shadowed.</summary>
    private void ExitComptimeProng()
    {
        var (typeName, typePrev) = _typeCaptureShadows[^1];
        _typeCaptureShadows.RemoveAt(_typeCaptureShadows.Count - 1);
        if (typeName.Length > 0)
        {
            if (typePrev is { } tp) { _typeAliases[typeName] = tp; } else { _typeAliases.Remove(typeName); }
        }
        var (unionName, unionPrev) = _unionCaptureShadows[^1];
        _unionCaptureShadows.RemoveAt(_unionCaptureShadows.Count - 1);
        if (unionName.Length > 0)
        {
            if (unionPrev is { } up) { _comptimeValues[unionName] = up; } else { _comptimeValues.Remove(unionName); }
        }
        var (name, prev) = _typeInfoShadows[^1];
        _typeInfoShadows.RemoveAt(_typeInfoShadows.Count - 1);
        if (name.Length == 0) { return; }
        if (prev is { } p) { _typeInfoBindings[name] = p; } else { _typeInfoBindings.Remove(name); }
    }
}
