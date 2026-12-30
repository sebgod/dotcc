#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Where a value goes (GH #621). zig hands the place that an assignment stores to down to the value, so an anonymous
/// literal is no value of its own: each element is stored before the next one is evaluated. <c>a = .{ a[1], a[0] };</c> gives
/// both the old <c>a[1]</c>, and <c>s.* = .{ .n = 0, .next = try take(s) };</c> has set <c>n</c> when <c>take</c> runs, and when
/// it fails. That holds through parentheses, the arms of a choice and what a block or a loop yields, but not for
/// <c>T{ … }</c> and <c>@as(T, .{ … })</c>, which make a value first.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>The place that an assignment stores to, or the part of it that one element of a literal is for.</summary>
    private sealed class Destination
    {
        private readonly ZigLowering _owner;
        private readonly HoistBuffer? _buffer;
        private readonly Destination? _whole;
        private readonly System.Func<CExpr, CExpr>? _part;
        private CExpr? _kept;

        /// <summary>The target of an assignment, lowered while <paramref name="buffer"/> was the statement's.</summary>
        internal Destination(ZigLowering owner, HoistBuffer buffer, CExpr place)
        {
            (_owner, _buffer, Place) = (owner, buffer, place);
        }

        private Destination(Destination whole, System.Func<CExpr, CExpr> part)
        {
            (_owner, _whole, _part, Place) = (whole._owner, whole, part, part(whole.Place));
        }

        /// <summary>The place as it is spelled.</summary>
        internal CExpr Place { get; }

        /// <summary>The place with what leads to it as it was when the assignment began, however often it is stored to from now
        /// on.</summary>
        internal CExpr Kept => _kept ??= _whole is { } whole && _part is { } part ? part(whole.Kept)
            : _buffer is { } buffer ? _owner.KeptPlace(buffer, Place) : Place;

        /// <summary>The place that the assignment stores to in the end: <see cref="Kept"/>, if a literal has stored there.</summary>
        internal CExpr Target => _kept ?? Place;

        /// <summary>The part of this place that <paramref name="part"/> makes of it.</summary>
        internal Destination Part(System.Func<CExpr, CExpr> part) => new(this, part);

        /// <summary>This place when it holds a <paramref name="type"/>, or the payload of one in an optional or an error union, with
        /// what makes the payload be there. Null when it holds something else.</summary>
        internal (Destination At, List<Opening> Opening)? Holding(CType type)
        {
            var at = this;
            var opening = new List<Opening>();
            var wanted = type.Unqualified.WithoutErrorSets();
            while (!at.Place.Type.Unqualified.WithoutErrorSets().Equals(wanted))
            {
                var holder = at;
                if (_owner.Payload(holder.Place) is null) { return null; }
                opening.Add(new Opening(holder, OpenPayload));
                at = holder.Part(place => _owner.Payload(place) ?? place);
            }
            return (at, opening);
        }
    }

    /// <summary>What is done to <paramref name="At"/> before the elements of a literal go there.</summary>
    private sealed record Opening(Destination At, System.Func<CExpr, CStmt> Do);

    /// <summary>The expressions at hand whose value an assignment stores, or an element of a literal that one stores, and
    /// where.</summary>
    private readonly Dictionary<Item, Destination> _destinations = new(ReferenceEqualityComparer.Instance);

    /// <summary>The places that a literal has stored its elements in: as a value, one is there already.</summary>
    private readonly HashSet<CExpr> _storedInPlace = new(ReferenceEqualityComparer.Instance);

    /// <summary>Takes back what <see cref="StoredIn"/> noted.</summary>
    private readonly ref struct DestinationScope(ZigLowering owner, List<(Item Value, Destination? Before)>? noted)
    {
        public void Dispose()
        {
            if (noted is null) { return; }
            foreach (var (value, before) in noted)
            {
                if (before is { } old) { owner._destinations[value] = old; }
                else { owner._destinations.Remove(value); }
            }
        }
    }

    /// <summary>The target <paramref name="place"/> of an assignment, for the literals in its value.</summary>
    private Destination? DestinationAt(CExpr? place) => place is not null && _hoist is { } buffer ? new Destination(this, buffer, place) : null;

    /// <summary>The value of <paramref name="value"/> is stored in <paramref name="into"/>, until the guard is disposed. So is that of
    /// each arm, when it is a choice.</summary>
    private DestinationScope StoredIn(Item value, Destination? into)
    {
        List<(Item, Destination?)>? noted = null;
        if (into is not null) { Note(value); }
        return new DestinationScope(this, noted);

        void Note(Item item)
        {
            IEnumerable<Item?> arms = item.Content switch
            {
                Zig.Grouped g => [g.Arg1],
                Zig.IfElseExpr i => [i.Arg5, i.Arg8],
                Zig.SwitchExpr s => Flatten(s.Arg5).Select(prong => DecomposeProng(prong).Expr),
                Zig.OrElse o => [o.Arg2],
                Zig.OrElseArm o => [o.Arg2],
                Zig.CatchOp c => [c.Arg2],
                Zig.CatchArm c => [c.Arg2],
                Zig.CatchCapture c => [c.Arg5],
                Zig.CatchCaptureArm c => [c.Arg5],
                _ => [],
            };
            // What a block and a loop yield is noted when they come to it.
            if (item.Content is Zig.AnonStructInit || IsChoice(item))
            {
                (noted ??= []).Add((item, _destinations.GetValueOrDefault(item)));
                _destinations[item] = into;
            }
            foreach (var arm in arms) { if (arm is not null) { Note(arm); } }
        }
    }

    /// <summary><paramref name="place"/> with every pointer and index on the way that may change held in a temp from its turn
    /// on.</summary>
    private CExpr KeptPlace(HoistBuffer buffer, CExpr place)
    {
        if (PointerHeldBy(place) is { } pointer) { return IsSettled(pointer) ? place : Retyped(buffer, Held(buffer, pointer) ?? pointer, place.Type); }
        return ExprOperands.Map(place, OperandUse.Place, (part, use) =>
            use is OperandUse.Place && ExprOperands.IsPlace(part) ? KeptPlace(buffer, part)
            : !HasEffect(part) && !ExprOperands.Any(part, read => ExprOperands.IsPlace(read) && !IsSettled(read)) ? part
            : Held(buffer, part) ?? part);
    }

    /// <summary>The payload of the optional or the error union at <paramref name="place"/>, as a place, or null when it holds neither.
    /// (C#'s own <c>.Value</c> of an error union can only be read.)</summary>
    private CExpr? Payload(CExpr place) => place.Type.Unqualified switch
    {
        CType.Optional o => new Member(place, "Value", false) { Type = o.Inner, IsLValue = true },
        CType.ErrorUnion { Payload: var held } => new Unary(UnOp.Deref, new Cast(new CType.Pointer(held),
            new Call("ZigMem.ErrorPayload", new List<CExpr> { AddressOfLValue(place) }) { Type = new CType.Pointer(CType.Void) }) { Type = new CType.Pointer(held) })
            { Type = held, IsLValue = true },
        _ => null,
    };

    /// <summary>Make the optional or the error union at <paramref name="place"/> hold a payload, the one it has if there is one, as zig
    /// does before a literal's elements go there.</summary>
    private static CStmt OpenPayload(CExpr place) => place.Type.Unqualified switch
    {
        CType.Optional o => new If(new Unary(UnOp.LogNot, new Member(place, "HasValue", false) { Type = CType.Bool }) { Type = CType.Int },
            new ExprStmt(new Assign(null, place, new DefaultLit { Type = o.Inner }) { Type = place.Type }), null),
        CType.ErrorUnion u => new If(new Member(place, "IsErr", false) { Type = CType.Bool },
            new ExprStmt(new Assign(null, place, new ErrUnionOk(new DefaultLit { Type = u.Payload }) { Type = place.Type }) { Type = place.Type }), null),
        _ => new Seq(new List<CStmt>()),
    };

    /// <summary>The elements of an anonymous literal of type <paramref name="type"/>, lowered in the order they are written, and stored
    /// one by one when that is not the same as storing the whole.</summary>
    private sealed class LiteralElements
    {
        private readonly ZigLowering _owner;
        private readonly bool _ofArray;
        private readonly HoistBuffer? _buffer;
        private readonly Destination? _into;
        private readonly List<Opening> _opening = [];
        private readonly Turn? _start;
        private readonly List<(CExpr? Value, System.Func<CExpr>? Later, Destination? Place, Turn? Turn)> _elements = [];

        /// <param name="first">What is done to the place before the elements go there: a union gets its tag.</param>
        internal LiteralElements(ZigLowering owner, Destination? into, CType type, System.Func<CExpr, CStmt>? first = null)
        {
            (_owner, _buffer, _ofArray) = (owner, owner._hoist, type.Unqualified is CType.Array);
            if (_buffer is not null && into?.Holding(type) is var (at, opening))
            {
                (_into, _opening) = (at, opening);
                if (first is not null) { _opening.Add(new Opening(at, first)); }
            }
            _start = _buffer?.LastTurn;
        }

        /// <summary>Lower the element <paramref name="item"/>, for the part of the place that <paramref name="part"/> makes of it.</summary>
        internal CExpr Lower(Item item, CType type, System.Func<CExpr, CExpr> part)
        {
            var place = _into?.Part(part);
            using var stored = _owner.StoredIn(item, place);
            var value = _ofArray && type.Unqualified is CType.Array ? _owner.LowerSpliced(item, type) : _owner.LowerExprSink(item, type);
            _elements.Add((value, null, place, _buffer?.LastTurn));
            return value;
        }

        /// <summary>An element that the whole leaves out, since it is zero there: only a store of its own needs its
        /// <paramref name="value"/>.</summary>
        internal void LeaveOut(System.Func<CExpr> value, CType type, System.Func<CExpr, CExpr> part)
        {
            _buffer?.Evaluate(new DefaultLit { Type = type });
            _elements.Add((null, value, _into?.Part(part), _buffer?.LastTurn));
        }

        /// <summary>Store the elements one by one, then <paramref name="rest"/>, which the literal does not spell, and return the place
        /// they are in now. Null when there is no place, or when nothing can tell: the literal is then built as a whole.</summary>
        internal CExpr? InPlace(IReadOnlyList<(CExpr Value, System.Func<CExpr, CExpr> Part)> rest)
        {
            if (_buffer is not { } buffer || _into is not { } into || !Shows(buffer)) { return null; }
            buffer.InsertBehind(_start ?? buffer.Start, _opening.Select(opening => opening.Do(opening.At.Kept)).ToList());
            foreach (var (value, later, place, turn) in _elements)
            {
                if (place is not null && (value ?? later?.Invoke()) is { } stored) { buffer.InsertBehind(turn ?? buffer.Start, [_owner.StoreAt(place.Kept, stored)]); }
            }
            foreach (var (value, part) in rest) { buffer.Add(_owner.StoreAt(part(into.Kept), value)); }
            var whole = into.Kept with { };
            _owner._storedInPlace.Add(whole);
            return whole;
        }

        /// <summary>Whether what an element does or reads can tell that the ones before it are stored already, or that the place was
        /// made ready for them.</summary>
        private bool Shows(HoistBuffer buffer)
        {
            var before = _opening.Select(opening => opening.Do(opening.At.Place)).ToList();
            var last = before.Count > 0 ? _start : null;
            foreach (var (value, _, place, turn) in _elements)
            {
                if (value is not null && last is not null && (turn?.After > last.After || HasEffect(value) || _owner.MayChange(value, before))) { return true; }
                if (place is not null) { before.Add(_owner.StoreAt(place.Place, value ?? new DefaultLit { Type = place.Place.Type })); }
                last = turn;
            }
            return false;
        }
    }
}
