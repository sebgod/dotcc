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
    /// <summary>One place that supplies a value, as the others see it.</summary>
    /// <param name="Type">Its type; null for a <c>null</c>, which has none of its own.</param>
    /// <param name="Untyped">Whether it is an untyped number, or an optional or error union of one.</param>
    /// <param name="Literal">The type a string literal is lowered with, its NUL counted. Its <paramref name="Type"/> is then the
    /// pointer that it is.</param>
    /// <param name="Known">Whether it is a number that zig may know, which then goes wherever its value fits, or a tuple literal,
    /// whose elements do.</param>
    /// <param name="Elements">The elements of a tuple literal, each of which supplies a value of its own.</param>
    private readonly record struct Supplier(CType? Type, bool Untyped = false, CType? Literal = null, bool Known = false, IReadOnlyList<Supplier>? Elements = null);

    /// <summary>The type of a value that several places supply, as far as they have been seen.</summary>
    private class SuppliedValue(ZigLowering binder)
    {
        /// <summary>The type the value is wanted at, which it then has whatever supplies it.</summary>
        public CType? Sink { get; init; }

        /// <summary>The type of what the whole meets in its turn, as the arms of a fallback do the payload. It takes that type when
        /// it has none of its own: every value is an untyped number, or every path leaves without one.</summary>
        public CType? Beside { get; init; }

        /// <summary>Whether only the type is asked for, as <c>@TypeOf</c> asks for that of its operands: no supplier is converted to
        /// it.</summary>
        public bool TypeOnly { get; init; }

        /// <summary>The type so far: the sink, or what the suppliers seen meet at. Null before the first.</summary>
        public CType? ResultType => Sink ?? (_met is { } met ? (IsStringLiteral ? met.Literal : met.Type) ?? NullType : null);

        /// <summary>The type so far for a supplier that has none of its own (<c>break Kind.big</c>, then <c>else .small</c>), but
        /// not a number's.</summary>
        public CType? Hint => Sink ?? (_met is not { Type: { } met } ? Beside
            : !IsNumber(PayloadOf(met)) && !_suppliers.Any(s => HoldsArrayPointer(s.Type)) ? met : null);

        /// <summary>Whether the value is an untyped number still, or holds one: no type is wanted, and no supplier had
        /// one.</summary>
        public bool IsUntyped => Sink is null && _met is { Untyped: true };

        /// <summary>Whether the value is a string literal's <c>*const [N:0]u8</c>, in the form that one is lowered with: no type is
        /// wanted, and every supplier so far is a literal of one length.</summary>
        public bool IsStringLiteral => Sink is null && !TypeOnly && !HasUndefined && _met is { Literal: not null };

        /// <summary>Whether an <c>undefined</c> is among the suppliers, which takes the type that the others meet at.</summary>
        public bool HasUndefined { get; set; }

        /// <summary>Whether the value can only be <c>null</c>: no type is wanted, and no supplier had one.</summary>
        public bool IsNull => Sink is null && _met is { Type: null };

        private readonly List<Supplier> _suppliers = new();
        private Supplier? _met;

        /// <summary>Another supplier joins in. Where a type is wanted there is none to find.</summary>
        public void Meet(Supplier next)
        {
            if (Sink is not null) { return; }
            _suppliers.Add(next);
            _met = binder.PeerOfSuppliers(_suppliers);
        }

        /// <summary>The type of the value, now that the last supplier has been seen: <see cref="ResultType"/>, which zig refuses
        /// unless every supplier converts to it.</summary>
        public CType? Settle()
        {
            if (Sink is null && _met is { Type: { } met }) { binder.RejectOtherPeers(_suppliers, met, TypeOnly); }
            return ResultType;
        }
    }

    /// <summary>The type a <c>null</c> is lowered with. As a type of its own it is that of a value that can only be null.</summary>
    private static readonly CType NullType = new CType.Pointer(CType.Void);

    /// <summary>What the suppliers of a value meet at, as zig resolves the types of peers. With an error among other values, or an
    /// error union, it is the error union of what the rest and the payloads meet at. With a <c>null</c> or an optional, it is
    /// the optional of that. Tuples meet element by element. Of the others the first two meet, then the next one with
    /// those.</summary>
    private Supplier PeerOfSuppliers(IReadOnlyList<Supplier> suppliers)
    {
        static bool IsError(Supplier s) => s.Type?.Unqualified is CType.ErrorSetType;
        if (suppliers.Any(s => s.Type?.Unqualified is CType.ErrorUnion) || suppliers.Any(IsError) && !suppliers.All(IsError))
        {
            var payload = PeerOfSuppliers(suppliers.Where(s => !IsError(s))
                .Select(s => s.Type?.Unqualified is CType.ErrorUnion union ? s with { Type = union.Payload } : s).ToList());
            // The union can fail with what each error among the values is, and with what each union among them can.
            var errors = suppliers.Select(s => s.Type?.Unqualified switch { CType.ErrorSetType e => e.Set, CType.ErrorUnion u => u.Set, _ => null })
                .OfType<CType.ErrorMembers>().Aggregate((a, b) => a.Union(b));
            return new(new CType.ErrorUnion(payload.Type ?? NullType) { Set = errors }, payload.Untyped);
        }
        if (suppliers.Any(s => s.Type is null || s.Type.Unqualified is CType.Optional))
        {
            var payloads = suppliers.Where(s => s.Type is not null).Select(s => s with { Type = PayloadOf(s.Type), Literal = null }).ToList();
            return payloads.Count > 0 && PeerOfSuppliers(payloads) is { Type: { } payload, Untyped: var untyped } ? new(OptionalOf(payload), untyped) : new(null);
        }
        if (PeerOfTuples(suppliers) is { } tuple) { return tuple; }
        // Pointers to arrays come last. Two of them may meet at a slice, which does not go with a `[*:0]const u8`, and each of the two does.
        return suppliers.OrderBy(s => s.Type is { } type && SliceOfPointee(type) is not null).Aggregate(Meet);

        Supplier Meet(Supplier a, Supplier b)
        {
            if (a.Type is not { } left || b.Type is not { } right) { return a; }
            if (!IsNumber(left) || !IsNumber(right)) { return new(PeerType(left, right), Literal: a.Literal is { } text && text.Equals(b.Literal) ? text : null); }
            // An untyped number takes the type of any other, and integers meet as an operator's operands do.
            if (a.Untyped != b.Untyped) { return a.Untyped ? b : a; }
            return a with
            {
                // Of two integers that do not meet zig takes the wider one, or else the first, which a value that it knows may fit.
                Type = !a.Untyped && IntegerTypeOf(left) is { } x && IntegerTypeOf(right) is { } y ? CType.PeerInteger(x, y) ?? (x.Bits >= y.Bits ? left : right)
                    : CType.UsualArithmetic(left, right),
            };
        }
    }

    /// <summary>Refuse, as zig does, a value whose suppliers do not all convert to the type <paramref name="met"/> that they
    /// have come to. When that is asked for as a <paramref name="typeOnly"/>, they have to meet at it and no more.</summary>
    private void RejectOtherPeers(IReadOnlyList<Supplier> suppliers, CType met, bool typeOnly)
    {
        for (var i = 0; i < suppliers.Count; i++)
        {
            var supplier = suppliers[i];
            if (supplier.Type is not { } type || Converts(supplier, met)) { continue; }
            var number = IsNumber(type) && IsNumber(HeldBy(met));
            // Integers of which zig knows one meet at the widest, or at the first, whether the others fit it or not.
            if (typeOnly && number && !supplier.Untyped && suppliers.Any(s => s.Untyped || s.Known)) { continue; }
            // The payloads meet, but nothing is converted inside an optional or a union.
            if (type.Unqualified is CType.Optional or CType.ErrorUnion && Coerces(HeldBy(type), HeldBy(met)))
            {
                if (typeOnly) { continue; }
                throw Mismatch(met, type);
            }
            // The first two of different types, in the order they are written.
            var other = suppliers.ToList().FindIndex(s => s.Type is not null && !s.Equals(supplier));
            string Name(Supplier s) => s.Untyped && IsNumber(s.Type!) ? UntypedName(s.Type!) : ZigName(s.Type!);
            var error = $"zig: incompatible types: '{Name(suppliers[System.Math.Min(i, other)])}' and '{Name(suppliers[System.Math.Max(i, other)])}'";
            if (!number || supplier.Untyped) { throw new CompileException(error); }
            RejectAtRuntime(error);
        }
    }

    /// <summary>Whether a <paramref name="supplier"/>'s value goes where a <paramref name="met"/> is wanted, or is one that
    /// <see cref="AtPeerType"/> looks at: a number that is known, and the elements of a literal.</summary>
    private bool Converts(Supplier supplier, CType met)
    {
        if (supplier.Type is not { } type) { return true; }
        var (own, held) = (HeldBy(type), HeldBy(met));
        // A pointer forgets what it leads to where an `*anyopaque` is wanted, but does not meet one.
        if (IsOpaquePointer(held) && !IsOpaquePointer(own) && own.Unqualified is CType.Pointer or CType.Func) { return false; }
        if (Coerces(type, met)) { return true; }
        if (supplier.Elements is { } parts && met.Unqualified is CType.Tuple { Elements: var elements })
        {
            return parts.Count == elements.Count && parts.Zip(elements).All(part => Converts(part.First, part.Second));
        }
        if (!IsNumber(type) || !IsNumber(held)) { return supplier.Known && held.Unqualified is CType.Array; }
        // A `1.5` meets no integer.
        return supplier.Untyped ? IntegerTypeOf(type) is not null || IntegerTypeOf(held) is null : supplier.Known;
    }

    /// <summary>Whether a type is an <c>*anyopaque</c> or an <c>*const anyopaque</c>.</summary>
    private static bool IsOpaquePointer(CType type) => type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.VoidType };

    /// <summary>A supplied value that statements store in a temp: a block's and a loop's <c>break</c>s, and the arms of an
    /// <c>if</c> or a <c>switch</c> that is a statement.</summary>
    private class FilledTemp(ZigLowering binder) : SuppliedValue(binder)
    {
        public required Symbol Temp { get; init; }

        /// <summary>Where the value goes after the temp, for the literals among the suppliers.</summary>
        public Destination? Into { get; init; }

        /// <summary>The statement of each supplier so far and the value that it is to store, when the type is known
        /// (<see cref="Settle"/>).</summary>
        public List<(ExprStmt Store, CExpr Value)> Stores { get; } = new();
    }

    /// <summary>The result temps of blocks, loops and branches that yielded an untyped number (<see cref="SuppliedValue.IsUntyped"/>),
    /// which takes the type of what it meets in turn.</summary>
    private readonly HashSet<Symbol> _untypedTemps = new();

    /// <summary>Whether a value is an untyped number, <c>comptime_int</c> or <c>comptime_float</c>.</summary>
    private bool IsUntypedNumber(Item item, CExpr value) => IsUntypedFloat(value) || value is VarRef { Sym: var temp } && _untypedTemps.Contains(temp)
        || IntegerTypeOf(value.Type) is not null && IsUntypedInteger(item, value);

    /// <summary>The next supplier of <paramref name="target"/>, lowered at the type that the value is wanted at.</summary>
    private CExpr LowerSupplier(SuppliedValue target, Item item)
    {
        using var stored = StoredIn(item, (target as FilledTemp)?.Into);
        return target.Sink is { } sink ? LowerExprSink(item, sink) : LowerBeside(target.Hint, item);
    }

    /// <summary>A value that no type is wanted of, but that meets others, which have the type <paramref name="hint"/> so far. It
    /// does not have to fit that type, so it is lowered on its own, unless it is of a form that has no type of its own
    /// (<see cref="TakesTypeFromPlace"/>). A pointer to an array is no hint: the value would take on a length or a sentinel that
    /// it does not have. Nor does the address of a literal need one, which is that of a tuple.</summary>
    private CExpr LowerBeside(CType? hint, Item item)
        => hint is not null && !HoldsArrayPointer(hint) && TakesTypeFromPlace(item) && !IsLiteralAddress(item) ? LowerExprSink(item, hint) : LowerExpr(item);

    /// <summary>Whether an expression is <c>&amp;.{ … }</c>.</summary>
    private static bool IsLiteralAddress(Item item) => item.Content switch
    {
        Zig.Grouped g => IsLiteralAddress(g.Arg1),
        Zig.PreComptime c => IsLiteralAddress(c.Arg1),
        Zig.PreAddrOf p => PartsOfLiteral(p.Arg1) is not null,
        _ => false,
    };

    /// <summary>Whether an expression has no type of its own, and takes the one of the place it stands at.</summary>
    private bool TakesTypeFromPlace(Item item) => item.Content switch
    {
        Zig.Grouped g => TakesTypeFromPlace(g.Arg1),
        Zig.PreComptime c => TakesTypeFromPlace(c.Arg1),
        Zig.UndefinedLit => true,
        _ => NeedsPayloadResultType(item),
    };

    /// <summary>One more supplier, lowered from <paramref name="item"/>, joins in. One that does not return supplies nothing, and
    /// an <c>undefined</c> no type.</summary>
    private void Join(SuppliedValue target, Item item, CExpr value)
    {
        if (IsUndefined(value)) { target.HasUndefined = true; }
        else if (!IsUnreachableCallExpr(value)) { target.Meet(SupplierOf(item, value)); }
    }

    /// <summary>The value lowered from <paramref name="item"/> as the others see it.</summary>
    private Supplier SupplierOf(Item item, CExpr value)
    {
        if (IsNullValue(value)) { return new(null); }
        var literal = Unparen(value) as TupleNew;
        var parts = literal is null ? null : PartsOfLiteral(item);
        return new(ZigTypeOf(value), IsUntypedNumber(item, value), IsStringLiteralValue(value) ? value.Type.Unqualified : null,
            Known: literal is not null || IsKnownNumber(item, value),
            Elements: literal is null || parts?.Count != literal.Elements.Count ? null
                : parts.Zip(literal.Elements, (part, element) => part.Content is Zig.FieldInitPositional { Arg0: var source } ? SupplierOf(source, element) : new(element.Type)).ToList());
    }

    /// <summary>Whether a value is a number that zig may know while it compiles, or that is not certain to have the type it is
    /// lowered with.</summary>
    private bool IsKnownNumber(Item item, CExpr value) => IsNumber(value.Type)
        && (IntegerTypeOf(value.Type) is null ? !IsRuntimeValue(value) : RuntimeIntegerOf(item, value) is null);

    /// <summary>The type an <c>undefined</c> is lowered with where no type is wanted: an <c>int</c> told apart by which one it
    /// is.</summary>
    private static readonly CType UndefinedType = CType.Int with { };

    /// <summary>Whether a value is an <c>undefined</c> that has no type yet.</summary>
    private static bool IsUndefined(CExpr value) => Unparen(value) is DefaultLit { Type: var type } && ReferenceEquals(type, UndefinedType);

    /// <summary>The result temps of blocks and branches whose every value is <c>null</c> (<see cref="SuppliedValue.IsNull"/>):
    /// <c>catch |err| blk: { log(err); break :blk null; }</c>.</summary>
    private readonly HashSet<Symbol> _nullTemps = new();

    /// <summary>Whether a value can only be <c>null</c>, which fits every optional: the literal, or a choice in which every arm
    /// that yields a value is one.</summary>
    private bool IsNullValue(CExpr value)
    {
        bool AllNull(IReadOnlyList<CExpr> arms) => arms.Any(IsNullValue) && arms.All(arm => IsNullValue(arm) || IsUnreachableCallExpr(arm));
        return Unparen(value) switch
        {
            NullPtr => true,
            VarRef { Sym: var temp } => _nullTemps.Contains(temp),
            CondExpr c => AllNull([c.Then, c.Else]),
            SwitchExpr s => AllNull(s.Arms.Select(arm => arm.Value).ToList()),
            _ => false,
        };
    }

    /// <summary>Whether a value may be null: a <c>null</c> or an optional. An optional pointer is told by nothing.</summary>
    private bool MayBeNull(CExpr value) => IsNullValue(value)
        || (value is ComptimeFold { Resolved: { } known } ? known : value).Type.Unqualified is CType.Optional;

    /// <summary>The type the arms of a value meet at (<see cref="SuppliedValue"/>), at which each is then to be taken
    /// (<see cref="AtPeerType"/>).</summary>
    private CType PeerOfArms(params IReadOnlyList<(Item Item, CExpr Value)> arms)
    {
        var result = new SuppliedValue(this);
        foreach (var (item, value) in arms) { Join(result, item, value); }
        return result.Settle() ?? CType.Int;
    }

    /// <summary>The fallback of an <c>orelse</c> or a <c>catch</c>: lowered at the type <paramref name="place"/> that the whole is
    /// wanted at. The payload has to fit that type as well, and neither has to fit the other's.</summary>
    private CExpr LowerFallback(Item fallback, CType payload, CType? place)
        => place is not null ? LowerExprSink(fallback, place) : LowerBeside(payload, fallback);

    /// <summary>The type of <c>e orelse b</c> and <c>e catch b</c>: the one of the place it is wanted at, else what the payload
    /// of <c>e</c> and the fallback <c>b</c> meet at.</summary>
    private CType TypeOfFallback(CType payload, Item item, CExpr fallback, CType? place)
    {
        if (UnionPlace(place) is { } union) { return union; }
        if (place is not null)
        {
            RejectOtherPayload(payload, place);
            return ChoiceType(place, payload, fallback);
        }
        var result = new SuppliedValue(this);
        result.Meet(new Supplier(payload));
        Join(result, item, fallback);
        return result.Settle() ?? payload;
    }

    /// <summary>The type of a value that is one of several, each lowered at the type <paramref name="place"/>: that type, or
    /// what it holds when it is an optional and neither the <paramref name="payload"/> of the one nor the
    /// <paramref name="other"/> can be null.</summary>
    private CType ChoiceType(CType place, CType payload, CExpr other)
        => payload.Unqualified is CType.Optional || MayBeNull(other) ? place : PayloadOf(place);

    /// <summary>The statement that stores one more supplier's value in the temp of <paramref name="target"/>, or only runs it
    /// when there is nothing to store, as <see cref="FillFromArm"/> does. The store itself is made by <see cref="Settle"/>,
    /// since a value need not fit the type so far.</summary>
    private CStmt Supply(FilledTemp target, Item item, CExpr value)
    {
        if (IsUnreachableCallExpr(value)) { return new ExprStmt(value); }
        Join(target, item, value);
        if (target.ResultType?.Unqualified is CType.VoidType) { return RunVoid(value); }
        var store = new ExprStmt(value);
        target.Stores.Add((store, value));
        return store;
    }

    /// <summary>The last supplier has been seen: the temp takes the type they all met at, and every value is stored at it. Null
    /// when nothing supplied a type.</summary>
    private CType? Settle(FilledTemp target)
    {
        if (target.Beside is { } beside && (target.ResultType is null || target.IsUntyped)) { target.Meet(new Supplier(beside)); }
        if (target.Settle() is not { } type) { return null; }
        target.Temp.Type = type;
        foreach (var (store, value) in target.Stores)
        {
            store.Expr = StoreOf(new VarRef(target.Temp) { Type = type, IsLValue = true }, value, type);
        }
        if (target.IsUntyped) { _untypedTemps.Add(target.Temp); }
        if (target.IsNull) { _nullTemps.Add(target.Temp); }
        if (target.IsStringLiteral) { _stringLiteralSyms.Add(target.Temp); }
        return type;
    }

    /// <summary>The store of a supplier's value in <paramref name="target"/>, at the type of the whole.</summary>
    private Assign StoreOf(CExpr target, CExpr value, CType type) => new(null, target, AtPeerType(value, type)) { Type = type };

    /// <summary>A supplier's value at the type that all of them met at. An error, a value beside one, a <c>null</c> and an
    /// optional are brought to it as such; a pointer to an array, as a string literal is, becomes a slice of it where that is
    /// a slice, in a tuple too; and every other value converts as at a place of that type.</summary>
    private CExpr AtPeerType(CExpr value, CType type)
    {
        if (IsUnreachableCallExpr(value)) { return value; }
        if (IsUndefined(value)) { return UndefinedAt(type); }
        if (UnionPlace(type) is { } place) { return CoerceToUnionPlace(value, place); }
        if (type.Unqualified is not (CType.Optional or CType.Pointer or CType.Func) && MayBeNull(value))
        {
            throw new CompileException(Expected(type, IsNullValue(value) ? "@TypeOf(null)" : ZigName(value.Type)));
        }
        // A choice among `null`s has other arms that do not return; a temp only ever held one.
        if (IsNullValue(value)) { return Unparen(value) is CondExpr or SwitchExpr ? Unparen(value) with { Type = type } : new NullPtr { Type = NullType }; }
        if (type.Unqualified is CType.Optional { Inner: var payload })
        {
            if (value.Type.Unqualified is CType.Optional { Inner: var own })
            {
                // zig converts no number inside an optional.
                return IsNumber(own) && IsNumber(payload) && !SamePayload(own, payload)
                    ? throw Mismatch(type, value.Type)
                    : value;
            }
            type = payload;
        }
        if (IntegerTypeOf(type) is { IsComptimeInt: false } integer && IntegerTypeOf(value.Type) is not null && _ir.ConstEval128(value) is { } known)
        {
            RejectUnfit(integer, known);
        }
        return type.Unqualified switch
        {
            CType.Slice slice when value.Type.Unqualified is CType.Array || PointedArray(value) is ({ }, _) => CoerceToSlice(value, slice),
            CType.Pointer when IsStringLiteralValue(value) => value with { Type = type },
            CType.Tuple tuple => TupleAt(value, tuple),
            _ => CoerceValueAtSink(value, type, null),
        };
    }

    /// <summary>A tuple with each of its elements at the type it has in <paramref name="type"/>.</summary>
    private CExpr TupleAt(CExpr value, CType.Tuple type)
    {
        if (IsUnreachableCallExpr(value) || value.Type.Unqualified is not CType.Tuple own || own.WithoutErrorSets().Equals(type.WithoutErrorSets())) { return value; }
        switch (value)
        {
            case Paren p: return TupleAt(p.Inner, type);
            case TupleNew t: return new TupleNew(t.Elements.Zip(type.Elements, AtPeerType).ToList(), type) { Type = type };
            case CondExpr c: return c with { Then = TupleAt(c.Then, type), Else = TupleAt(c.Else, type), Type = type };
            case SwitchExpr s: return s with { Arms = s.Arms.Select(a => a with { Value = TupleAt(a.Value, type) }).ToList(), Type = type };
            case { } when IsPureReread(value):
                var elements = own.Elements.Select((_, i) => AtPeerType(ElementOfTuple(value, own, i), type.Elements[i]));
                return new TupleNew(elements.ToList(), type) { Type = type };
            default:
                throw new IrUnsupportedException("zig: a tuple that a call returns, where it meets a tuple whose strings or arrays have other lengths, "
                    + "is not converted yet; bind it to a `const` first");
        }
    }

    /// <summary>The type two values meet at that are neither both numbers nor optional: the one of them that the other converts
    /// to. Pointers to arrays meet as <see cref="PeerOfArrayPointers"/> says, and slices as <see cref="PeerSentinel"/> does. A
    /// <c>&amp;.{}</c> meets what leads to elements at a slice of constant ones. Two that do not meet leave the
    /// <paramref name="left"/> one, which <see cref="RejectOtherPeers"/> refuses.</summary>
    private CType PeerType(CType left, CType right) => (left.Unqualified, right.Unqualified) switch
    {
        // Two errors meet at the set of both.
        (CType.ErrorSetType a, CType.ErrorSetType b) => new CType.ErrorSetType { Set = a.Set.Union(b.Set) },
        (CType.EnumLiteral a, CType.EnumLiteral b) when a.Name != b.Name => throw new CompileException(
            $"zig: value with comptime-only type '@EnumLiteral()' depends on runtime control flow (`.{a.Name}` or `.{b.Name}`): declare its type"),
        (CType.Enum tag, CType.Named union) when IsTagOf(tag, union) => right,
        (CType.Tuple tuple, CType.Array array) when tuple.Elements.Count == array.Count => right,
        _ when IsEmptyLiteralAddress(left) && ElementsOf(right) is { } elements => new CType.Slice(elements.WithQuals(TypeQual.Const)),
        _ when IsEmptyLiteralAddress(right) && ElementsOf(left) is { } elements => new CType.Slice(elements.WithQuals(TypeQual.Const)),
        _ => PeerOfArrayPointers(left, right)
            ?? (left.Unqualified is not CType.Slice && !Coerces(right, left) && Coerces(left, right) ? right : PeerSentinel(left, right)),
    };

    /// <summary>What tuples meet at, element by element, or null when they are not all tuples of one length.</summary>
    private Supplier? PeerOfTuples(IReadOnlyList<Supplier> suppliers)
    {
        if (suppliers[0].Type?.Unqualified is not CType.Tuple { Elements: var own }) { return null; }
        var rows = new List<IReadOnlyList<Supplier>>();
        foreach (var supplier in suppliers)
        {
            if (supplier.Type?.Unqualified is not CType.Tuple { Elements: var elements } || elements.Count != own.Count) { return null; }
            rows.Add(supplier.Elements ?? elements.Select(element => new Supplier(element.Equals(NullType) ? null : element)).ToList());
        }
        var met = own.Select((_, i) => PeerOfSuppliers(rows.Select(row => row[i]).ToList())).ToList();
        // One that keeps its type keeps the form that it is lowered with, too.
        var types = met.Select((element, i) => element.Type is { } type && !type.Equals(rows[0][i].Type) ? type : own[i]).ToList();
        return suppliers[0] with { Type = types.SequenceEqual(own) ? suppliers[0].Type : new CType.Tuple(types), Known = suppliers.All(s => s.Known), Elements = met };
    }

    /// <summary>The type that a pointer to an array, as a string literal is, and another value meet at, or null when neither
    /// is one. Two whose arrays have one length meet at such a pointer, and two of different lengths at a slice. Of one and a
    /// slice or a pointer to many, the other's kind wins. The result is const when either is, and it ends in a sentinel when
    /// both have that one.</summary>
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
            CType.Pointer { Pointee: var pointee } when pointee.SameLayout(slice.Element) => new CType.Pointer(pointee.WithQuals(slice.Element.Quals)),
            _ => null,
        };
    }

    /// <summary>The type of the elements that a slice or a pointer to an array leads to, or null for any other type.</summary>
    private static CType? ElementsOf(CType type) => (type.Unqualified as CType.Slice ?? SliceOfPointee(type))?.Element;

    /// <summary>Whether a type is that of a pointer to an array, as a string literal is, or of a tuple with one.</summary>
    private static bool HoldsArrayPointer(CType? type) => type is not null && (SliceOfPointee(type) is not null
        || type.Unqualified is CType.Tuple { Elements: var elements } && elements.Any(HoldsArrayPointer));

    /// <summary>The slice that a pointer to an array coerces to (<c>[:s]const T</c> for a <c>*const [N:s]T</c>), or null for any
    /// other type.</summary>
    private static CType.Slice? SliceOfPointee(CType type)
        => type.Unqualified is CType.Pointer { Pointee: var pointee } && pointee.Unqualified is CType.Array { Count: not null } array
            ? new CType.Slice(pointee.IsConst ? array.Element.WithQuals(TypeQual.Const) : array.Element) { Sentinel = array.Sentinel }
            : null;
}
