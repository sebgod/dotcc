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
    /// <summary>True when an item is a set-qualified error reference <c>E.member</c> (Milestone X,
    /// part 2) — a <see cref="Zig.Field"/> whose base names a registered <c>error{…}</c> set —
    /// yielding the member name. dotcc erases set membership, so <c>E.member</c> resolves to the same
    /// flat code as the bare <c>error.member</c> (real zig: the same global error value). Recognized
    /// wherever <see cref="IsErrorLit"/> is — the value path and the <see cref="LowerReturn"/> error
    /// return. Instance (not static like <see cref="IsErrorLit"/>) because it reads <c>_errorSets</c>.</summary>
    private bool TryErrorSetMember(Item it, out string set, out string name)
    {
        if (it.Content is Zig.Field f && f.Arg0.Content is Zig.Ident id && _errorSets.ContainsKey(Tok(id.Arg0)))
        {
            set = Tok(id.Arg0);
            name = Tok(f.Arg2);
            return true;
        }
        set = "";
        name = "";
        return false;
    }
    /// <summary>Reject a set-qualified <c>E.member</c> whose member is not declared in set <c>E</c>
    /// (Milestone X, part 3) — an illegal program real zig rejects, so dotcc does too (a good compiler
    /// rejects illegal programs). Lenient for a merged set, whose members are not collected.</summary>
    private void ValidateSetMember(string set, string member)
    {
        if (_errorSets.TryGetValue(set, out var declared) && declared.Members?.Contains(member) == false)
        {
            throw new CompileException($"zig: error '{member}' is not a member of error set '{set}'");
        }
    }
    /// <summary>Reject a directly-returned error (<c>return error.X;</c> / <c>return E.X;</c>) whose
    /// name is outside the current function's DECLARED error set (Milestone X, part 3) — e.g.
    /// <c>fn f() error{A}!u8 { return error.B; }</c>. No-op when the function is unconstrained (an
    /// inferred <c>!T</c> / <c>anyerror!T</c>, <see cref="_currentFnErrorSet"/> null). V1 checks the
    /// direct-return forms only; an error that flows in through a CALL or <c>try</c> is not yet
    /// set-checked (a documented cut — it would need cross-function set inference).</summary>
    private void CheckReturnedErrorInSet(string errName)
    {
        if (_currentFnErrorSet is { } cs && !cs.members.Contains(errName))
        {
            var which = cs.name is { } n ? $"error set '{n}'" : "the function's declared error set";
            throw new CompileException(
                $"zig: error '{errName}' is not a member of {which} (the function's return-error set)");
        }
    }
    /// <summary>A function's DECLARED error set, for the foreign-error return check (Milestone X,
    /// part 3). Returns false (UNCONSTRAINED — any error is accepted) for an inferred bare <c>!T</c>,
    /// for <c>anyerror!T</c>, or for an unknown set name (real zig infers / widens those); returns true
    /// with the allowed member names for an <c>E!T</c> over a declared set or an inline
    /// <c>error{…}!T</c>.</summary>
    private bool TryDeclaredErrorSet(Item retType, bool errUnion, out string? setName, out HashSet<string> members)
    {
        setName = null;
        members = new HashSet<string>(System.StringComparer.Ordinal);
        if (errUnion) { return false; }                          // bare `!T` — inferred set
        if (retType.Content is not Zig.ErrUnion eu) { return false; }
        switch (eu.Arg0.Content)
        {
            case Zig.Ident id when Tok(id.Arg0) != "anyerror" && _errorSets.GetValueOrDefault(Tok(id.Arg0))?.Members is { } declared:
                setName = Tok(id.Arg0);
                members = declared;
                return true;
            case Zig.ErrorSet inlineSet:   // `error{}!T` (no members: never errors) too
                foreach (var m in WalkErrSetMembers(inlineSet.Arg2)) { members.Add(m); }
                return true;
            default:
                return false;                                    // anyerror / an unknown set name
        }
    }
    /// <summary>Lower a bare <c>error.Foo</c> value to its stable code in the flat global error set,
    /// typed <see cref="CType.ErrorSet"/> (rendered <c>ushort</c>). The code IS the value, so
    /// error-value equality compares codes (<c>e == error.Foo</c> → <c>e == &lt;code&gt;</c>). Shared
    /// by the bare-value lowering (here) and the captured-error binding; <c>return error.Foo;</c>
    /// keeps its dedicated path in
    /// <see cref="LowerReturn"/>, which checks the function's declared set.</summary>
    private CExpr LowerErrorLit(string name)
    {
        var code = ErrorCode(name);
        return new LitInt(code.ToString(CultureInfo.InvariantCulture), code) { Type = CType.ErrorSet };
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
            return SamePayload(own, eu) ? value : throw PayloadMismatch(place, value.Type);
        }
        return new Cast(place, CoerceToErrorUnion(value, eu, source)) { Type = place };
    }

    /// <summary>zig's error for a value of one type where another is expected and neither converts to the other.</summary>
    private static IrUnsupportedException PayloadMismatch(CType expected, CType found)
        => new($"zig: expected type '{expected.Describe()}', found '{found.Describe()}'");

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
            return new ErrUnionErr(value) { Type = eu };
        }
        // No value is a `void`, and `void` is no value: C# would not take either for the other.
        if (value.Type?.Unqualified is CType.VoidType
            ? eu.Payload.Unqualified is not (CType.VoidType or CType.Optional { Inner.Unqualified: CType.VoidType })
            : eu.Payload.Unqualified is CType.VoidType)
        {
            throw PayloadMismatch(eu.Payload, value.Type ?? CType.Void);
        }
        // An optional is no value of a payload that is none, also at a `?E!u8`, whose optional is around the union.
        if (value.Type?.Unqualified is CType.Optional && eu.Payload.Unqualified is not CType.Optional)
        {
            throw PayloadMismatch(eu.Payload, value.Type);
        }
        // A slice deref'd to its array lowers as the slice, whose elements start at its data pointer.
        if (eu.Payload.Unqualified is CType.Array && value.Type?.Unqualified is CType.Slice arraySlice)
        {
            value = new Member(value, "Ptr", false) { Type = new CType.Pointer(arraySlice.Element) };
        }
        return new ErrUnionOk(CoerceValueAtSink(value, eu.Payload, source)) { Type = eu };
    }

    /// <summary>An error union at a place of the error-union type <paramref name="eu"/>: itself, when the payloads agree. zig
    /// does not convert one payload into another inside a union, and C# has no such conversion either, so another payload is
    /// refused here and never emitted.</summary>
    private static CExpr PassUnion(CExpr value, CType.ErrorUnion eu)
        => value.Type.Unqualified is CType.ErrorUnion { Payload: var payload } && !SamePayload(payload, eu.Payload)
            ? throw PayloadMismatch(eu, value.Type)
            : value;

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
        _ => false,
    };

    /// <summary>The payload an <c>orelse</c> or <c>catch</c> takes out of its operand, as the success of the place that takes
    /// an error union (<see cref="UnionPlace"/>) the whole expression lands at. The operand's payload may have another type
    /// than the place's (a <c>u8</c> at an <c>E!u32</c>, or at an <c>E!?u8</c>), where zig converts the one into the
    /// other.</summary>
    private CExpr UnwrappedAtUnion(CExpr unwrapped, CType place)
    {
        if (ErrorUnionSink(place) is not { } eu) { throw new IrUnsupportedException($"internal: {place.Describe()} takes no error union"); }
        RejectOtherPayload(unwrapped.Type, eu.Payload);
        return CoerceToUnionPlace(eu.Payload.Unqualified is CType.VoidType && unwrapped.Type.Unqualified is CType.VoidType
            ? new ErrUnionOk(null) { Type = eu }
            : unwrapped, place);
    }

    /// <summary>Refuse, as zig does, an operand's payload that does not convert to the payload <paramref name="wanted"/> of the
    /// union it lands in: a <c>void</c> for a value, a number for what is none, either of them the other way round, a number
    /// that the wanted type does not hold every value of (<see cref="WidensNumber"/>), a value of a kind that never converts
    /// to the wanted one (<see cref="AreUnrelatedKinds"/>), an optional for what is none, or an optional number for one of
    /// another type, since zig converts nothing inside an optional.</summary>
    private void RejectOtherPayload(CType found, CType wanted)
    {
        if (found.Unqualified is CType.ErrorUnion or CType.ErrorSetType || UnionPlace(found) is not null) { return; }
        var optional = found.Unqualified is CType.Optional;
        if (optional && wanted.Unqualified is not CType.Optional) { throw PayloadMismatch(wanted, found); }
        var from = found.Unqualified is CType.Optional f ? f.Inner : found;
        var to = wanted.Unqualified is CType.Optional w ? w.Inner : wanted;
        if ((from.Unqualified is CType.VoidType) != (to.Unqualified is CType.VoidType)) { throw PayloadMismatch(wanted, found); }
        var (number, place) = (IsNumber(from), IsNumber(to));
        // A constant takes any number's type, and its value was checked where it was lowered.
        if (!number && !place && AreUnrelatedKinds(from, to)) { throw PayloadMismatch(wanted, found); }
        if (!number && !place || IntegerTypeOf(from) is { IsComptimeInt: true } || to.Unqualified is CType.Prim { Name: "char" }) { return; }
        if (!number || !place || IntegerTypeOf(from) is null && IntegerTypeOf(to) is not null) { throw PayloadMismatch(wanted, found); }
        if (IntegerTypeOf(to) is not { IsComptimeInt: true } && (optional ? !SamePayload(from, to) : !WidensNumber(from, to)))
        {
            var mark = optional ? "?" : "";
            RejectAtRuntime($"zig: expected type '{mark}{NumberName(to)}', found '{mark}{NumberName(from)}'");
        }
    }

    /// <summary>Whether the types are of two kinds that zig never converts between, such as a <c>bool</c> and a pointer. A
    /// pointer to an array becomes a slice, a slice with known bounds is such a pointer in zig, and a tagged union and its
    /// tag convert both ways. A type of any other kind (an array, a tuple, a vector) is not judged here.</summary>
    private bool AreUnrelatedKinds(CType from, CType to)
    {
        static string? KindOf(CType type) => type.Unqualified switch
        {
            CType.Prim { Name: "_Bool" } => "bool",
            CType.Enum => "enum",
            CType.Named { Name: not "Unit" } => "container",
            CType.Pointer or CType.Func => "pointer",
            CType.Slice => "slice",
            _ => null,
        };
        bool IsUnion(CType type) => type.Unqualified is CType.Named { Name: var name } && _unions.ContainsKey(name);
        return (KindOf(from), KindOf(to)) switch
        {
            (null, _) or (_, null) or ("pointer", "slice") => false,
            ("slice", "pointer") => to.Unqualified is not CType.Pointer { Pointee.Unqualified: CType.Array },
            ("container", "enum") => !IsUnion(from),
            ("enum", "container") => !IsUnion(to),
            var (a, b) => a != b,
        };
    }

    /// <summary>Whether a value of type <paramref name="type"/> is a number, an integer or a float.</summary>
    private static bool IsNumber(CType type) => IntegerTypeOf(type) is not null || FloatPrecision(type) is not null;

    /// <summary>zig's name of a number's type.</summary>
    private static string NumberName(CType type) => type.Unqualified is CType.Float128Type ? "f128" : MangleType(IntegerTypeOf(type) ?? type);

    /// <summary>The plain value of an <c>orelse</c> or <c>catch</c> fallback <paramref name="arm"/> that was lowered at the
    /// <paramref name="place"/> that takes an error union (<see cref="UnionPlace"/>), when it is a success of the operand's own
    /// payload type (or <c>unreachable</c>): the whole expression is then the payload, wrapped once. Null when the arm may be
    /// an error or none, or the payloads differ, so that each side has to be brought to the place by itself.</summary>
    private static CExpr? PlainFallback(CExpr arm, CType payload, CType place)
    {
        if (IsUnreachableCallExpr(arm)) { return arm; }
        if (place.Unqualified is CType.Optional && arm is Cast { Operand: var inside }) { arm = inside; }
        if (ErrorUnionSink(place) is not { } eu || arm is not ErrUnionOk { Payload: { } plain }) { return null; }
        return SamePayload(payload, eu.Payload)
               || eu.Payload.Unqualified is CType.Optional { Inner: var inner } && SamePayload(payload, inner)
                  && plain is not DefaultLit && !IsOptionalFallback(plain)
            ? plain
            : null;
    }

    /// <summary>A void call that is the success of an <c>E!void</c> place (<c>switch (u) { .a => bump(), … }</c>): the call,
    /// then the success, as one expression, since C# takes no void value. Null for any other value.</summary>
    private static CExpr? VoidCallSuccess(CExpr value, CType.ErrorUnion eu)
        => eu.Payload.Unqualified is CType.VoidType && value.Type?.Unqualified is CType.VoidType && Unparen(value) is Call or IndirectCall
            ? new CommaOp(new List<CExpr> { value, new ErrUnionOk(null) { Type = eu } }) { Type = eu }
            : null;

    /// <summary>Whether <paramref name="value"/> spells an error value on some path: an <c>error.X</c> or <c>E.X</c>, a name
    /// of an error-set type (<paramref name="capture"/> names a <c>catch |e|</c> error not declared yet), or an <c>if</c>
    /// or <c>switch</c> with such a value in an arm (a labeled block's <c>break</c>s are seen as they are lowered). It tells a <c>catch</c> or <c>orelse</c> fallback that
    /// makes its whole expression an error union, before it is lowered.</summary>
    private bool YieldsError(Item value, string? capture) => value.Content switch
    {
        Zig.ErrorLit => true,
        Zig.Field => TryErrorSetMember(value, out _, out _),
        Zig.Ident id => Tok(id.Arg0) is var name && name != "_"
                        && (name == capture || _symbols.Resolve(name)?.Type.Unqualified is CType.ErrorSetType),
        Zig.Grouped g => YieldsError(g.Arg1, capture),
        Zig.PreComptime pc => YieldsError(pc.Arg1, capture),
        Zig.IfElseExpr { Arg4: null, Arg7: null } ie => YieldsError(ie.Arg5, capture) || YieldsError(ie.Arg8, capture),
        Zig.SwitchExpr s => ProngsYieldError(s, capture),
        _ => false,
    };

    /// <summary><see cref="YieldsError"/> for the value prongs of a switch; a prong that captures an error subject binds an
    /// error.</summary>
    private bool ProngsYieldError(Zig.SwitchExpr s, string? capture)
    {
        var errorSubject = YieldsError(s.Arg2, capture);
        return Flatten(s.Arg5).Any(p => DecomposeProng(p) is { Expr: { } v } view
            && YieldsError(v, errorSubject && view.CaptureName is { } bound ? bound : capture));
    }
}
