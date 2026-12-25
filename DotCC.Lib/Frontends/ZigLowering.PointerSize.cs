#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>A zig pointer's SIZE class (<c>@typeInfo(P).pointer.size</c>: <c>.one</c>, <c>.many</c>, <c>.c</c>) where
/// the source spelled it (task #119). dotcc lowers <c>*T</c>, <c>[*]T</c> and <c>[*c]T</c> to one C pointer, so the
/// class is not recoverable from the lowered <see cref="CType"/>, and
/// rides ALONGSIDE the type, read from the spelling: a type alias, a typed local,
/// a parameter, <c>&amp;x</c> (always a single-item pointer), and an <c>anytype</c> argument (std.Random.init's
/// <c>assert(@typeInfo(Ptr).pointer.size == .one)</c> over the <c>*Xoshiro256</c> it is handed). A pointer whose class
/// no spelling gives stays the loud cut in <see cref="TryFoldTypeInfoValue"/>. (A slice's class, <c>.slice</c>, is its
/// own <see cref="CType.Slice"/>.)</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Each type-binding name → the size class of the pointer type bound to it (<c>const Ptr = @TypeOf(pointer);</c>),
    /// set or cleared with every alias binding.</summary>
    private readonly ZigNameFacts<string> _declaredPtrSize;

    /// <summary>Each pointer-valued symbol's size class, where its declaration spelled one (a typed local or a parameter)
    /// or its initializer carries one (<c>&amp;x</c>).</summary>
    private readonly Dictionary<Symbol, string> _valuePtrSize = new();

    /// <summary>Each generic `anytype` parameter's size class while its instance's SIGNATURE lowers (shadow-saved, like its
    /// type in <see cref="_anytypeSeeds"/>).</summary>
    private readonly Dictionary<string, string> _anytypeSeedPtrSize = new(System.StringComparer.Ordinal);

    /// <summary>Each generic instance's `anytype` parameter size classes, read from the call site's arguments; the
    /// instance BODY gives them to the parameter symbols (<see cref="RecordParamPtrSizes"/>).</summary>
    private readonly Dictionary<Symbol, Dictionary<string, string>> _instanceAnytypePtrSize = new();

    /// <summary>The names of the type aliases the body being lowered declares (<c>const Ptr = @TypeOf(pointer);</c>), in
    /// order, cleared per body: an in-function struct's deferred methods take them as seeds (task #124).</summary>
    private readonly List<string> _bodyTypeAliases = new();

    /// <summary>Set or clear a type-binding name's pointer size class (see <see cref="_declaredPtrSize"/>).</summary>
    private void SetDeclaredPtrSize(string name, string? size)
    {
        if (size is { } s) { _declaredPtrSize[name] = s; } else { _declaredPtrSize.Remove(name); }
    }

    /// <summary>The size class a pointer TYPE's AST spells, or null: the pointer prefix itself, a name bound to one
    /// (<see cref="_declaredPtrSize"/>), or <c>@TypeOf(v)</c> of a value whose class is known.</summary>
    private string? PointerSizeOfTypeArg(Item typeAst) => typeAst.Content switch
    {
        Zig.Grouped g => PointerSizeOfTypeArg(g.Arg1),
        Zig.TyPointer or Zig.TyPtrConst or Zig.TyPointerAlign or Zig.TyPtrConstAlign => "one",
        Zig.TyManyPtr or Zig.TyManyPtrConst or Zig.TyManyPtrAlign or Zig.TyManyPtrConstAlign
            or Zig.TySentPtr or Zig.TySentPtrConst or Zig.TySentPtrExpr or Zig.TySentPtrConstExpr
            or Zig.TySentPtrAlign or Zig.TySentPtrConstAlign => "many",
        Zig.TyCPtr or Zig.TyCPtrConst => "c",
        Zig.Ident id => _declaredPtrSize.GetValueOrDefault(Tok(id.Arg0)),
        Zig.BuiltinCall { Arg2: not null } tof when Tok(tof.Arg0) == "@TypeOf" && Flatten(tof.Arg2) is [var v] =>
            v.Content is Zig.Ident vid && _anytypeSeedPtrSize.TryGetValue(Tok(vid.Arg0), out var seeded) ? seeded : PointerSizeOfValue(v),
        _ => null,
    };

    /// <summary>The size class of a pointer VALUE, or null when nothing spelled it: <c>&amp;x</c> is a single-item
    /// pointer (to an array too: <c>*[N]T</c>), a string literal a pointer to its array (<c>*const [N:0]u8</c>), a slice's
    /// <c>.ptr</c> a many-item one; a symbol answers what its declaration recorded, and <c>@as(T, v)</c> what <c>T</c> spells.</summary>
    private string? PointerSizeOfValue(Item e) => e.Content switch
    {
        Zig.Grouped g => PointerSizeOfValue(g.Arg1),
        Zig.PreAddrOf or Zig.StrLit => "one",
        Zig.Ident id => _symbols.Resolve(Tok(id.Arg0)) is { } s ? _valuePtrSize.GetValueOrDefault(s) : null,
        Zig.Field f when Tok(f.Arg2) == "ptr" && ValueTypeForPointerSize(f.Arg0)?.Unqualified is CType.Slice or CType.Pointer { Pointee.Unqualified: CType.Slice } => "many",
        Zig.BuiltinCall { Arg2: not null } bc when Tok(bc.Arg0) == "@as" && Flatten(bc.Arg2) is [var asType, _] => PointerSizeOfTypeArg(asType),
        _ => null,
    };

    /// <summary>The type of a VALUE expression, for <see cref="PointerSizeOfValue"/>'s <c>.ptr</c> case: a symbol's declared
    /// type, else the expression lowered into a throwaway hoist (a question about its type; the use site lowers it itself).</summary>
    private CType? ValueTypeForPointerSize(Item e)
    {
        if (e.Content is Zig.Ident id && _symbols.Resolve(Tok(id.Arg0)) is { } sym) { return sym.Type; }
        using var hoist = EnterThrowawayHoist();
        return LowerExpr(e).Type;
    }

    /// <summary>Record a pointer-valued symbol's size class, when one is known (see <see cref="_valuePtrSize"/>).</summary>
    private void RecordValuePtrSize(Symbol sym, string? size)
    {
        if (size is { } s) { _valuePtrSize[sym] = s; }
    }

    /// <summary>The slice type <c>[:s]T</c> over <paramref name="element"/>, its sentinel spelled by <paramref name="sentinelExpr"/>.</summary>
    private CType.Slice SentinelSlice(CType element, Item sentinelExpr)
        => new(element) { Sentinel = new(SpelledSentinel(sentinelExpr).Value) };

    /// <summary>A slice cut with an explicit sentinel (<c>buf[0..n :0]</c>) as the <c>[:s]T</c> it is.</summary>
    private CExpr Terminated(CExpr slice, Item sentinelExpr) => slice.Type.Unqualified is CType.Slice type
        ? slice with { Type = type with { Sentinel = new(SpelledSentinel(sentinelExpr).Value) } }
        : slice;

    /// <summary>The type of a value that is one of several (an <c>if</c>'s or a <c>switch</c>'s arms, <c>orelse</c>,
    /// <c>catch</c>, the <c>break</c>s of a block): the <paramref name="running"/> one, less a slice's or an array's sentinel
    /// that <paramref name="next"/> does not have, since zig's peer type of <c>[:0]T</c> and <c>[]T</c> is <c>[]T</c>, and const
    /// when either slice is, since that of <c>[]T</c> and <c>[]const T</c> is <c>[]const T</c>.</summary>
    private static CType PeerSentinel(CType running, CType? next) => (running.Unqualified, next?.Unqualified) switch
    {
        (CType.Slice s, CType.Slice other) => PeerSlice(s, other) is var met && ReferenceEquals(met, s) ? running : met,
        (CType.Array { Sentinel: { } mine } a, CType.Array other) when other.Sentinel != mine => (a with { Sentinel = null }).WithQuals(running.Quals),
        (CType.Optional o, CType.Optional other) => PeerSentinel(o.Inner, other.Inner) is var inner && ReferenceEquals(inner, o.Inner) ? running : o with { Inner = inner },
        (CType.Optional o, CType.Slice) => PeerSentinel(o.Inner, next) is var inner && ReferenceEquals(inner, o.Inner) ? running : o with { Inner = inner },
        _ => running,
    };

    /// <summary>The slice half of <see cref="PeerSentinel"/>: <paramref name="running"/> itself when
    /// <paramref name="next"/> takes nothing from it.</summary>
    private static CType.Slice PeerSlice(CType.Slice running, CType.Slice next)
    {
        var met = running;
        if (met.Sentinel is { } mine && next.Sentinel != mine) { met = met with { Sentinel = null }; }
        if (next.Element.IsConst && !met.Element.IsConst && met.Element.SameLayout(next.Element))
        {
            met = met with { Element = met.Element.WithQuals(TypeQual.Const) };
        }
        return met;
    }

    /// <summary>The type two values share when nothing but a slice's sentinel tells theirs apart (the elements of two arrays
    /// joined by <c>++</c>, the payloads one capture stands for), or null when more does.</summary>
    private static CType? CommonType(CType? left, CType? right)
        => left is not null && right is not null && PeerSentinel(left, right) is var peer && PeerSentinel(right, peer).Equals(peer) ? peer : null;

    /// <summary>The whole allocation behind a slice, as real std's <c>mem.absorbSentinel</c> gives it to an allocator: a
    /// <c>[:s]T</c> owns its sentinel too, so it is the <c>[]T</c> one element longer; a plain slice is itself.</summary>
    private static CExpr AbsorbSentinel(CExpr slice) => slice.Type.Unqualified is CType.Slice { Sentinel: not null } type
        ? new Call("ZigAlloc.AbsorbSentinel", new List<CExpr> { slice }) { Type = type with { Sentinel = null } }
        : slice;

    /// <summary>The value in an array's sentinel slot.</summary>
    private static CExpr SentinelLiteral(CType.Array array)
    {
        // The only sentinel of a pointer that is no integer is `null` (`[N:null]?[*:0]const u8`, an argv).
        if (array is { Sentinel.Value: null, Element: var element } && IsNullablePointer(element)) { return new DefaultLit { Type = element }; }
        if (array.Sentinel is not { Value: { } value })
        {
            throw new IrUnsupportedException(
                $"zig `{array.Describe()}`: a `[N:s]T` sentinel array requires a compile-time integer sentinel");
        }
        // An `int` literal, not an element-typed one: it renders bare (`5`), which C#'s constant conversion takes into any
        // element type, where `5u` would not go into a byte.
        return new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture), value) { Type = CType.Int };
    }

    /// <summary>Is the slot of <paramref name="array"/>'s sentinel right in storage that is all zeros? So it is without one.</summary>
    private static bool IsZeroTerminated(CType.Array array) => array.Sentinel is null || SentinelLiteral(array) is not LitInt { Value: not 0 };

    /// <summary>The elements an array literal of type <paramref name="type"/> stores: <paramref name="elems"/>, then the
    /// sentinel of a <c>[N:s]T</c>.</summary>
    private static IReadOnlyList<CExpr> Terminated(CType.Array type, IReadOnlyList<CExpr> elems)
        => type.Sentinel is null ? elems : [.. elems, SentinelLiteral(type)];

    /// <summary>The value <paramref name="value"/> at the array type <paramref name="sink"/>: one with the sentinel
    /// <paramref name="sink"/> has, or no matter which when that has none. An array literal takes the sink's sentinel for its
    /// own. Of any other value it is an error, as in zig, which coerces no <c>[N]T</c> to a <c>[N:s]T</c>.</summary>
    private static CExpr AtArray(CExpr value, CType.Array sink)
    {
        if (value.Type.Unqualified is not CType.Array array || array.Sentinel == sink.Sentinel) { return value; }
        if (value is StackArray literal)
        {
            var own = array.Sentinel is null ? literal.Elems : literal.Elems.Take(literal.Elems.Count - 1).ToList();
            return literal with { Elems = Terminated(sink, own), Type = array with { Sentinel = sink.Sentinel } };
        }
        return sink.Sentinel is null ? value : throw new CompileException($"zig: expected type '{sink.Describe()}', found '{array.Describe()}'");
    }

    /// <summary>A pointer, slice or array type's SENTINEL as its spelling gives it (task #213, <c>@typeInfo(T).pointer.sentinel()</c>).
    /// dotcc erases a pointer's sentinel in the lowered type, so like the size class it rides alongside: <see cref="HasSentinel"/> false for a type spelled without one (<c>[]const u8</c>), true with the
    /// integer <see cref="Value"/> for <c>[:0]T</c> / <c>[:s]T</c> / <c>[N:s]T</c>, and a null value for a sentinel that is
    /// not an integer (<c>[*:null]?*T</c>). A type no spelling describes has no <see cref="ZigSentinel"/> at all.</summary>
    internal sealed record ZigSentinel(bool HasSentinel, long? Value);

    /// <summary>Each type-binding name → the sentinel of the type bound to it, set and cleared alongside
    /// <see cref="_declaredPtrSize"/> (a type alias, a generic's type seed, a comptime <c>field_types</c> capture).</summary>
    private readonly ZigNameFacts<ZigSentinel> _declaredSentinel;

    /// <summary>Set or clear a type-binding name's sentinel (see <see cref="_declaredSentinel"/>).</summary>
    private void SetDeclaredSentinel(string name, ZigSentinel? sentinel)
    {
        if (sentinel is { } s) { _declaredSentinel[name] = s; } else { _declaredSentinel.Remove(name); }
    }

    /// <summary>The sentinel a pointer, slice or array TYPE's AST spells (see <see cref="ZigSentinel"/>), or null when the
    /// spelling does not say: a name bound to a type answers what its binding recorded.</summary>
    private ZigSentinel? SentinelOfTypeArg(Item typeAst) => typeAst.Content switch
    {
        Zig.Grouped g => SentinelOfTypeArg(g.Arg1),
        Zig.TySlice or Zig.TySliceConst or Zig.TySliceAlign or Zig.TySliceConstAlign
            or Zig.TyPointer or Zig.TyPtrConst or Zig.TyPointerAlign or Zig.TyPtrConstAlign
            or Zig.TyManyPtr or Zig.TyManyPtrConst or Zig.TyManyPtrAlign or Zig.TyManyPtrConstAlign
            or Zig.TyCPtr or Zig.TyCPtrConst or Zig.TyArray => new ZigSentinel(false, null),
        Zig.TySentSlice or Zig.TySentSliceConst or Zig.TySentPtr or Zig.TySentPtrConst
            or Zig.TySentPtrAlign or Zig.TySentPtrConstAlign => new ZigSentinel(true, 0),
        Zig.TySentSliceExpr s           => SpelledSentinel(s.Arg2),
        Zig.TySentSliceConstExpr s      => SpelledSentinel(s.Arg2),
        Zig.TySentSliceAlignExpr s      => SpelledSentinel(s.Arg2),
        Zig.TySentSliceConstAlignExpr s => SpelledSentinel(s.Arg2),
        Zig.TySentPtrExpr p             => SpelledSentinel(p.Arg3),
        Zig.TySentPtrConstExpr p        => SpelledSentinel(p.Arg3),
        Zig.TySentArray a               => SpelledSentinel(a.Arg3),
        Zig.Ident id => _declaredSentinel.GetValueOrDefault(Tok(id.Arg0)),
        _ => null,
    };

    /// <summary>A spelled sentinel expression's value: an integer the const evaluator folds, else a sentinel that is not
    /// an integer (<c>null</c> for an optional-pointer element), which a fold of it rejects.</summary>
    private ZigSentinel SpelledSentinel(Item sentinelExpr)
    {
        using (EnterThrowawayHoist())
        {
            try { return new ZigSentinel(true, _ir.ConstEval(LowerExpr(sentinelExpr))); }
            catch (IrUnsupportedException) { return new ZigSentinel(true, null); }
        }
    }
}
