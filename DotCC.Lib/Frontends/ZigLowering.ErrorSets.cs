#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Error literals and error sets: <c>error.Name</c>, a set-qualified <c>E.Name</c>, and the checks that a
/// returned error belongs to the function's declared set. One concern of the <see cref="ZigLowering"/>
/// binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>True when an item is an <c>error.Foo</c> literal, yielding the error name.</summary>
    private static bool IsErrorLit(Item it, out string name)
    {
        if (it.Content is Zig.ErrorLit e) { name = Tok(e.Arg2); return true; }
        name = "";
        return false;
    }
    /// <summary>True when an item is a set-qualified error reference <c>E.member</c> — a <see cref="Zig.Field"/> whose base
    /// names an error set (<c>E</c>, <c>S.E</c>, <c>util.E</c>) — yielding the set, its spelling and the member name. It is the
    /// same flat code as the bare <c>error.member</c> (real zig: the same global error value). Recognized
    /// wherever <see cref="IsErrorLit"/> is — the value path and the <see cref="LowerReturn"/> error
    /// return.</summary>
    private bool TryErrorSetMember(Item it, out CType.ErrorMembers set, out string spelled, out string name)
    {
        set = CType.ErrorMembers.Unknown;
        spelled = name = "";
        if (it.Content is not Zig.Field f || DottedSpelling(f.Arg0) is not { } path) { return false; }
        // A value that shadows the name is not a set.
        if (f.Arg0.Content is Zig.Ident id && !_errorSets.ContainsKey(Tok(id.Arg0)) && _symbols.Resolve(Tok(id.Arg0)) is not null) { return false; }
        if (ResolveErrorSet(f.Arg0, _currentContainer, new HashSet<Item>(ReferenceEqualityComparer.Instance)) is not { } members) { return false; }
        (set, spelled, name) = (members, path, Tok(f.Arg2));
        return true;
    }

    /// <summary>The source text of a name or a dotted path (<c>a.b.c</c>), or null for any other expression.</summary>
    private static string? DottedSpelling(Item item) => item.Content switch
    {
        Zig.Ident id => Tok(id.Arg0),
        Zig.Field f => DottedSpelling(f.Arg0) is { } head ? head + "." + Tok(f.Arg2) : null,
        _ => null,
    };

    /// <summary>Reject a set-qualified <c>E.member</c> whose member is not in set <c>E</c>: an illegal program real zig
    /// rejects. Lenient for <c>anyerror</c> and for a set that is not known.</summary>
    private static void ValidateSetMember(CType.ErrorMembers set, string spelled, string member)
    {
        if (set.Names?.Contains(member, System.StringComparer.Ordinal) == false)
        {
            throw new CompileException($"zig: error '{member}' is not a member of error set '{spelled}' ({ZigSetName(set)})");
        }
    }

    /// <summary>Reject a directly-returned error (<c>return error.X;</c> / <c>return E.X;</c>) that is outside the set of
    /// the function's return type <paramref name="eu"/>, e.g. <c>fn f() error{A}!u8 { return error.B; }</c>. No-op for
    /// <c>anyerror</c> and for a set that is not known, as an inferred <c>!T</c>'s. An error that arrives as a value, through
    /// a call or through <c>try</c> is checked where it does.</summary>
    private static void CheckReturnedErrorInSet(string errName, CType.ErrorUnion eu)
    {
        if (eu.Set.Names?.Contains(errName, System.StringComparer.Ordinal) == false)
        {
            throw new CompileException(Expected(eu, ZigSetName(CType.ErrorMembers.Of([errName]))));
        }
    }

    /// <summary>The type of the error that a union of type <paramref name="eu"/> fails with.</summary>
    private static CType ErrorOf(CType.ErrorUnion eu) => new CType.ErrorSetType { Set = eu.Set };

    /// <summary>zig's name of an error set: its members, or <c>anyerror</c> for <c>anyerror</c> and for one that is not
    /// known.</summary>
    private static string ZigSetName(CType.ErrorMembers set)
        => set.Names is { } names ? "error{" + string.Join(",", names) + "}" : "anyerror";

    /// <summary>The token of a set in a generic instance's name (<see cref="MangleType"/>), one for each set whatever the
    /// order of its members. It starts with how many members there are, so that what follows it (the payload of an error
    /// union) is not read as one: <c>error{A,p}!u8</c> is not <c>error{A}!*u8</c>. A hash comes next where the members'
    /// names alone do not tell two sets apart.</summary>
    private static string MangleErrorSet(CType.ErrorMembers set)
    {
        if (set.Names is not { } names) { return "anyerror_any"; }
        var ordered = names.OrderBy(n => n, System.StringComparer.Ordinal).ToList();
        var count = "errors" + ordered.Count.ToString(CultureInfo.InvariantCulture);
        var members = string.Concat(ordered.Select(n => "_" + SanitizeIdent(n)));
        if (members.Length > 56) { members = ""; }
        else if (ordered.All(n => n.All(char.IsAsciiLetterOrDigit))) { return count + members; }
        var hash = 2166136261u;
        foreach (var c in string.Join("\n", ordered)) { hash = unchecked((hash ^ c) * 16777619u); }
        return count + "h" + hash.ToString("x8", CultureInfo.InvariantCulture) + members;
    }

    /// <summary>The tokens of the sets inside <paramref name="type"/>, in the order they stand in it; empty when none of them
    /// is known, so that such a type keeps its plain name.</summary>
    private static string MangleErrorSetsIn(CType type)
    {
        var sets = type.ErrorSetsIn().ToList();
        return sets.All(s => s == CType.ErrorMembers.Unknown) ? ""
            : string.Concat(sets.Select(s => "_" + (s == CType.ErrorMembers.Unknown ? "anyerror" : MangleErrorSet(s))));
    }

    // ---- which errors a set holds ---------------------------------------

    /// <summary>The members of the set that the expression <paramref name="set"/> names, at the left of an <c>E!T</c> or as a
    /// type of its own; not known where that cannot be told.</summary>
    private CType.ErrorMembers ErrorSetOf(Item set)
        => ResolveErrorSet(set, _currentContainer, new HashSet<Item>(ReferenceEqualityComparer.Instance)) ?? CType.ErrorMembers.Unknown;

    /// <summary>The members of a declared set, resolved now.</summary>
    private CType.ErrorMembers MembersOf(ErrorSetInfo info)
    {
        var seen = new HashSet<Item>(ReferenceEqualityComparer.Instance) { info.Expr };
        return ResolveErrorSetBody(info.Expr, info.Container, seen) ?? CType.ErrorMembers.Unknown;
    }

    /// <summary>Whether the right side of a <c>const</c> is an error set by its form: <c>error{…}</c>, a <c>||</c>, or the
    /// name of a top-level const that is one. Nothing is resolved, so a later declaration counts.</summary>
    private bool IsErrorSetExpr(Item expr, int hops) => expr.Content switch
    {
        Zig.ErrorSet or Zig.ErrSetMerge => true,
        Zig.Grouped g => IsErrorSetExpr(g.Arg1, hops),
        Zig.Ident id => hops < MaxAliasHops && (_errorSets.ContainsKey(Tok(id.Arg0))
            || _topLevelConstRhs.TryGetValue(Tok(id.Arg0), out var rhs) && IsErrorSetExpr(rhs, hops + 1)),
        _ => false,
    };

    /// <summary>The members of the error set that <paramref name="expr"/> names, written inside
    /// <paramref name="container"/>. Null where it names no set that dotcc can see. A name is resolved on demand, so an
    /// operand may be declared later, and <paramref name="seen"/> holds the expressions being resolved, so that a set that
    /// names itself is not known. Never fails, and in a std module prepares no other module, since a signature that names a
    /// set must do neither.</summary>
    private CType.ErrorMembers? ResolveErrorSet(Item expr, string? container, HashSet<Item> seen)
    {
        if (!seen.Add(expr)) { return CType.ErrorMembers.Unknown; }
        try { return ResolveErrorSetBody(expr, container, seen); }
        finally { seen.Remove(expr); }
    }

    /// <summary><see cref="ResolveErrorSet"/> of an expression that is already marked as being resolved.</summary>
    private CType.ErrorMembers? ResolveErrorSetBody(Item expr, string? container, HashSet<Item> seen)
    {
        switch (expr.Content)
        {
            case Zig.Grouped g:
                return ResolveErrorSet(g.Arg1, container, seen);
            case Zig.ErrorSet es:
                return CType.ErrorMembers.Of(WalkErrSetMembers(es.Arg2));
            case Zig.ErrSetMerge merge:
                return (ResolveErrorSet(merge.Arg0, container, seen) ?? CType.ErrorMembers.Unknown)
                    .Union(ResolveErrorSet(merge.Arg2, container, seen) ?? CType.ErrorMembers.Unknown);
            case Zig.Ident id:
                return ResolveNamedErrorSet(Tok(id.Arg0), container, seen);
            case Zig.Field f:
                // A std path is the std resolvers' alone: a set there is not looked into.
                if (TryResolveStdPath(expr, out _)) { return null; }
                if (ModuleNamedBy(f.Arg0) is { Lowering: { } module }) { return module.ResolveNamedErrorSet(Tok(f.Arg2), null, seen); }
                if (ContainerNamedBy(f.Arg0, container) is { } owner)
                {
                    var lowering = _moduleGraph?.OwnerOfContainer(owner) ?? this;
                    return lowering._containerConsts.TryGetValue(owner, out var consts) && consts.TryGetValue(Tok(f.Arg2), out var entry)
                        ? lowering.ResolveErrorSet(entry.rhs, owner, seen)
                        : null;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>The set a plain name stands for: <c>anyerror</c>, a const of a container around it, a declared set, a type
    /// alias of one, or a top-level const that is not yet bound or that reaches into another module.</summary>
    private CType.ErrorMembers? ResolveNamedErrorSet(string name, string? container, HashSet<Item> seen)
    {
        if (name == "anyerror") { return CType.ErrorMembers.Any; }
        for (var c = container; c is not null; c = _containerParents.GetValueOrDefault(c))
        {
            if (_containerConsts.TryGetValue(c, out var consts) && consts.TryGetValue(name, out var entry))
            {
                return ResolveErrorSet(entry.rhs, c, seen);
            }
        }
        if (_errorSets.TryGetValue(name, out var info)) { return ResolveErrorSet(info.Expr, info.Container, seen); }
        // A generic's type parameter, or a body's own alias: the type says what it is, and nothing else is asked.
        var alias = _typeAliases.TryGetValue(name, out var aliased) ? aliased.Unqualified as CType.ErrorSetType : null;
        if (aliased is not null && (_typeAliases.IsLocal(name) || alias is not null && alias.Set != CType.ErrorMembers.Unknown))
        {
            return alias?.Set;
        }
        return _topLevelConstRhs.TryGetValue(name, out var rhs) ? ResolveErrorSet(rhs, null, seen) : alias?.Set;
    }

    /// <summary>The module <paramref name="expr"/> names, for a set that another file declares; null where it names none.
    /// A std module asks only for modules that are loaded already.</summary>
    private ZigModule? ModuleNamedBy(Item expr)
    {
        if (IsStdLibModule)
        {
            return expr.Content is Zig.Ident id && _importSpecs.TryGetValue(Tok(id.Arg0), out var spec)
                ? _importModules.GetValueOrDefault(spec)
                : null;
        }
        // What cannot be loaded is reported where it is used, not where a signature names a set of it.
        try { return ResolveModulePath(expr); }
        catch (System.Exception e) when (e is IrUnsupportedException or CompileException) { return null; }
    }

    /// <summary>Whether this unit is a file of the zig std library.</summary>
    private bool IsStdLibModule =>
        _module?.Path is { } path && _moduleGraph?.StdRootPath is { } stdRoot
        && System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(stdRoot)) is { } stdDir
        && System.IO.Path.GetFullPath(path).StartsWith(stdDir + System.IO.Path.DirectorySeparatorChar, System.StringComparison.OrdinalIgnoreCase);

    /// <summary>The registered container that <paramref name="expr"/> names from inside <paramref name="container"/>, by the
    /// names that are registered already; null for anything else.</summary>
    private string? ContainerNamedBy(Item expr, string? container)
    {
        CType? type = null;
        switch (expr.Content)
        {
            case Zig.Ident id:
                var name = Tok(id.Arg0);
                for (var c = container; c is not null && type is null; c = _containerParents.GetValueOrDefault(c))
                {
                    if (_selfAliases.TryGetValue(c, out var aliases) && aliases.TryGetValue(name, out var self)) { type = self; }
                    else if (_nestedContainerTypes.TryGetValue(c, out var nested) && nested.TryGetValue(name, out var inner)) { type = inner; }
                }
                if (type is null) { _containerTypes.TryGetValue(name, out type); }
                break;
            case Zig.Field f:
                if (ContainerNamedBy(f.Arg0, container) is { } parent)
                {
                    var owner = _moduleGraph?.OwnerOfContainer(parent) ?? this;
                    if (owner._nestedContainerTypes.TryGetValue(parent, out var members)) { members.TryGetValue(Tok(f.Arg2), out type); }
                }
                else if (ModuleNamedBy(f.Arg0) is { Lowering: { } module })
                {
                    module._containerTypes.TryGetValue(Tok(f.Arg2), out type);
                }
                break;
        }
        return type?.Unqualified switch
        {
            CType.Named n => n.Name,
            CType.Enum e => e.Name,
            _ => null,
        };
    }

    /// <summary>Lower a bare <c>error.Foo</c> value to its stable code in the flat global error set, typed as an error
    /// set that holds <c>Foo</c> alone, or as <paramref name="set"/> for an <c>E.Foo</c> (rendered <c>ushort</c>). The code
    /// IS the value, so error-value equality compares codes (<c>e == error.Foo</c> → <c>e == &lt;code&gt;</c>).</summary>
    private CExpr LowerErrorLit(string name, CType.ErrorMembers? set = null)
    {
        var code = ErrorCode(name);
        return new LitInt(code.ToString(CultureInfo.InvariantCulture), code)
        {
            Type = new CType.ErrorSetType { Set = set ?? CType.ErrorMembers.Of([name]) },
        };
    }

    /// <summary>The error union a place of type <paramref name="sink"/> takes a value into: the sink itself, or the one an
    /// optional wraps (<c>?E!u8</c>); null for any other place.</summary>
    private static CType.ErrorUnion? ErrorUnionSink(CType? sink) => sink?.Unqualified switch
    {
        CType.ErrorUnion eu => eu,
        CType.Optional { Inner.Unqualified: CType.ErrorUnion inner } => inner,
        _ => null,
    };

    /// <summary>The type of a place that takes an error union (<see cref="ErrorUnionSink"/>), with the optional around it when
    /// there is one; null for any other place.</summary>
    private static CType? UnionPlace(CType? sink) => ErrorUnionSink(sink) is null ? null : sink;

    /// <summary>A lowered value at a place that takes an error union (<see cref="UnionPlace"/>). At an <c>E!T</c> it is
    /// <see cref="CoerceToErrorUnion"/>. At a <c>?E!T</c> the optional is a layer of its own: <c>null</c> is none, a value that
    /// is such an optional already passes, and anything else, a <c>?T</c> included, is the union inside it. Every value is of
    /// the place's own type then, so the arms of one expression agree.</summary>
    private CExpr CoerceToUnionPlace(CExpr value, CType place, Item? source = null)
    {
        if (place.Unqualified is not CType.Optional { Inner.Unqualified: CType.ErrorUnion eu })
        {
            return place.Unqualified is CType.ErrorUnion plain ? CoerceToErrorUnion(value, plain, source)
                : throw new IrUnsupportedException($"internal: {place.Describe()} takes no error union");
        }
        if (IsUnreachableCallExpr(value)) { return value; }
        if (Unparen(value) is NullPtr) { return new DefaultLit { Type = place }; }
        if (value.Type.Unqualified is CType.Optional { Inner.Unqualified: CType.ErrorUnion own })
        {
            return own.Set.GoesInto(eu.Set) && SamePayload(own, eu) ? value : throw Mismatch(place, value.Type);
        }
        return new Cast(place, CoerceToErrorUnion(value, eu, source)) { Type = place };
    }

    /// <summary>zig's error for a value of one type where another is expected.</summary>
    private static CompileException Mismatch(CType expected, CType found) => new(Expected(expected, ZigName(found)));

    /// <summary>THE coercion of a lowered value into a place of the error-union type <paramref name="eu"/> (GH #433). An
    /// error value becomes the failure (<see cref="ErrUnionErr"/>, unless the payload is itself an error set), an error
    /// union of the same payload or an <c>unreachable</c> stays as it is (<see cref="PassUnion"/>), and anything else is
    /// brought to the payload type and wrapped in an <see cref="ErrUnionOk"/>. An <c>if</c> or <c>switch</c> whose arms mix these is coerced arm by arm.
    /// <paramref name="source"/> is the expression the value was lowered from, when there is one.</summary>
    private CExpr CoerceToErrorUnion(CExpr value, CType.ErrorUnion eu, Item? source = null)
    {
        if (IsUnreachableCallExpr(value)) { return value; }
        if (UnifyErrUnionArms(value, eu) is { } unified) { return unified; }
        if (value.Type?.Unqualified is CType.ErrorUnion) { return PassUnion(value, eu); }
        if (VoidCallSuccess(value, eu) is { } ran) { return ran; }
        if (value.Type?.Unqualified is CType.ErrorSetType && eu.Payload.Unqualified is not CType.ErrorSetType)
        {
            RejectOtherErrors(value, eu);
            return new ErrUnionErr(value) { Type = eu };
        }
        RejectOtherType(value, eu, source);
        return new ErrUnionOk(CoerceValueAtSink(value, eu.Payload, source)) { Type = eu };
    }

    /// <summary>Refuse, as zig does, an error or an error union that can fail with an error that the set of
    /// <paramref name="eu"/> does not hold.</summary>
    private static void RejectOtherErrors(CExpr value, CType.ErrorUnion eu)
    {
        var set = value.Type.Unqualified switch { CType.ErrorSetType e => e.Set, CType.ErrorUnion u => u.Set, _ => null };
        if (set?.GoesInto(eu.Set) == false) { throw Mismatch(eu, value.Type); }
    }

    /// <summary>An error union at a place of the error-union type <paramref name="eu"/>: itself, when the payloads agree. zig
    /// converts nothing inside a union, but lets what a slice leads to become constant (an <c>![]u8</c> at an
    /// <c>![]const u8</c>), for which C# has another type. Any other payload is refused.</summary>
    private static CExpr PassUnion(CExpr value, CType.ErrorUnion eu)
    {
        RejectOtherErrors(value, eu);
        if (value.Type.Unqualified is not CType.ErrorUnion { Payload: var payload } || SamePayload(payload, eu.Payload)) { return value; }
        if (!SameInMemory(payload, eu.Payload, writable: false)) { throw Mismatch(eu, value.Type); }
        return payload.Unqualified is CType.Slice
            ? new Call("ErrUnion.Const", new List<CExpr> { value }) { Type = eu }
            : throw new IrUnsupportedException($"zig: a '{ZigName(value.Type)}' at the place of a '{ZigName(eu)}' is not supported yet; unwrap it with `try` or `catch` first");
    }

    /// <summary>Whether two error-union payloads are one type: equal, but for what the emitted type does not carry (a
    /// sentinel, a pointer's pointee, an integer's spelling). An integer's width counts, though a <c>u25</c> and a <c>u32</c>
    /// are emitted alike.</summary>
    private static bool SamePayload(CType a, CType b) => a.SameLayout(b) || (a.Unqualified, b.Unqualified) switch
    {
        (CType.Pointer or CType.Func, CType.Pointer or CType.Func) => true,
        (CType.Prim x, CType.Prim y) => x.Name != "_Bool" && y.Name != "_Bool" && x.Bits == y.Bits && x.Integer == y.Integer && x.Signed == y.Signed,
        (CType.Slice x, CType.Slice y) => x.Element.IsConst == y.Element.IsConst && SamePayload(x.Element, y.Element),
        (CType.Optional x, CType.Optional y) => SamePayload(x.Inner, y.Inner),
        (CType.ErrorUnion x, CType.ErrorUnion y) => SamePayload(x.Payload, y.Payload),
        (CType.Array x, CType.Array y) => x.Slots == y.Slots && SamePayload(x.Element, y.Element),
        (CType.ZigList x, CType.ZigList y) => SamePayload(x.Element, y.Element),
        (CType.Tuple x, CType.Tuple y) => x.Elements.Count == y.Elements.Count
            && x.Elements.Zip(y.Elements).All(pair => SamePayload(pair.First, pair.Second)),
        // `void` as an optional's payload is the runtime's `Unit`.
        _ => IsVoidValueType(a) && IsVoidValueType(b),
    };

    /// <summary>The payload an <c>orelse</c> or <c>catch</c> takes out of its operand, as the success of the place that takes
    /// an error union (<see cref="UnionPlace"/>) the whole expression lands at. The operand's payload may have another type
    /// than the place's (a <c>u8</c> at an <c>E!u32</c>, or at an <c>E!?u8</c>), where zig converts the one into the
    /// other.</summary>
    private CExpr UnwrappedAtUnion(CExpr unwrapped, CType place)
    {
        if (ErrorUnionSink(place) is not { } eu) { throw new IrUnsupportedException($"internal: {place.Describe()} takes no error union"); }
        RejectOtherPayload(unwrapped.Type, eu.Payload);
        return CoerceToUnionPlace(eu.Payload.Unqualified is CType.VoidType && IsVoidValueType(unwrapped.Type)
            ? new ErrUnionOk(null) { Type = eu }
            : unwrapped, place);
    }

    /// <summary>Refuse, as zig does, an operand's payload that does not convert to the type <paramref name="wanted"/> of the
    /// place it lands at, or to the payload of the union there (<see cref="Coerces"/>).</summary>
    private void RejectOtherPayload(CType found, CType wanted)
    {
        if (found.Unqualified is CType.ErrorSetType error && HeldBy(wanted).Unqualified is CType.ErrorSetType taken && !error.Set.GoesInto(taken.Set))
        {
            throw Mismatch(wanted, found);
        }
        if (found.Unqualified is CType.ErrorUnion or CType.ErrorSetType || UnionPlace(found) is not null || IsStringPlace(wanted) || Coerces(found, wanted)) { return; }
        if (!IsNumber(HeldBy(found)) || !IsNumber(HeldBy(wanted))) { throw Mismatch(wanted, found); }
        // A constant takes any number's type, and its value was checked where it was lowered.
        if (IntegerTypeOf(HeldBy(found)) is not { IsComptimeInt: true } && IntegerTypeOf(HeldBy(wanted)) is not { IsComptimeInt: true }) { RejectAtRuntime(Expected(wanted, ZigName(found))); }
    }

    /// <summary>Whether a value of type <paramref name="type"/> is a number, an integer or a float.</summary>
    private static bool IsNumber(CType type) => IntegerTypeOf(type) is not null || FloatPrecision(type) is not null;

    /// <summary>The plain value of an <c>orelse</c> or <c>catch</c> fallback <paramref name="arm"/> that was lowered at the
    /// <paramref name="place"/> that takes an error union (<see cref="UnionPlace"/>), when it is a success of the operand's own
    /// payload type (or <c>unreachable</c>): the whole expression is then the payload, wrapped once. Null when the arm may be
    /// an error or none, or the payloads differ, so that each side has to be brought to the place by itself.</summary>
    private CExpr? PlainFallback(CExpr arm, CType payload, CType place)
    {
        if (IsUnreachableCallExpr(arm)) { return arm; }
        if (place.Unqualified is CType.Optional && arm is Cast { Operand: var inside }) { arm = inside; }
        if (ErrorUnionSink(place) is not { } eu || arm is not ErrUnionOk { Payload: { } plain }) { return null; }
        return SamePayload(payload, eu.Payload)
               || eu.Payload.Unqualified is CType.Optional { Inner: var inner } && SamePayload(payload, inner)
                  && plain is not DefaultLit && !MayBeNull(plain)
            ? plain
            : null;
    }

    /// <summary>A void call that is the success of an <c>E!void</c> place (<c>switch (u) { .a => bump(), … }</c>): the call,
    /// then the success, as one expression, since C# takes no void value. Null for any other value.</summary>
    private static CExpr? VoidCallSuccess(CExpr value, CType.ErrorUnion eu)
        => eu.Payload.Unqualified is CType.VoidType && value.Type?.Unqualified is CType.VoidType && Unparen(value) is Call or IndirectCall
            ? new CommaOp(new List<CExpr> { value, new ErrUnionOk(null) { Type = eu } }) { Type = eu }
            : null;
}
