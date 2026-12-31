#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Which values zig takes at a place of another type: one rule (<see cref="Coerces"/>) for a declaration, a store, an
/// argument, a result, a field, an element, the payload that an <c>orelse</c> takes out, and the type that several values meet
/// at. One concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    // ---- the rule ----------------------------------------------------------

    /// <summary>Whether zig converts a value of type <paramref name="from"/> into <paramref name="to"/> by itself. It says yes
    /// where the lowered types do not tell what zig goes by: whether a pointer is a <c>*T</c>, a <c>[*]T</c> or a <c>[*c]T</c>,
    /// and whether it may be null.</summary>
    private bool Coerces(CType from, CType to) => SameInMemory(from, to, writable: false) || (from.Unqualified, to.Unqualified) switch
    {
        (_, CType.Optional optional) => Coerces(from, optional.Inner),
        (CType.ErrorSetType error, CType.ErrorUnion union) => error.Set.GoesInto(union.Set) || Coerces(from, union.Payload),
        (_, CType.ErrorUnion union) => Coerces(from, union.Payload),
        (CType.EnumLiteral, CType.Enum or CType.Named) => true,
        (CType.Named union, CType.Enum tag) => IsTagOf(tag, union),
        (CType.Enum tag, CType.Named union) => IsTagOf(tag, union),
        (CType.Pointer p, CType.Pointer q) => PointerCoerces(p.Pointee, q.Pointee),
        (CType.Func, CType.Pointer { Pointee: var opaque }) => opaque.Unqualified is CType.VoidType && opaque.IsConst,
        // Nothing can be stored through a pointer to an array of no elements, so it may lose its `const`: `""` is a `[]u8`. It
        // may not when it keeps its sentinel, which can.
        (CType.Pointer { Pointee: var pointee }, CType.Slice slice) => IsEmptyLiteralAddress(from) || pointee.Unqualified is CType.Array array
            && ElementsCoerce(array.Count == 0 && slice.Sentinel is null ? array.Element : ElementOf(pointee, array), slice.Element) && KeepsSentinel(array.Sentinel, slice.Sentinel),
        (CType.Slice slice, CType.Pointer { Pointee: var pointee }) => slice.Sentinel is not null && pointee.Unqualified is not CType.Array
            && ElementsCoerce(slice.Element, pointee),
        // An array whose length is open (`[_]T`) takes that of the value.
        (CType.Array a, CType.Array b) => (b.Count is null || a.Count == b.Count) && SameInMemory(a.Element, b.Element, writable: false) && KeepsSentinel(a.Sentinel, b.Sentinel),
        (CType.Tuple a, CType.Tuple b) => a.Elements.Count == b.Elements.Count && a.Elements.Zip(b.Elements).All(e => Coerces(e.First, e.Second)),
        (CType.Tuple a, CType.Array b) => a.Elements.Count == b.Count && a.Elements.All(e => Coerces(e, b.Element)),
        (CType.Array a, CType.Vector b) => a.Count == b.Count && Coerces(a.Element, b.Element),
        (CType.Vector a, CType.Array b) => a.Count == b.Count && Coerces(a.Element, b.Element),
        (CType.Vector a, CType.Vector b) => a.Count == b.Count && Coerces(a.Element, b.Element),
        _ => IsNumber(from) && IsNumber(to) && WidensNumber(from, to),
    };

    /// <summary>Whether a type is the one of <c>&amp;.{}</c> where no place gives it another: a pointer to a tuple without
    /// elements, which is an empty slice of anything.</summary>
    private static bool IsEmptyLiteralAddress(CType type) => type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Tuple { Elements.Count: 0 } };

    /// <summary>Whether the enum <paramref name="tag"/> is the tag of the <paramref name="union"/>.</summary>
    private bool IsTagOf(CType.Enum tag, CType.Named union) => _unions.TryGetValue(union.Name, out var info) && info.TagType.Name == tag.Name;

    /// <summary>Whether zig converts a pointer to <paramref name="from"/> into one to <paramref name="to"/>. It may not lose a
    /// <c>const</c>, unless it points to an array or a tuple without elements and becomes an <c>*anyopaque</c>.</summary>
    private static bool PointerCoerces(CType from, CType to)
    {
        var holdsNothing = from.Unqualified is CType.Array { Count: 0 } or CType.Tuple { Elements.Count: 0 };
        if (from.IsConst && !to.IsConst && !(holdsNothing && to.Unqualified is CType.VoidType)) { return false; }
        return (from.Unqualified, to.Unqualified) switch
        {
            (var pointee, CType.VoidType) => pointee is not (CType.Pointer or CType.Slice or CType.Func),
            (CType.Array a, CType.Array b) => a.Count == b.Count && ElementsCoerce(ElementOf(from, a), ElementOf(to, b)) && KeepsSentinel(a.Sentinel, b.Sentinel),
            (CType.Array a, _) => ElementsCoerce(ElementOf(from, a), to),
            (_, CType.Array { Count: 1 } b) => ElementsCoerce(from, ElementOf(to, b)),
            _ => ElementsCoerce(from, to),
        };
    }

    /// <summary>The element of an <paramref name="array"/> behind a pointer to <paramref name="pointee"/>: const when the array
    /// is.</summary>
    private static CType ElementOf(CType pointee, CType.Array array) => pointee.IsConst ? array.Element.WithQuals(TypeQual.Const) : array.Element;

    /// <summary>Whether what a pointer or a slice leads to can be seen as elements of another type: a constant one only as
    /// constant.</summary>
    private static bool ElementsCoerce(CType from, CType to) => (to.IsConst || !from.IsConst) && SameInMemory(from, to, writable: !to.IsConst);

    /// <summary>Whether what ends in the sentinel <paramref name="own"/> goes where <paramref name="wanted"/> has to be at the
    /// end. A sentinel can be dropped, but not made up.</summary>
    private static bool KeepsSentinel(CType.SliceSentinel? own, CType.SliceSentinel? wanted) => wanted is null || own == wanted;

    /// <summary>Whether a value of type <paramref name="from"/> is one of <paramref name="to"/> as it lies in memory. That is
    /// what zig asks of anything inside a pointer, a slice, an optional or an error union, where there is no converting it.
    /// Integers of one width and sign are one, whatever they are called.</summary>
    /// <param name="writable">Whether a <paramref name="to"/> can be stored there, so that it has to be a
    /// <paramref name="from"/> as well.</param>
    private static bool SameInMemory(CType from, CType to, bool writable) => (from.Unqualified, to.Unqualified) switch
    {
        (CType.Prim a, CType.Prim b) => IntegerTypeOf(a) is { } x && IntegerTypeOf(b) is { } y
            ? x.Bits == y.Bits && x.Signed == y.Signed
            : a.Integer == b.Integer && a.Bits == b.Bits && (a.Name == "_Bool") == (b.Name == "_Bool"),
        (CType.Pointer a, CType.Pointer b) => LeadAlike(a.Pointee, b.Pointee, writable),
        (CType.Slice a, CType.Slice b) => LeadAlike(a.Element, b.Element, writable) && (writable ? a.Sentinel == b.Sentinel : KeepsSentinel(a.Sentinel, b.Sentinel)),
        (CType.Func a, CType.Func b) => a.Params.Count == b.Params.Count && SameInMemory(a.Return, b.Return, writable)
            && a.Params.Zip(b.Params).All(p => SameInMemory(p.Second, p.First, writable)),
        (CType.Optional a, CType.Optional b) => SameInMemory(a.Inner, b.Inner, writable),
        (CType.ErrorUnion a, CType.ErrorUnion b) => SameErrors(a.Set, b.Set, writable) && SameInMemory(a.Payload, b.Payload, writable),
        (CType.ErrorSetType a, CType.ErrorSetType b) => SameErrors(a.Set, b.Set, writable),
        (CType.Array a, CType.Array b) => a.Count == b.Count && a.Sentinel == b.Sentinel && SameInMemory(a.Element, b.Element, writable),
        (CType.Vector a, CType.Vector b) => a.Count == b.Count && SameInMemory(a.Element, b.Element, writable),
        (CType.Tuple a, CType.Tuple b) => a.Elements.Count == b.Elements.Count && a.Elements.Zip(b.Elements).All(e => SameInMemory(e.First, e.Second, writable)),
        (CType.ZigList a, CType.ZigList b) => SameInMemory(a.Element, b.Element, writable: true),
        var (a, b) => a.Equals(b) || IsVoid(a) && IsVoid(b),
    };

    /// <summary><see cref="SameInMemory"/> for two error sets: every error of the one is one of the other, and the other way
    /// round as well where the place can be written through.</summary>
    private static bool SameErrors(CType.ErrorMembers from, CType.ErrorMembers to, bool writable)
        => from.GoesInto(to) && (!writable || to.GoesInto(from));

    /// <summary>Whether two pointers or slices lead to one type, const for both, or for the second alone where nothing can be
    /// stored in its place.</summary>
    private static bool LeadAlike(CType from, CType to, bool writable)
        => (from.IsConst == to.IsConst || to.IsConst && !writable) && SameInMemory(from, to, writable || !to.IsConst);

    /// <summary>Whether a type is zig's <c>void</c>, also where it stands for a type parameter, as C#'s <c>Unit</c>.</summary>
    private static bool IsVoid(CType type) => type.Unqualified is CType.VoidType or CType.Named { Name: RuntimeTypeNames.Unit };

    // ---- what it is asked of -----------------------------------------------

    /// <summary>The type zig gives a lowered value, where the IR has it with another: a string literal is a pointer to its bytes,
    /// and what compares is a <c>bool</c>.</summary>
    private CType ZigTypeOf(CExpr value) => IsZigBoolValue(value) ? CType.Bool
        : StringArrayType(value) is { } text ? new CType.Pointer(text.WithQuals(TypeQual.Const))
        : value.Type;

    /// <summary>Refuse, as zig does, a value at a place of a type that it does not convert to.</summary>
    /// <param name="source">What the value was lowered from. Null for one that has been brought to the place already, as the arm of
    /// an <c>if</c> has: an array there is the pointer that it became, which C# has the same expression for.</param>
    private void RejectOtherType(CExpr value, CType? place, Item? source)
    {
        if (place is null || IsUnreachableCallExpr(value) || IsUndefined(Unparen(value) is Unary { Op: UnOp.AddrOf, Operand: var pointee } ? pointee : value)) { return; }
        if (source is null && value.Type.Unqualified is CType.Array && place.Unqualified is CType.Pointer) { return; }
        if (IsNullValue(value))
        {
            if (!TakesNull(place)) { throw new CompileException(Expected(place, "@TypeOf(null)")); }
            return;
        }
        var (type, held) = (ZigTypeOf(value), HeldBy(place));
        if (IsNumber(type) && IsNumber(held)) { RejectOtherNumber(value, place, source); }
        // Each element of a literal is a value of its own.
        else if (Unparen(value) is TupleNew { Elements: var elements } && held.Unqualified is CType.Array { Element: var element, Count: var count } && count == elements.Count)
        {
            foreach (var part in elements) { RejectOtherType(part, element, null); }
        }
        else if (!IsStringPlace(place) && !Coerces(type, place) && !CoercesCut(value, place))
        {
            if (type.Unqualified is CType.Array && held.Unqualified is CType.Slice)
            {
                throw new CompileException($"zig: array literal requires address-of operator (&) to coerce to slice type '{ZigName(held)}'");
            }
            var untyped = source is not null && IsNumber(type) && IsUntypedNumber(source, value);
            throw new CompileException(Expected(place, untyped ? UntypedName(type) : ZigName(type)) + (held.Unqualified is CType.Pointer && IntegerTypeOf(type) is not null
                ? " (zig takes an integer for a `[*c]T`, which is not supported yet: write `@ptrFromInt`)" : ""));
        }
    }

    /// <summary>zig's name of the type that an untyped number has, which the IR carries in <paramref name="type"/>.</summary>
    private static string UntypedName(CType type) => IntegerTypeOf(type) is null ? "comptime_float" : "comptime_int";

    /// <summary>zig's error for a value where another type is expected.</summary>
    private static string Expected(CType place, string found) => $"zig: expected type '{ZigName(place)}', found '{found}'";

    /// <summary>What an optional or an error union holds in the end, through as many of them as there are (<c>?E!?u8</c>).</summary>
    private static CType HeldBy(CType place) => place.Unqualified switch
    {
        CType.Optional o => HeldBy(o.Inner),
        CType.ErrorUnion u => HeldBy(u.Payload),
        _ => place,
    };

    /// <summary>Whether a <c>null</c> goes into a place: an optional, or a pointer, whose type does not say whether it is
    /// one.</summary>
    private static bool TakesNull(CType place) => place.Unqualified switch
    {
        CType.Optional or CType.Pointer or CType.Func => true,
        CType.ErrorUnion u => TakesNull(u.Payload),
        _ => false,
    };

    /// <summary>Whether a place has the type that a string literal is lowered with, C's <c>char[N]</c>. zig spells no such
    /// type, so the place was made for one.</summary>
    private static bool IsStringPlace(CType place) => place.Unqualified is CType.Array { Element.Unqualified: CType.Prim { Name: "char" } };

    /// <summary>Whether zig converts a slice as what it is there when its bounds are known: a pointer to an array
    /// (<c>buf[0..4]</c>), or the array itself (<c>buf[0..4].*</c>), whose address is such a pointer again. dotcc has a slice for
    /// all three. Where it does not know the length, and an array is wanted, zig is taken to know that it fits.</summary>
    private bool CoercesCut(CExpr value, CType place)
    {
        if (Unparen(value) is Unary { Op: UnOp.AddrOf, Operand: { Type.Unqualified: CType.Slice } array }) { return Coerces(array.Type, place) || CoercesCut(array, place); }
        if (value.Type.Unqualified is not CType.Slice slice || !MayBeCut(value)) { return false; }
        var target = HeldBy(place);
        var length = CutLength(value) ?? target.Unqualified switch
        {
            CType.Pointer { Pointee.Unqualified: CType.Array pointed } => pointed.Count,
            CType.Array wanted => wanted.Count,
            CType.Vector wanted => wanted.Count,
            _ => null,
        };
        if (length is null) { return false; }
        var cut = new CType.Array(slice.Element.Unqualified, length) { Sentinel = slice.Sentinel }.WithQuals(slice.Element.Quals);
        return Coerces(target.Unqualified is CType.Pointer ? new CType.Pointer(cut) : cut, target);
    }

    /// <summary>Whether a slice may be one that zig knows the length of: it is cut here, or a name without a declared type stands
    /// for it. Any other has a type that is spelled somewhere, a parameter's, a field's or a result's.</summary>
    private bool MayBeCut(CExpr value) => Unparen(value) switch
    {
        SliceNew => true,
        ComptimeFold fold => MayBeCut(fold.Resolved ?? fold.Inner),
        VarRef { Sym: var name } => name.Kind != SymKind.Param && !_annotatedLocals.Contains(name),
        _ => false,
    };

    /// <summary>The length of a slice that was cut at known bounds, which zig has in its type; null for any other.</summary>
    private int? CutLength(CExpr value) => Unparen(value) switch
    {
        SliceNew { Len: var length } => (int?)ComptimeLong(length),
        VarRef { Sym: var name } when !_annotatedLocals.Contains(name) && _constLocalValues.TryGetValue(name, out var initializer) => CutLength(initializer),
        _ => null,
    };

    // ---- names -------------------------------------------------------------

    /// <summary>zig's name of a type, for an error. One that dotcc does not tell from another has the plainer name: every
    /// pointer is a <c>*T</c>, and a <c>usize</c> a <c>u64</c>.</summary>
    private static string ZigName(CType type)
    {
        static string Led(CType to) => (to.IsConst ? "const " : "") + ZigName(to);
        static string End(CType.SliceSentinel? sentinel) => sentinel is null ? "" : ":" + sentinel.Describe();
        static string Many(IEnumerable<CType> types) => string.Join(", ", types.Select(ZigName));
        static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
        return type.Unqualified switch
        {
            CType.Named named when !IsVoid(type) => named.Name,
            CType.Prim or CType.Enum => MangleType(IntegerTypeOf(type) ?? type),
            CType.Float128Type => "f128",
            CType.Pointer { Pointee: var to } => "*" + (to.Unqualified is CType.VoidType ? (to.IsConst ? "const " : "") + "anyopaque" : Led(to)),
            CType.Slice s => "[" + End(s.Sentinel) + "]" + Led(s.Element),
            CType.Array a => "[" + (a.Count is { } n ? Number(n) : "_") + End(a.Sentinel) + "]" + ZigName(a.Element),
            CType.Vector v => "@Vector(" + Number(v.Count) + ", " + ZigName(v.Element) + ")",
            CType.Optional o => "?" + ZigName(o.Inner),
            CType.ErrorSetType e => ZigSetName(e.Set),
            CType.ErrorUnion u => ZigSetName(u.Set) + "!" + ZigName(u.Payload),
            CType.Tuple t => "struct { " + Many(t.Elements) + " }",
            CType.Func f => "*const fn (" + Many(f.Params) + ") " + ZigName(f.Return),
            CType.EnumLiteral => "@EnumLiteral()",
            _ => IsVoid(type) ? "void" : type.Unqualified.Describe(),
        };
    }
}
