#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Whether two values are the same, as zig's <c>std.testing</c> has it (and its <c>std.meta.eql</c>): numbers, pointers
/// and anything else that is one value by <c>==</c>, a slice by where it starts and how long it is, and what has parts by each of
/// them. One concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Whether <paramref name="l"/> and <paramref name="r"/> are the same at the type that they meet at, which is
    /// <c>@TypeOf(l, r)</c>. Two types are compared as types.</summary>
    private CExpr SameValues(Item l, Item r)
    {
        if (TryFoldTypeEquality(l, r) is { } sameType) { return new LitBool(sameType) { Type = CType.Bool }; }
        var impureBefore = _hoistImpureSeen;
        var (left, right) = (LowerExpr(l), LowerExpr(r));
        var type = PeerOfArms((l, left), (r, right));
        if (!IsVoid(type)) { return Same(AtPeerType(left, type), AtPeerType(right, type), type); }
        // There is one value of type `void`, so all that is left of two is what they do.
        foreach (var value in new[] { left, right }.Where(value => !IsErasableVoid(value)))
        {
            HoistLowered("comparison of `void` values", new List<CStmt>(), value, impureBefore);
        }
        return new LitBool(true) { Type = CType.Bool };
    }

    /// <summary>Whether two values of one <paramref name="type"/> are the same. It reads each of them once: what has parts is
    /// handed to a function that compares its type.</summary>
    private CExpr Same(CExpr a, CExpr b, CType type)
    {
        if (IsVoid(type)) { return new LitBool(true) { Type = CType.Bool }; }
        switch (type.Unqualified)
        {
            case CType.Array array:
                var each = new CType.Slice(array.FlatElement.WithQuals(TypeQual.Const));
                CExpr Elements(CExpr of) => new SliceNew(of, ZigLen(FlatElementCount(array)), array.FlatElement.Unqualified, true) { Type = each };
                return SameElements(Elements(a), Elements(b), array.FlatElement);
            case CType.Vector { IsMask: false } vector when TryVectorBinary(BinOp.Eq, a, b) is { } lanes:
                return EveryLane(lanes, vector.Count);
            case var whole when HasParts(whole):
                return CallComparison("__same_" + MangleType(whole), whole, a, b, (x, y) => [new Return(All(PartsOf(whole, x, y)))]);
            default:
                return new Binary(BinOp.Eq, a, b) { Type = CType.Bool };
        }
    }

    /// <summary>Whether two <c>[]const T</c>, of <paramref name="element"/>s, are of one length and have the same
    /// elements.</summary>
    private CExpr SameElements(CExpr a, CExpr b, CType element)
        => CallComparison("__same_each_" + MangleType(element), new CType.Slice(element.WithQuals(TypeQual.Const)), a, b, (x, y) =>
        {
            CExpr Is(bool value) => new LitBool(value) { Type = CType.Bool };
            CExpr LengthOf(CExpr slice) => new Member(slice, "Len", false) { Type = CType.ULong };
            var i = new VarRef(new Symbol { Name = "i", TargetName = "i", Kind = SymKind.Var, Type = CType.ULong }) { Type = CType.ULong, IsLValue = true };
            CExpr At(CExpr slice) => new DotCC.Ir.Index(new Member(slice, "Ptr", false) { Type = new CType.Pointer(element) }, i) { Type = element, IsLValue = true };
            return
            [
                new If(new Binary(BinOp.Ne, LengthOf(x), LengthOf(y)) { Type = CType.Bool }, new Return(Is(false)), null),
                new For(new DeclStmt([new(i.Sym, ZigLen(0))]), new Binary(BinOp.Lt, i, LengthOf(x)) { Type = CType.Bool },
                    new Assign(BinOp.Add, i, ZigLen(1)) { Type = CType.ULong }, LeaveUnless(Same(At(x), At(y), element), new Return(Is(false)))),
                new Return(Is(true)),
            ];
        });

    /// <summary>Whether C# has no <c>==</c> for two values of a type. It has one for an optional of what it has one
    /// for.</summary>
    private static bool HasParts(CType type) => type.Unqualified switch
    {
        CType.Optional { Inner: var payload } => IsVoid(payload) || payload.Unqualified is CType.Vector or CType.Array || HasParts(payload),
        CType.Named or CType.Tuple or CType.Slice or CType.ErrorUnion => true,
        _ => false,
    };

    /// <summary>What has to hold for two values <paramref name="a"/> and <paramref name="b"/> of <paramref name="type"/> to be the
    /// same, each condition where the ones before it hold.</summary>
    private IEnumerable<CExpr> PartsOf(CType type, CExpr a, CExpr b)
    {
        static CExpr Part(CExpr of, string name, CType type) => new Member(of, name, false) { Type = type, IsLValue = true };
        CExpr SamePart(string name, CType part) => Same(Part(a, name, part), Part(b, name, part), part);
        CExpr Unless(CExpr test, CExpr same) => new Binary(BinOp.LogOr, test, same) { Type = CType.Bool };
        switch (type)
        {
            case CType.Slice slice:
                return [SamePart("Ptr", new CType.Pointer(slice.Element)), SamePart("Len", CType.ULong)];
            case CType.Optional optional:
                return [SamePart("HasValue", CType.Bool), Unless(new Unary(UnOp.LogNot, Part(a, "HasValue", CType.Bool)) { Type = CType.Bool }, SamePart("Value", optional.Inner))];
            case CType.ErrorUnion union:
                return [SamePart("Code", CType.ErrorSet), Unless(Part(a, "IsErr", CType.Bool), SamePart("Value", union.Payload))];
            case CType.Tuple tuple:
                return tuple.Elements.Select((element, i) => Same(new TupleIndex(a, i, element) { Type = element }, new TupleIndex(b, i, element) { Type = element }, element));
            case CType.Named { Name: var name } when _unions.TryGetValue(name, out var tagged):
                CExpr Payload(CExpr of, string variant, CType payload) => Part(Part(of, tagged.PayloadFieldName, new CType.Named(tagged.PayloadTypeName!)), variant, payload);
                return tagged.Variants.Where(variant => !IsVoid(variant.Value))
                    .Select(variant => Unless(new Binary(BinOp.Ne, Part(a, tagged.TagFieldName, tagged.TagType), ResolveEnumLit(variant.Key, tagged.TagType)) { Type = CType.Bool },
                        Same(Payload(a, variant.Key, variant.Value), Payload(b, variant.Key, variant.Value), variant.Value)))
                    .Prepend(SamePart(tagged.TagFieldName, tagged.TagType));
            case CType.Named { Name: var name } when !_ir.StructIsUnion.GetValueOrDefault(name) && FieldsOfAggregate(type) is { } fields:
                return fields.Select(field => SamePart(field.Name, field.Type));
            default:
                throw new IrUnsupportedException($"zig: two values of type '{ZigName(type)}' are not compared yet");
        }
    }

    /// <summary>Whether all of the <paramref name="conditions"/> hold. One that is <c>true</c> is left out.</summary>
    private static CExpr All(IEnumerable<CExpr> conditions) => conditions.Where(condition => condition is not LitBool { Value: true })
        .Aggregate((CExpr?)null, (sum, next) => sum is null ? next : new Binary(BinOp.LogAnd, sum, next) { Type = CType.Bool })
        ?? new LitBool(true) { Type = CType.Bool };

    /// <summary>A call of the function <paramref name="name"/>, one for the whole program, that says whether two values of
    /// <paramref name="type"/> are the same. The first call makes it.</summary>
    /// <param name="body">What the function does with its two parameters.</param>
    private Call CallComparison(string name, CType type, CExpr a, CExpr b, System.Func<CExpr, CExpr, IReadOnlyList<CStmt>> body)
    {
        if (!_shared.Comparisons.TryGetValue(name, out var fn))
        {
            var signature = new CType.Func(CType.Bool, new List<CType> { type, type }, false);
            fn = new Symbol { Name = name, TargetName = name, Kind = SymKind.Func, Type = signature, IsGlobal = true, IsTuLocal = true };
            var parameters = new[] { "a", "b" }.Select(p => new Symbol { Name = p, TargetName = p, Kind = SymKind.Param, Type = type }).ToList();
            var (x, y) = (new VarRef(parameters[0]) { Type = type, IsLValue = true }, new VarRef(parameters[1]) { Type = type, IsLValue = true });
            _ir.Functions.Add(new FuncDef(fn, parameters, new Block(body(x, y)), false));
            _ir.NoteReference(null, fn);
            _shared.Comparisons[name] = fn;
        }
        return new Call(name, [a, b], [type, type], fn) { Type = CType.Bool };
    }
}
