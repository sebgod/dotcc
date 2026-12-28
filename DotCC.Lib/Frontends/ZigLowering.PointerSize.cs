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
        => new(element) { Sentinel = SentinelValue(sentinelExpr, element) ?? new(null) };

    /// <summary>The array type <c>[N:s]T</c>, whose storage holds the sentinel, so its value must be known.</summary>
    private CType.Array SentinelArray(CType element, Item sizeExpr, Item sentinelExpr)
    {
        var size = ConstEvalArraySize(sizeExpr);
        return new(element, size)
        {
            Sentinel = SentinelValue(sentinelExpr, element) ?? throw new IrUnsupportedException(
                $"zig `[{size}:s]T` of {element.Describe()}: the sentinel must be a compile-time number, enum member, bool or `null`"),
        };
    }

    /// <summary>A slice cut with an explicit sentinel (<c>buf[0..n :0]</c>) as the <c>[:s]T</c> it is.</summary>
    private CExpr Terminated(CExpr slice, Item sentinelExpr) => slice.Type.Unqualified is CType.Slice type
        ? slice with { Type = type with { Sentinel = SentinelValue(sentinelExpr, type.Element) ?? new(null) } }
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

    /// <summary>The value in the slot of <paramref name="sentinel"/>, at the array's element type.</summary>
    private static CExpr SentinelLiteral(CType.SliceSentinel sentinel, CType elementType)
    {
        var element = elementType.Unqualified;
        var payload = element is CType.Optional { Inner: var inner } ? inner.Unqualified : element;
        if (sentinel.Fraction is { } fraction)
        {
            return new LitFloat(fraction.ToString("R", System.Globalization.CultureInfo.InvariantCulture)) { Type = payload };
        }
        // The only other sentinel that is no number is `null` (`[N:null]?[*:0]const u8`, an argv).
        if (sentinel.Value is not { } value) { return new DefaultLit { Type = element }; }
        if (payload == CType.Bool) { return new LitBool(value != 0) { Type = payload }; }
        // An `int` literal, not an element-typed one: it renders bare (`5`), which C#'s constant conversion takes into any
        // number type, where `5u` would not go into a byte.
        var number = new LitInt(value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            value >= long.MinValue && value <= long.MaxValue ? (long)value : null) { Type = CType.Int };
        return payload is CType.Enum || !ReferenceEquals(payload, element) ? new Cast(payload, number) { Type = payload } : number;
    }

    /// <summary>Is the slot of <paramref name="array"/>'s sentinel right in storage that is all zeros? So it is without one.
    /// The zero of an optional is <c>null</c>, not a zero payload.</summary>
    private static bool IsZeroTerminated(CType.Array array) => array.Sentinel switch
    {
        null => true,
        { Value: { } value } => value == 0 && array.Element.Unqualified is not CType.Optional,
        var sentinel => sentinel.Fraction is null,
    };

    /// <summary>The elements an array literal of type <paramref name="type"/> stores: <paramref name="elems"/>, then the
    /// sentinel of a <c>[N:s]T</c>.</summary>
    private static IReadOnlyList<CExpr> Terminated(CType.Array type, IReadOnlyList<CExpr> elems)
        => type.Sentinel is not { } sentinel ? elems : [.. elems, SentinelLiteral(sentinel, type.Element)];

    /// <summary>The most elements an array of zeros is written out with.</summary>
    private const int MaxZeroElements = 4096;

    /// <summary>What an array of zeros stores: a zero for each innermost element, and each sentinel in its slot, which only the
    /// rows of a multi-dimensional array may have.</summary>
    private List<CExpr> ZeroElements(CType.Array array)
    {
        var count = array.Count ?? throw new IrUnsupportedException($"zig `{array.Describe()}`: an array of zeros needs a comptime-known length");
        return array.Element.Unqualified is CType.Array row
            ? Enumerable.Repeat(ZeroElements(row), count).SelectMany(cells => cells).ToList()
            : [.. Terminated(array, Enumerable.Repeat(ZeroOf(array.Element), count).ToList())];
    }

    /// <summary>The all-zero value of <paramref name="type"/>: C#'s <c>default</c>, except that a struct's arrays keep their
    /// sentinels.</summary>
    private CExpr ZeroOf(CType type)
    {
        if (type.Unqualified is not CType.Named named || _ir.StructIsUnion.GetValueOrDefault(named.Name) || _ir.StructFieldsOf(named.Name) is not { } fields)
        {
            return new DefaultLit { Type = type };
        }
        var members = new List<FieldInit>();
        foreach (var field in fields)
        {
            if (field.Type.Unqualified is CType.Array array && !IsZeroStorage(array))
            {
                members.Add(new FieldInit(field.Name, field.Type, new ArrayValue(array.FlatElement, ZeroElements(array)) { Type = field.Type }));
            }
            else if (ZeroOf(field.Type) is StructInit part) { members.Add(new FieldInit(field.Name, field.Type, part)); }
        }
        return members.Count == 0 ? new DefaultLit { Type = type } : new StructInit(members) { Type = named };
    }

    /// <summary>Is storage that is all zeros an <paramref name="array"/> of zeros, the sentinels in it included?</summary>
    private bool IsZeroStorage(CType.Array array) => array.Element.Unqualified is CType.Array row
        ? IsZeroStorage(row)
        : IsZeroTerminated(array) && ZeroOf(array.Element) is DefaultLit;

    /// <summary>The sentinel of <c>a ++ b</c>, given each array's own: the one both have, or the one that only one of them has.</summary>
    private static CType.SliceSentinel? JoinedSentinel(CType.SliceSentinel? a, CType.SliceSentinel? b)
        => a is null ? b : b is null || a == b ? a : null;

    /// <summary>The value <paramref name="value"/> at the array type <paramref name="sink"/>: one with the sentinel
    /// <paramref name="sink"/> has, or no matter which when that has none. An array literal takes the sink's sentinel for its
    /// own. Of any other value it is an error, as in zig, which coerces no <c>[N]T</c> to a <c>[N:s]T</c>.</summary>
    private CExpr AtArray(CExpr value, CType.Array sink)
    {
        // The recorded literal of a `const a = "abc".*;` stands for the array.
        if (_stringArrayConstants.Contains(value) && StringArrayType(value) is { } text) { value = new Unary(UnOp.Deref, value) { Type = text, IsLValue = true }; }
        if (value.Type.Unqualified is CType.Tuple tuple) { return ArrayOfTuple(value, tuple, sink); }
        // `buf[0..4].*` lowers as the slice, and the array starts where that points. (What a string literal is stored in has the
        // type of an array too, but is a pointer, and takes no slice.)
        if (value.Type.Unqualified is CType.Slice && !IsStringPlace(sink)) { return value is SliceNew { Ptr: var start } ? start with { Type = sink } : new Member(value, "Ptr", false) { Type = sink }; }
        if (value.Type.Unqualified is not CType.Array array || array.Sentinel == sink.Sentinel) { return value; }
        if (value is StackArray literal)
        {
            var own = array.Sentinel is null ? literal.Elems : literal.Elems.Take(literal.Elems.Count - 1).ToList();
            return literal with { Elems = Terminated(sink, own), Type = array with { Sentinel = sink.Sentinel } };
        }
        return sink.Sentinel is null ? value : throw new CompileException($"zig: expected type '{sink.Describe()}', found '{array.Describe()}'");
    }

    /// <summary>A tuple as the array of type <paramref name="sink"/> that zig converts it into, element by element.</summary>
    private CExpr ArrayOfTuple(CExpr value, CType.Tuple tuple, CType.Array sink)
    {
        IEnumerable<CExpr> elements = Unparen(value) is TupleNew literal ? literal.Elements
            : IsPureReread(value) ? tuple.Elements.Select((element, i) => new TupleIndex(value, i, element) { Type = element })
            : throw new IrUnsupportedException("zig: a tuple that a call returns, at the place of an array, is not converted yet; bind it to a `const` first");
        return new StackArray(sink.FlatElement, Terminated(sink, elements.Select(element => AtPeerType(element, sink.Element)).ToList())) { Type = sink };
    }

    /// <summary>A pointer, slice or array type's SENTINEL as its spelling gives it (task #213, <c>@typeInfo(T).pointer.sentinel()</c>).
    /// dotcc erases a pointer's sentinel in the lowered type, so like the size class it rides alongside: <see cref="End"/> is null
    /// for a type spelled without one (<c>[]const u8</c>), and the sentinel of <c>[:0]T</c> / <c>[:s]T</c> / <c>[N:s]T</c>.
    /// A type no spelling describes has no <see cref="ZigSentinel"/> at all.</summary>
    internal sealed record ZigSentinel(CType.SliceSentinel? End);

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
            or Zig.TyCPtr or Zig.TyCPtrConst or Zig.TyArray => new ZigSentinel(null),
        Zig.TySentSlice or Zig.TySentSliceConst or Zig.TySentPtr or Zig.TySentPtrConst
            or Zig.TySentPtrAlign or Zig.TySentPtrConstAlign => new ZigSentinel(new CType.SliceSentinel(0)),
        Zig.TySentSliceExpr s           => SpelledSentinel(s.Arg2, s.Arg4),
        Zig.TySentSliceConstExpr s      => SpelledSentinel(s.Arg2, s.Arg5),
        Zig.TySentSliceAlignExpr s      => SpelledSentinel(s.Arg2, s.Arg5),
        Zig.TySentSliceConstAlignExpr s => SpelledSentinel(s.Arg2, s.Arg6),
        Zig.TySentPtrExpr p             => SpelledSentinel(p.Arg3, p.Arg5),
        Zig.TySentPtrConstExpr p        => SpelledSentinel(p.Arg3, p.Arg6),
        Zig.TySentArray a               => SpelledSentinel(a.Arg3, a.Arg5),
        Zig.Ident id => _declaredSentinel.GetValueOrDefault(Tok(id.Arg0)),
        _ => null,
    };

    /// <summary>The sentinel <paramref name="sentinelExpr"/> of a type whose element type is spelled <paramref name="elementItem"/>.
    /// Only an enum literal needs that type to have a value, and a struct's field may name one that is not ready yet, so no
    /// other sentinel lowers it. One dotcc does not evaluate counts as not a number.</summary>
    private ZigSentinel SpelledSentinel(Item sentinelExpr, Item elementItem)
    {
        CType? element = null;
        if (sentinelExpr.Content is Zig.EnumLit)
        {
            try { element = LowerDataType(elementItem); }
            catch (IrUnsupportedException) { return new ZigSentinel(new CType.SliceSentinel(null)); }
        }
        return new ZigSentinel(SentinelValue(sentinelExpr, element) ?? new(null));
    }

    /// <summary>The value of a sentinel that names a constant of the file (<c>[2:stop]Color</c>): that of its initializer. A field
    /// and a signature are lowered before the constants are declared, and a declared enum constant does not fold. Null for any other.</summary>
    private CType.SliceSentinel? NamedSentinelValue(Item sentinelExpr, CType? element)
    {
        if (sentinelExpr.Content is Zig.Ident { Arg0: var nameTok } && Tok(nameTok) is var name && _symbols.Resolve(name) is null or { IsGlobal: true }
            && _topLevelConstRhs.TryGetValue(name, out var initializer) && _foldingTopLevelConsts.Add(name))
        {
            try { return SentinelValue(initializer, element); }
            finally { _foldingTopLevelConsts.Remove(name); }
        }
        return null;
    }

    /// <summary>The value of the sentinel <paramref name="sentinelExpr"/>, which zig evaluates at compile time and at the type
    /// of the elements, <paramref name="element"/> (<c>[2:.none]Color</c>), or null for one that dotcc does not evaluate.</summary>
    private CType.SliceSentinel? SentinelValue(Item sentinelExpr, CType? element)
    {
        CExpr value;
        using (EnterThrowawayHoist())
        using (EnterComptime())
        {
            try { value = LowerExprSink(sentinelExpr, element?.Unqualified); }
            catch (IrUnsupportedException) { return NamedSentinelValue(sentinelExpr, element); }
        }
        if (value is NullPtr or DefaultLit) { return new(null); }
        return _ir.EvalComptimeValue(value) switch
        {
            IrModule.CtInt whole => new(whole.Value),
            IrModule.CtBool flag => new(flag.Value ? 1 : 0),
            // `1.0` and `1` are one sentinel of an f32.
            IrModule.CtFloat real when double.IsInteger(real.Value) && System.Math.Abs(real.Value) < long.MaxValue => new((long)real.Value),
            IrModule.CtFloat real when double.IsFinite(real.Value) => new(null) { Fraction = real.Value },
            IrModule.CtNull => new(null),
            _ => NamedSentinelValue(sentinelExpr, element),
        };
    }
}
