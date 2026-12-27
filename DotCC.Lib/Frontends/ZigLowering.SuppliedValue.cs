#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>A value that one of several places supplies: the arms of an <c>if</c> or a <c>switch</c>, the <c>break</c>s of a
/// block or a loop. zig gives it the type that they meet at, which only the last of them settles. One concern of the
/// <see cref="ZigLowering"/> binder: what that type is, and each supplier's value at it.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>The type of a value that several places supply, as far as they have been seen.</summary>
    private class SuppliedValue
    {
        /// <summary>The type the value is wanted at, which it then has whatever supplies it.</summary>
        public CType? Sink { get; init; }

        /// <summary>The type so far: the sink, or what the suppliers seen meet at. Null before the first.</summary>
        public CType? ResultType => Sink ?? _literal ?? _met;

        /// <summary>The type to lower the next supplier at: the sink, or the type so far, which a literal may need to know
        /// (<c>break Kind.big</c>, then <c>else .small</c>). Not a number's, nor that of a pointer to an array, as a string
        /// literal is, of a tuple with one, or of what one met: none has to fit another's type, and one lowered at it would
        /// take on a length or a sentinel that it does not have.</summary>
        public CType? Hint => Sink ?? (_met is { } met && !IsNumber(met) && !_hasArrayPointer ? met : null);

        /// <summary>Whether the value is an untyped number still: no type is wanted, and no supplier had one.</summary>
        public bool IsUntyped => Sink is null && _untyped;

        /// <summary>Whether the value is a string literal's <c>*const [N:0]u8</c>: no type is wanted, and every supplier so far
        /// is a literal of one length.</summary>
        public bool IsStringLiteral => Sink is null && _literal is not null;

        private CType? _met;
        private bool _untyped;

        /// <summary>The type a string literal is lowered with, its NUL counted, while the value is one.</summary>
        private CType? _literal;
        private bool _hasArrayPointer;

        /// <summary>Another supplier's type joins in. Integers meet as an operator's operands do, an untyped number takes the
        /// type of any other, and everything else follows <see cref="PeerType"/>. A string literal comes as the pointer that
        /// it is, with the type it is lowered with as <paramref name="literal"/>.</summary>
        public void Meet(CType next, bool untyped = false, CType? literal = null)
        {
            _hasArrayPointer |= HoldsArrayPointer(next);
            if (_met is not { } met) { (_met, _untyped, _literal) = (next, untyped, literal); return; }
            if (literal is null || !literal.Equals(_literal)) { _literal = null; }
            if (!IsNumber(met) || !IsNumber(next)) { (_met, _untyped) = (PeerType(met, next), false); return; }
            _met = _untyped == untyped
                ? !untyped && IntegerTypeOf(met) is { } a && IntegerTypeOf(next) is { } b ? CType.PeerInteger(a, b) ?? met : CType.UsualArithmetic(met, next)
                : untyped ? met : next;
            _untyped &= untyped;
        }

        private static bool IsNumber(CType type) => type.Unqualified is CType.Prim { Name: not "_Bool" };
    }

    /// <summary>A supplied value that statements store in a temp: a block's and a loop's <c>break</c>s, and the arms of an
    /// <c>if</c> or a <c>switch</c> that is a statement.</summary>
    private class FilledTemp : SuppliedValue
    {
        public required Symbol Temp { get; init; }

        /// <summary>The store of each supplier so far and the value it stores, to be made again when a later one has changed
        /// the type (<see cref="Settle"/>).</summary>
        public List<(ExprStmt Store, CExpr Value)> Stores { get; } = new();
    }

    /// <summary>The result temps of blocks, loops and branches that yielded an untyped number (<see cref="SuppliedValue.IsUntyped"/>),
    /// which takes the type of what it meets in turn.</summary>
    private readonly HashSet<Symbol> _untypedTemps = new();

    /// <summary>Whether a value is an untyped number, <c>comptime_int</c> or <c>comptime_float</c>.</summary>
    private bool IsUntypedNumber(Item item, CExpr value) => value is LitFloat || value is VarRef { Sym: var temp } && _untypedTemps.Contains(temp)
        || IntegerTypeOf(value.Type) is not null && IsUntypedInteger(item, value);

    /// <summary>One more supplier, lowered from <paramref name="item"/>, joins in. One that does not return supplies
    /// nothing.</summary>
    private void Join(SuppliedValue target, Item item, CExpr value)
    {
        if (IsUnreachableCallExpr(value)) { return; }
        if (IsStringLiteralValue(value)) { target.Meet(PeerOperandType(value), literal: value.Type.Unqualified); }
        else { target.Meet(value.Type, IsUntypedNumber(item, value)); }
    }

    /// <summary>The zig type of a value that meets another: its own, except that a string literal, which is lowered as the
    /// array it points at, is a <c>*const [N:0]u8</c>.</summary>
    private CType PeerOperandType(CExpr value)
        => StringArrayType(value) is { } text ? new CType.Pointer(text.WithQuals(TypeQual.Const)) : value.Type;

    /// <summary>The type the arms of a value meet at (<see cref="SuppliedValue"/>), at which each is then to be taken
    /// (<see cref="AtPeerType"/>).</summary>
    private CType PeerOfArms(params IReadOnlyList<(Item Item, CExpr Value)> arms)
    {
        var result = new SuppliedValue();
        foreach (var (item, value) in arms) { Join(result, item, value); }
        return result.ResultType ?? CType.Int;
    }

    /// <summary>The type of <c>e orelse b</c> and <c>e catch b</c>: the one that the payload of <c>e</c> and the fallback
    /// <c>b</c> meet at.</summary>
    private CType PeerOfFallback(CType payload, CExpr fallback)
        => IsUnreachableCallExpr(fallback) ? payload : PeerType(payload, PeerOperandType(fallback));

    /// <summary>The statement that stores one more supplier's value in the temp of <paramref name="target"/>, or only runs it
    /// when there is nothing to store, as <see cref="FillFromArm"/> does.</summary>
    private CStmt Supply(FilledTemp target, Item item, CExpr value)
    {
        if (IsUnreachableCallExpr(value)) { return new ExprStmt(value); }
        Join(target, item, value);
        var type = target.ResultType ?? value.Type;
        if (type.Unqualified is CType.VoidType) { return RunVoid(value); }
        var store = new ExprStmt(StoreOf(new VarRef(target.Temp) { Type = type, IsLValue = true }, value, type));
        target.Stores.Add((store, value));
        return store;
    }

    /// <summary>The last supplier has been seen: the temp takes the type they all met at, and so does every store. Null when
    /// nothing supplied a type.</summary>
    private CType? Settle(FilledTemp target)
    {
        if (target.ResultType is not { } type) { return null; }
        target.Temp.Type = type;
        foreach (var (store, value) in target.Stores)
        {
            store.Expr = StoreOf(new VarRef(target.Temp) { Type = type, IsLValue = true }, value, type);
        }
        if (target.IsUntyped) { _untypedTemps.Add(target.Temp); }
        if (target.IsStringLiteral) { _stringLiteralSyms.Add(target.Temp); }
        return type;
    }

    /// <summary>The store of a supplier's value in <paramref name="target"/>, at the type of the whole.</summary>
    private Assign StoreOf(CExpr target, CExpr value, CType type) => new(null, target, AtPeerType(value, type)) { Type = type };

    /// <summary>A supplier's value at the type that all of them met at. A pointer to an array, as a string literal is, becomes
    /// a slice of it where that is a slice, in a tuple too; C# converts everything else.</summary>
    private CExpr AtPeerType(CExpr value, CType type)
    {
        if (IsUnreachableCallExpr(value)) { return value; }
        return (type.Unqualified is CType.Optional { Inner: var payload } ? payload : type).Unqualified switch
        {
            CType.Slice slice when value.Type.Unqualified is CType.Array || PointedArray(value) is ({ }, _) => CoerceToSlice(value, slice),
            CType.Pointer when IsStringLiteralValue(value) => value with { Type = type },
            CType.Tuple tuple => TupleAt(value, tuple),
            _ => value,
        };
    }

    /// <summary>A tuple with each of its elements at the type it has in <paramref name="type"/>.</summary>
    private CExpr TupleAt(CExpr value, CType.Tuple type)
    {
        if (IsUnreachableCallExpr(value) || value.Type.Unqualified is not CType.Tuple own || own.Equals(type)) { return value; }
        switch (value)
        {
            case Paren p: return TupleAt(p.Inner, type);
            case TupleNew t: return new TupleNew(t.Elements.Zip(type.Elements, AtPeerType).ToList(), type) { Type = type };
            case CondExpr c: return c with { Then = TupleAt(c.Then, type), Else = TupleAt(c.Else, type), Type = type };
            case SwitchExpr s: return s with { Arms = s.Arms.Select(a => a with { Value = TupleAt(a.Value, type) }).ToList(), Type = type };
            case { } when IsPureReread(value):
                var elements = own.Elements.Select((element, i) => AtPeerType(new TupleIndex(value, i, element) { Type = element }, type.Elements[i]));
                return new TupleNew(elements.ToList(), type) { Type = type };
            default:
                throw new IrUnsupportedException("zig: a tuple that a call returns, where it meets a tuple whose strings or arrays have other lengths, "
                    + "is not converted yet; bind it to a `const` first");
        }
    }

    /// <summary>The type two values meet at that are not both numbers. Pointers to arrays meet as
    /// <see cref="PeerOfArrayPointers"/> says, tuples element by element, and of any other two the <paramref name="left"/> one
    /// stays (<see cref="PeerSentinel"/>).</summary>
    private static CType PeerType(CType left, CType right)
        => PeerOfArrayPointers(left, right) ?? PeerOfTuples(left, right) ?? PeerSentinel(left, right);

    /// <summary>The tuple of what the elements of two tuples meet at, or null when they are not two tuples of one length.</summary>
    private static CType? PeerOfTuples(CType left, CType right)
    {
        if (left.Unqualified is not CType.Tuple a || right.Unqualified is not CType.Tuple b || a.Elements.Count != b.Elements.Count) { return null; }
        var elements = a.Elements.Zip(b.Elements, (x, y) =>
        {
            if (IntegerTypeOf(x) is { } xi && IntegerTypeOf(y) is { } yi) { return CType.PeerInteger(xi, yi) ?? x; }
            var own = AsPeerElement(x);
            var met = PeerType(own, AsPeerElement(y));
            return met.Equals(own) ? x : met;
        }).ToList();
        return elements.SequenceEqual(a.Elements) ? left : new CType.Tuple(elements);
    }

    /// <summary>The zig type of a tuple's element: its own, except that a string literal, whose element type is the
    /// <c>char[N]</c> it points at (<see cref="BuildTupleInit"/>), is a <c>*const [N:0]u8</c>.</summary>
    private static CType AsPeerElement(CType element) => element.Unqualified is CType.Array { Element.Unqualified: CType.Prim { Name: "char" } } text
        ? new CType.Pointer((text with { Element = CType.UChar, Sentinel = new(0) }).WithQuals(TypeQual.Const))
        : element;

    /// <summary>The type that a pointer to an array, as a string literal is, and another value meet at, or null when neither
    /// is one. Two whose arrays have one length meet at such a pointer, and two of different lengths at a slice. Of one and a
    /// slice, an optional slice, a pointer to many or <c>null</c>, the other's kind wins. The result is const when either is,
    /// and it ends in a sentinel when both have that one.</summary>
    private static CType? PeerOfArrayPointers(CType left, CType right)
    {
        if (SliceOfPointee(left) is not { } slice) { return SliceOfPointee(right) is null ? null : PeerOfArrayPointers(right, left); }
        if (SliceOfPointee(right) is { } other)
        {
            if (!slice.Element.SameLayout(other.Element)) { return null; }
            var met = PeerSlice(slice, other);
            var count = ((CType.Array)((CType.Pointer)left.Unqualified).Pointee.Unqualified).Count;
            if (count != ((CType.Array)((CType.Pointer)right.Unqualified).Pointee.Unqualified).Count) { return met; }
            return new CType.Pointer(new CType.Array(met.Element.Unqualified, count) { Sentinel = met.Sentinel }.WithQuals(met.Element.Quals));
        }
        return right.Unqualified switch
        {
            CType.Slice s when s.Element.SameLayout(slice.Element) => PeerSlice(s, slice),
            CType.Optional { Inner.Unqualified: CType.Slice s } optional when s.Element.SameLayout(slice.Element) => optional with { Inner = PeerSlice(s, slice) },
            // `null`: dotcc's optional pointer is a pointer that may be null.
            CType.Pointer { Pointee.Unqualified: CType.VoidType } => left,
            CType.Pointer { Pointee: var pointee } when pointee.SameLayout(slice.Element) => new CType.Pointer(pointee.WithQuals(slice.Element.Quals)),
            _ => null,
        };
    }

    /// <summary>Whether a type is that of a pointer to an array, as a string literal is, or of a tuple with one.</summary>
    private static bool HoldsArrayPointer(CType type) => SliceOfPointee(type) is not null
        || type.Unqualified is CType.Tuple { Elements: var elements } && elements.Any(e => HoldsArrayPointer(AsPeerElement(e)));

    /// <summary>The slice that a pointer to an array coerces to (<c>[:s]const T</c> for a <c>*const [N:s]T</c>), or null for any
    /// other type.</summary>
    private static CType.Slice? SliceOfPointee(CType type)
        => type.Unqualified is CType.Pointer { Pointee: var pointee } && pointee.Unqualified is CType.Array { Count: not null } array
            ? new CType.Slice(pointee.IsConst ? array.Element.WithQuals(TypeQual.Const) : array.Element) { Sentinel = array.Sentinel }
            : null;
}
