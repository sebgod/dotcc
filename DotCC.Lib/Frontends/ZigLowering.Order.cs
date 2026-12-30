#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>The order of evaluation (GH #628). zig evaluates the operands of an expression from left to right, and each gives
/// the value it has at its turn: <c>g + blk: { g = 5; break :blk 1; }</c> adds 1 to what <c>g</c> held before the block. C# does
/// the same, except that a block, a <c>catch</c> with a capture and whatever else takes statements runs ahead of the whole
/// statement (<see cref="HoistBuffer"/>). So an operand that was evaluated before such statements is held in a temp of its own
/// at its turn: always when it does something itself, else when they could change what it gives.
/// <para>What zig takes by reference is read later. The base of <c>x[i]</c> and <c>x[a..b]</c> is the slice, the pointer or the
/// array that is there once the index is known (<see cref="ReadAfter"/>), and <c>&amp;x</c>, the receiver of a method and the
/// target of an assignment are places, of which only the pointers and indices on the way are evaluated.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>The point at which an operand is evaluated.</summary>
    private sealed class Turn
    {
        /// <summary>How many of the operands are evaluated before it.</summary>
        internal int Order;

        /// <summary>How many of the hoisted statements run before it.</summary>
        internal int After;
    }

    /// <summary>The statements that the statement at hand needs ahead of itself, and of every operand lowered for it the point
    /// among them at which it is evaluated.</summary>
    private sealed class HoistBuffer : IReadOnlyList<CStmt>
    {
        private readonly List<CStmt> _statements = [];

        /// <summary>The operands in the order in which they are evaluated.</summary>
        private readonly List<(CExpr Value, Turn At)> _turns = [];

        /// <summary>The turn of each operand, for the first <see cref="_indexed"/> of <see cref="_turns"/>.</summary>
        private readonly Dictionary<CExpr, Turn> _turnOf = new(ReferenceEqualityComparer.Instance);
        private int _indexed;

        /// <summary>The operands that do something besides giving a value, among the first <see cref="_looked"/> of
        /// <see cref="_turns"/>.</summary>
        private readonly List<(CExpr Value, Turn At)> _doing = [];
        private int _looked;

        /// <summary>The point ahead of all there is.</summary>
        internal Turn Start { get; } = new() { Order = -1 };

        public int Count => _statements.Count;

        public CStmt this[int index] => _statements[index];

        public IEnumerator<CStmt> GetEnumerator() => _statements.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal void Add(CStmt statement) => _statements.Add(statement);

        internal void AddRange(IEnumerable<CStmt> statements) => _statements.AddRange(statements);

        /// <summary>How many statements and how many operands there are by now.</summary>
        internal (int Statements, int Operands) Size => (Count, _turns.Count);

        /// <summary>The first <paramref name="count"/> of the operands.</summary>
        internal IEnumerable<CExpr> First(int count) => _turns.Take(count).Select(turn => turn.Value);

        /// <summary>Those of the first <paramref name="count"/> operands that do something besides giving a value.</summary>
        internal IEnumerable<CExpr> Doing(int count)
        {
            for (; _looked < count; _looked++) { if (HasEffect(_turns[_looked].Value)) { _doing.Add(_turns[_looked]); } }
            return _doing.TakeWhile(turn => turn.At.Order < count).Select(turn => turn.Value);
        }

        /// <summary><paramref name="value"/> is evaluated now, behind every statement and every operand there is.</summary>
        internal void Evaluate(CExpr value) => _turns.Add((value, new Turn { Order = _turns.Count, After = Count }));

        /// <summary>The turn at which <paramref name="value"/> is evaluated, or null when it is no operand of its own. One that is
        /// evaluated again counts from then on.</summary>
        internal Turn? TurnOf(CExpr value)
        {
            for (; _indexed < _turns.Count; _indexed++) { _turnOf[_turns[_indexed].Value] = _turns[_indexed].At; }
            return _turnOf.GetValueOrDefault(value);
        }

        /// <summary>The first turn at which <paramref name="variable"/> was read as it is, or the last one, or null when it was not
        /// read.</summary>
        internal Turn? TurnOf(Symbol variable, bool last)
        {
            bool Reads((CExpr Value, Turn At) turn) => turn.Value is VarRef read && ReferenceEquals(read.Sym, variable);
            return (last ? _turns.FindLast(Reads) : _turns.Find(Reads)).At;
        }

        /// <summary><paramref name="copy"/> stands for <paramref name="value"/>, and is evaluated when that is.</summary>
        internal void Copy(CExpr value, CExpr copy)
        {
            if (TurnOf(value) is { } turn) { _turnOf[copy] = turn; }
        }

        /// <summary>The turn of what was evaluated last, or <see cref="Start"/> when nothing was.</summary>
        internal Turn LastTurn => _turns.Count > 0 ? _turns[^1].At : Start;

        /// <summary>Put <paramref name="statements"/> right behind what is evaluated at <paramref name="turn"/>, ahead of every
        /// operand that comes after it. What reads the temp that they fill, <paramref name="filled"/>, has its turn right behind
        /// them.</summary>
        internal void InsertBehind(Turn turn, IReadOnlyList<CStmt> statements, CExpr? filled = null)
        {
            _statements.InsertRange(turn.After, statements);
            for (var later = turn.Order + 1; later < _turns.Count; later++) { _turns[later].At.After += statements.Count; }
            if (filled is null) { return; }
            TurnOf(filled);
            for (var later = turn.Order + 1; later < _turns.Count; later++) { _turns[later].At.Order++; }
            var at = new Turn { Order = turn.Order + 1, After = turn.After + statements.Count };
            _turns.Insert(at.Order, (filled, at));
            _turnOf[filled] = at;
            _indexed++;
            if (at.Order < _looked) { _looked++; }
        }
    }

    /// <summary>Lower an array of which the elements are read one by one (<see cref="ElementsOf"/>), at <paramref name="sink"/> if that is
    /// given. A literal is no object there, only its elements.</summary>
    private CExpr LowerSpliced(Item item, CType? sink)
    {
        var (buffer, before, memory) = (_hoist, _hoist?.Size ?? default, OpenMemory());
        var value = sink is null ? LowerExprCore(item) : LowerAtSink(item, sink);
        if (value is not StackArray literal || buffer is null) { return Run(memory, buffer, before, AtItsTurn(buffer, before, value)); }
        if (buffer.Count > before.Statements) { value = InOrder(value); }
        buffer.Evaluate(new DefaultLit { Type = literal.Type });   // its place among the others
        return value;
    }

    /// <summary>An operand, just lowered to <paramref name="value"/> while <paramref name="buffer"/> was of size
    /// <paramref name="before"/> when its lowering began: in order, if it added any statements, and noted as evaluated
    /// now.</summary>
    private CExpr AtItsTurn(HoistBuffer? buffer, (int Statements, int Operands) before, CExpr value)
    {
        if (buffer is null) { return value; }
        // An object without a name gets its storage and its value by a statement ahead of the one at hand.
        if (before.Operands > 0 && UnnamedObjectIn(buffer, value) is { } unnamed && ShowsAhead(buffer, before.Operands, unnamed))
        {
            var held = Held(buffer, unnamed) ?? unnamed;
            CExpr WithHeld(CExpr node, OperandUse use) => ReferenceEquals(node, unnamed) ? held : ExprOperands.Map(node, use, WithHeld);
            value = WithHeld(value, OperandUse.Value);
        }
        if (buffer.Count > before.Statements)
        {
            value = InOrder(value);
            NoteTemps(buffer, value, OperandUse.Value);
        }
        buffer.Evaluate(value);
        return value;
    }

    /// <summary>Whether one of the first <paramref name="count"/> operands can tell that <paramref name="later"/> is evaluated ahead of
    /// them.</summary>
    private bool ShowsAhead(HoistBuffer buffer, int count, CExpr later)
    {
        if (HasEffect(later)) { return buffer.Doing(count).Any() || buffer.First(count).Any(earlier => MayChange(earlier, [new ExprStmt(later)])); }
        return ExprOperands.Any(later, node => ExprOperands.IsPlace(node) && !IsSettled(node))
            && buffer.Doing(count).Any(earlier => MayChange(later, [new ExprStmt(earlier)]));
    }

    /// <summary>The value in <paramref name="value"/>, which was just lowered, that has to lie in memory but is no variable: an array
    /// literal, a returned struct of which an array is wanted, or what the address of a value points at. Null when there is
    /// none.</summary>
    private static CExpr? UnnamedObjectIn(HoistBuffer buffer, CExpr value) => buffer.TurnOf(value) is not null ? null : value switch
    {
        StackArray => value,
        Paren p => UnnamedObjectIn(buffer, p.Inner),
        Cast c => UnnamedObjectIn(buffer, c.Operand),
        SliceNew s => UnnamedObjectIn(buffer, s.Ptr),
        Unary { Op: UnOp.AddrOf, Operand: StackArray literal } => UnnamedObjectIn(buffer, literal),
        Unary { Op: UnOp.AddrOf, Operand: var operand } when !ExprOperands.NamesObject(operand) => operand,
        _ => WholeOfPart(value),
    };

    /// <summary>The struct or the tuple without a name that the array <paramref name="value"/> lies in, or null.</summary>
    private static CExpr? WholeOfPart(CExpr value) => value switch
    {
        Member { Arrow: false, Type.Unqualified: CType.Array, Base: var whole } when !ExprOperands.NamesObject(whole) => whole,
        TupleIndex { Type.Unqualified: CType.Array, Tuple: var whole } when !ExprOperands.NamesObject(whole) => whole,
        _ => null,
    };

    /// <summary>A temp that holds what <paramref name="value"/> gives at its turn, or null when that is a constant.</summary>
    private CExpr? Held(HoistBuffer buffer, CExpr value) => TurnIn(buffer, value, OperandUse.Value) is { } turn
        ? Hold(buffer, buffer.TurnOf(value) is null ? InOrder(buffer, value, OperandUse.Value, turn) : value, turn) : null;

    /// <summary>The temps that <paramref name="node"/>, evaluated now, reads and that are no operands of their own are there from
    /// now on.</summary>
    private void NoteTemps(HoistBuffer buffer, CExpr node, OperandUse use)
    {
        if (buffer.TurnOf(node) is not null) { return; }
        if (node is VarRef { Sym: var temp })
        {
            if (!IsVariable(temp)) { buffer.Evaluate(node); }
            return;
        }
        ExprOperands.Map(node, use, (operand, operandUse) =>
        {
            NoteTemps(buffer, operand, operandUse);
            return operand;
        });
    }

    /// <summary>What <paramref name="tree"/> gives when it is evaluated here, behind the statements hoisted so far, with each of
    /// its operands evaluated at its own turn.</summary>
    private CExpr InOrder(CExpr tree, OperandUse use = OperandUse.Value) => _hoist is { Count: > 0 } buffer ? InOrder(buffer, tree, use, null) : tree;

    /// <summary><see cref="InOrder(CExpr, OperandUse)"/> for a tree that is evaluated at <paramref name="turn"/>, or now when that
    /// is null.</summary>
    private CExpr InOrder(HoistBuffer buffer, CExpr tree, OperandUse use, Turn? turn)
    {
        int Behind() => turn?.After ?? buffer.Count;
        List<(CExpr Operand, Turn Turn)>? early = null;
        Look(tree, use);
        if (early is null) { return tree; }
        // The last one first: then all that runs between an operand and the tree is there when the operand's turn comes.
        var held = new Dictionary<CExpr, CExpr>(ReferenceEqualityComparer.Instance);
        foreach (var (operand, at) in early.OrderByDescending(e => e.Turn.Order))
        {
            if (!held.ContainsKey(operand)) { held[operand] = HeldFrom(buffer, operand, at, Behind); }
        }
        return Rebuilt(tree, use);

        void Look(CExpr node, OperandUse nodeUse) => ExprOperands.Map(node, nodeUse, (operand, operandUse) =>
        {
            switch (Consider(operand, operandUse, out var at))
            {
                case Standing.Early when at is not null: (early ??= []).Add((operand, at)); break;
                case Standing.Within: Look(operand, operandUse); break;
            }
            return operand;
        });

        CExpr Rebuilt(CExpr node, OperandUse nodeUse) => ExprOperands.Map(node, nodeUse, (operand, operandUse) =>
            Consider(operand, operandUse, out _) switch
            {
                Standing.Early => held[operand],
                Standing.Within => Rebuilt(operand, operandUse),
                _ => operand,
            });

        // Whether an operand is evaluated with the tree, before it, or in part before it.
        Standing Consider(CExpr operand, OperandUse operandUse, out Turn? at)
        {
            at = null;
            if (operandUse is OperandUse.Maybe) { return Standing.With; }
            if (operandUse is OperandUse.Place && ExprOperands.IsPlace(operand) && PointerHeldBy(operand) is null) { return Standing.Within; }
            at = TurnIn(buffer, operand, operandUse);
            if (at is null) { return Standing.With; }
            if (at.After >= Behind()) { return buffer.TurnOf(operand) is null ? Standing.Within : Standing.With; }
            return IsNoValueByItself(buffer, operand) ? Standing.Within : Standing.Early;
        }
    }

    /// <summary>How an operand stands to the tree it is in: evaluated with it, evaluated before it, or made of parts that each
    /// stand for themselves.</summary>
    private enum Standing { With, Early, Within }

    /// <summary>What stands for <paramref name="operand"/>, evaluated at <paramref name="turn"/>, behind the statements that
    /// <paramref name="behind"/> counts: the operand itself when those between leave it as it is, else a temp that holds
    /// it.</summary>
    private CExpr HeldFrom(HoistBuffer buffer, CExpr operand, Turn turn, System.Func<int> behind)
    {
        var pointer = operand.Type.Unqualified is CType.Array ? PointerHeldBy(operand) : null;
        var value = pointer ?? operand;
        if (buffer.TurnOf(operand) is null) { value = InOrder(buffer, value, OperandUse.Value, turn); }
        var between = buffer.Skip(turn.After).Take(behind() - turn.After).ToList();
        if (!HasEffect(value) && !MayChange(value, between)) { return pointer is null ? value : operand; }
        var held = Hold(buffer, value, turn);
        return pointer is null ? held : Retyped(buffer, held, operand.Type);
    }

    /// <summary><paramref name="held"/> read as a <paramref name="type"/>: a pointer to an array as the array it points at.</summary>
    private static CExpr Retyped(HoistBuffer buffer, CExpr held, CType type)
    {
        var read = held with { Type = type };
        buffer.Copy(held, read);
        return read;
    }

    /// <summary>Hold <paramref name="value"/> in a temp from <paramref name="turn"/> on, at which it is evaluated, and return what
    /// reads the temp. An array that is somebody's storage is copied: the temp is not to change with it. One in a returned
    /// struct or tuple is nobody's, so the temp holds that.</summary>
    private CExpr Hold(HoistBuffer buffer, CExpr value, Turn turn)
    {
        if (WholeOfPart(value) is { } whole)
        {
            var (fillWhole, held) = Temporary(whole);
            buffer.InsertBehind(turn, fillWhole, held);
            var part = ExprOperands.Map(value, OperandUse.Value, (operand, _) => ReferenceEquals(operand, whole) ? held : operand);
            buffer.Copy(held, part);
            return part;
        }
        if (value.Type.Unqualified is CType.Array { Count: not null } array && IsArrayLvalue(value) && StringArrayType(value) is null)
        {
            var copy = new List<CStmt>();
            var held = ArrayValueCopy(value, array, copy);
            buffer.InsertBehind(turn, copy, held);
            return held;
        }
        var (fill, temp) = Temporary(value);
        buffer.InsertBehind(turn, fill, temp);
        return temp;
    }

    /// <summary>The turn at which <paramref name="node"/> is evaluated: its own, else that of its last operand, or null when it has
    /// none, as a constant has. A variable that a retyped node reads was read when the node it is a copy of was. What keeps its
    /// value, as a temp does, can be read from the first time on.</summary>
    private Turn? TurnIn(HoistBuffer buffer, CExpr node, OperandUse use)
    {
        if (buffer.TurnOf(node) is { } own) { return own; }
        if (node is VarRef { Sym: var variable }) { return buffer.TurnOf(variable, last: IsVariable(variable)); }
        Turn? last = null;
        ExprOperands.Map(node, use, (operand, operandUse) =>
        {
            if (operandUse is not OperandUse.Maybe && TurnIn(buffer, operand, operandUse) is { } turn && (last is null || turn.Order > last.Order)) { last = turn; }
            return operand;
        });
        return last;
    }

    /// <summary>Whether a node that is no operand of its own cannot be held as it is, but its parts can: the elements that a
    /// struct literal gives an array field or a literal another one, and an element read out of an array that is the operand
    /// (<c>.{ row, other }</c> reads the elements of <c>row</c>).</summary>
    private static bool IsNoValueByItself(HoistBuffer buffer, CExpr node) => buffer.TurnOf(node) is null
        && node is ArrayValue or StackArray or DotCC.Ir.Index { Base.Type.Unqualified: CType.Array } or Paren;

    /// <summary>The variable or field of type <c>*[N]T</c> that <paramref name="place"/> reads, typed as the pointer it is, when
    /// lowering retyped it to the array that it points at; null for any other expression.</summary>
    private CExpr? PointerHeldBy(CExpr place) => PointedArrayPointee(place) is { } pointee ? place with { Type = new CType.Pointer(pointee) } : null;

    /// <summary>True for a variable that a zig statement can store to: a <c>var</c>, or a global that is no constant of this
    /// module. What the compiler declares, a parameter and a capture keep the value they are given.</summary>
    private bool IsVariable(Symbol s) => s.Kind == SymKind.Var && (s.IsGlobal ? !IsConstBinding(s) : _variables.ContainsKey(s));

    /// <summary>The locals that <c>var</c> declares, each with the number of loops it is declared in.</summary>
    private readonly Dictionary<Symbol, int> _variables = new(ReferenceEqualityComparer.Instance);

    /// <summary>The number of loops around the point being lowered.</summary>
    private int LoopDepth => _loopBreakTargets.Count + _loopValues.Count + _switchContinueTargets.Count;

    /// <summary>Whether only a store that names it can change the local <paramref name="s"/>: a number, a pointer or a slice whose
    /// address nothing has taken. In a loop that it is declared outside of, what comes later may have.</summary>
    private bool IsOutOfReach(Symbol s) => !s.AddressTaken && _variables.TryGetValue(s, out var depth) && depth == LoopDepth
        && s.Type.Unqualified is CType.Prim or CType.Enum or CType.Pointer or CType.Slice;

    /// <summary>Whether evaluating <paramref name="e"/> can do anything besides giving a value: store, allocate, call a function,
    /// or leave the one at hand.</summary>
    private static bool HasEffect(CExpr e) => ExprOperands.Any(e, node => node is ZigTry || MayStore(node));

    /// <summary>Whether <paramref name="node"/>, apart from its operands, may store anything: a call may, but not one of a
    /// runtime helper that computes a value from its arguments.</summary>
    private static bool MayStore(CExpr node) => node switch
    {
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } or Assign or IndirectCall or ZigMemCall or ZigListCall or VaArgGet
            or AllocCall or FreeCall or CreateCall or DestroyCall or ReallocCall or ResizeCall or RemapCall => true,
        Call { CalleeSym: null, Callee: var helper } => !(helper.StartsWith("ZigMath.", System.StringComparison.Ordinal)
            || helper.StartsWith("ZigVec.", System.StringComparison.Ordinal) && helper is not "ZigVec.Store"
            || helper.StartsWith("System.Runtime.Intrinsics.", System.StringComparison.Ordinal)
            || helper is "System.Math.Min" or "System.Numerics.BitOperations.PopCount" or "ErrUnion.OrError" or "ErrUnion.Const"
                or "Alignment.fromByteUnits" or "ZigAlloc.CHeap" or "ZigAlloc.FbaAllocator" or "__zigErrorName" or "ZigMem.ErrorPayload"),
        Call => true,
        _ => false,
    };

    /// <summary>Could running <paramref name="between"/> change what <paramref name="value"/> gives?</summary>
    private bool MayChange(CExpr value, IReadOnlyList<CStmt> between, OperandUse use = OperandUse.Value)
    {
        if (between.Count == 0) { return false; }
        if (ExprOperands.IsPlace(value))
        {
            if (use is not OperandUse.Place) { if (MayStoreTo(value, between)) { return true; } }
            else if (PointerHeldBy(value) is { } pointer) { return MayChange(pointer, between); }
        }
        // A vector is loaded from memory by its address.
        else if (value is Call { Callee: var helper } && helper.StartsWith("ZigVec.Load", System.StringComparison.Ordinal)) { return true; }
        var changes = false;
        ExprOperands.Map(value, use, (operand, operandUse) =>
        {
            changes = changes || MayChange(operand, between, operandUse);
            return operand;
        });
        return changes;
    }

    /// <summary>The base of <c>x[i]</c> or <c>x[a..b]</c>, whose bounds were lowered since. zig takes it by reference, so a slice or a
    /// pointer that is held in a variable, a field or an element is read out of it now: it is the one that the bounds leave
    /// there. A bound that may store there itself is held in a temp first.</summary>
    private CExpr ReadAfter(CExpr held, ref CExpr low, ref CExpr? high)
    {
        if (_hoist is not { } buffer || held.Type.Unqualified is CType.Array && PointerHeldBy(held) is null || !ExprOperands.IsPlace(held)) { return held; }
        var pointer = PointerHeldBy(held) ?? held;
        if (IsSettled(pointer)) { return held; }
        if (HasEffect(low) && MayStoreTo(pointer, [new ExprStmt(low)])) { low = Hold(buffer, low, TurnIn(buffer, low, OperandUse.Value) ?? buffer.LastTurn); }
        if (high is not null && HasEffect(high) && MayStoreTo(pointer, [new ExprStmt(high)])) { high = Hold(buffer, high, TurnIn(buffer, high, OperandUse.Value) ?? buffer.LastTurn); }
        if (buffer.TurnOf(held) is { } turn && turn.After == buffer.Count) { return held; }
        var read = InOrder(buffer, pointer, OperandUse.Place, null);
        read = ReferenceEquals(read, pointer) ? held with { } : read with { Type = held.Type };
        buffer.Evaluate(read);
        return read;
    }

    /// <summary>Whether nothing can store to <paramref name="place"/>: it is, or is in, a variable that keeps its value.</summary>
    private bool IsSettled(CExpr place) => OwnVariable(place) is { } variable && !IsVariable(variable);

    /// <summary>What stands for <paramref name="operand"/>, lowered for the statement at hand, when it is read here, behind the
    /// statements hoisted since.</summary>
    private CExpr ReadHere(CExpr operand)
        => _hoist is { } buffer && TurnIn(buffer, operand, OperandUse.Value) is { } turn && turn.After < buffer.Count
            ? HeldFrom(buffer, operand, turn, () => buffer.Count) : operand;

    /// <summary>What <paramref name="value"/> gives, to be read as often as its reader likes: itself when it is a pure reread and
    /// <paramref name="later"/>, evaluated between two of the reads, leaves it alone, else a temp that holds it from its turn
    /// on.</summary>
    private CExpr Rereadable(string what, CExpr value, CExpr? later = null)
    {
        if (!HasEffect(value) && (later is null || !HasEffect(later) || !MayChange(value, [new ExprStmt(later)]))) { return value; }
        return Held(RequireHoistable(what), value) ?? HoistLowered(what, [], value);
    }

    /// <summary>A place to be named twice, which is to evaluate what leads there once: a part with an effect is held in a temp, and
    /// so is one that <paramref name="later"/> may change, when that is evaluated in between.</summary>
    private CExpr Renameable(string what, CExpr place, CExpr? later = null)
    {
        if (PointerHeldBy(place) is { } pointer)
        {
            _hoist?.Copy(place, pointer);
            return Rereadable(what, pointer, later) is var held && _hoist is { } buffer && !ReferenceEquals(held, pointer) ? Retyped(buffer, held, place.Type) : place;
        }
        var named = ExprOperands.Map(place, OperandUse.Place, (part, use) =>
            use is OperandUse.Place && ExprOperands.IsPlace(part) ? Renameable(what, part, later) : Rereadable(what, part, later));
        if (!ReferenceEquals(named, place)) { _hoist?.Copy(place, named); }
        return named;
    }

    /// <summary><c>target op= value</c>, both lowered, the target first. zig reads the target before it evaluates the value, so
    /// one that the value's statements may change is held in a temp, and the operator takes that.</summary>
    private CExpr CompoundStore(BinOp op, CExpr target, CExpr value)
    {
        if (_hoist is { } buffer && buffer.TurnOf(target) is { } turn && turn.After < buffer.Count)
        {
            target = InOrder(target, OperandUse.Place);
            if (MayChange(target, [.. buffer.Skip(turn.After)]))
            {
                return new Assign(null, target, Computed(op, Hold(buffer, target, turn), value, target.Type)) { Type = target.Type };
            }
        }
        return new Assign(op, target, value) { Type = target.Type };
    }

    /// <summary>What <c>a op= b</c> stores, for an <paramref name="a"/> of type <paramref name="type"/> and a
    /// <paramref name="b"/> at it.</summary>
    private CExpr Computed(BinOp op, CExpr a, CExpr b, CType type) => TryVectorBinary(op, a, b)
        ?? (IntegerTypeOf(type) is { } integer ? IntegerOp(op, a, b, integer, wraps: true) : new Binary(op, a, b) { Type = type.Unqualified });

    /// <summary>An array is handed on by its address, to a function as to a field of a literal. So one among
    /// <paramref name="operands"/> that a later of them may store to is copied at its turn. The elements that a literal gives an
    /// array field are evaluated behind the fields that are no arrays, so where that shows, they are held as well.</summary>
    private void CopyBeforeLater(string what, IList<CExpr> operands, System.Func<int, bool> takesValue)
    {
        // The rows of a table are literals all, of which none is among those others.
        var others = Enumerable.Range(0, operands.Count).Where(i => operands[i] is not ArrayValue).ToList();
        for (var i = 0; i < operands.Count - 1; i++)
        {
            var operand = operands[i];
            if (operand.Type.Unqualified is not CType.Array { Count: not null } || !takesValue(i)) { continue; }
            var later = others.SkipWhile(other => other <= i).Select(other => operands[other]);
            if (operand is ArrayValue literal)
            {
                // One of size zero is among those others.
                if (others.Count == 0 || _ir.IsZeroSize(operand.Type) || !later.Any(other => OrderShows(literal, other))) { continue; }
                operand = new StackArray(literal.Element, literal.Elems) { Type = operand.Type };
            }
            else if (!IsArrayLvalue(operand) || !operands.Skip(i + 1).Any(other => HasEffect(other) && MayStoreTo(operand, [new ExprStmt(other)]))) { continue; }
            var buffer = RequireHoistable(what);
            operands[i] = Hold(buffer, operand, TurnIn(buffer, operand, OperandUse.Value) ?? buffer.Start);
        }
    }

    /// <summary>Whether it matters which of two expressions is evaluated first.</summary>
    private bool OrderShows(CExpr a, CExpr b) => HasEffect(a) && HasEffect(b)
        || HasEffect(a) && MayChange(b, [new ExprStmt(a)]) || HasEffect(b) && MayChange(a, [new ExprStmt(b)]);
}
