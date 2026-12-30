#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Expressions, control flow: value <c>if</c>/<c>switch</c>, labeled blocks and <c>orelse</c>/<c>catch</c>.
/// One concern of the <see cref="ZigLowering"/> binder; class doc + shared state live
/// in the main file.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Lowers value-position control flow: empty switch, parenthesized constructs, <c>if</c>, <c>switch</c>, labeled blocks, <c>orelse</c>/<c>catch</c> and the rejected jumps.</summary>
    private CExpr LowerControlFlowExpr(Item expr)
    {
        switch (expr.Content)
        {
            // A switch with no prongs (std's unicode.zig, over an empty error set) has no value to reach: it is `unreachable`.
            case Zig.SwitchExprEmpty empty: return LowerEmptySwitch(empty);
            case Zig.Grouped g:
            {
                // A parenthesized value-position control-flow construct — `( if … )` / `( switch … )` /
                // `( blk: {…} )` / `( while/for … else … )` — used in a SUB-expression (Phase B of the
                // ANF milestone). The sink is unknown here (see LowerExprSink for one), so the
                // temp type is what the branch/break values meet at.
                if (IsValueControlFlowStmt(g.Arg1) || IsLabeledValue(g.Arg1)) { return HoistChoice(g.Arg1, null); }
                var inner = LowerExpr(g.Arg1);
                return new Paren(inner) { Type = inner.Type };
            }

            // A value `if` with one arm that returns or jumps (`if (c) return v else w`, `x else break`): the jump hoists
            // ahead of the statement, and the expression is the other arm's value.
            case Zig.IfElseExpr { Arg4: null, Arg7: null } ir when ir.Arg5.Content is Zig.ReturnExpr { Arg1: { } thenReturned }:
                return LowerIfReturnThen(ir.Arg2, thenReturned, ir.Arg8, null);
            case Zig.IfElseExpr { Arg4: null, Arg7: null } er when er.Arg8.Content is Zig.ReturnExpr { Arg1: { } elseReturned }:
                return LowerIfElseReturn(er.Arg2, er.Arg5, elseReturned, null);
            case Zig.IfElseExpr { Arg4: null, Arg7: null } tj when IsJumpArm(tj.Arg5):
                return LowerIfEarlyJump(tj.Arg2, jumpOnTrue: true, tj.Arg5, tj.Arg8, null);
            case Zig.IfElseExpr { Arg4: null, Arg7: null } ej when IsJumpArm(ej.Arg8):
                return LowerIfEarlyJump(ej.Arg2, jumpOnTrue: false, ej.Arg8, ej.Arg5, null);
            // if (cond) a else b  — the if-EXPRESSION, lowered to a ternary. Both
            // branches are RhsExpr; the backend renders the condition as a bool.
            case Zig.IfElseExpr { Arg4: null, Arg7: null } e:
            {
                // A comptime condition (a TYPE comparison `Result == Accumulate` in std.fmt.parseIntWithSign,
                // a comptime tag) selects its arm at lowering time, as a statement `if`'s does: the other arm
                // may not even lower (it may name a value only the taken arm's types admit).
                if (TryFoldComptimeCondition(e.Arg2) is { } taken) { return LowerExpr(taken ? e.Arg5 : e.Arg8); }
                // The condition first, as zig evaluates it; each arm under its own hoist buffer (task #203).
                var ifCond = LowerExpr(e.Arg2);
                if (KnownUnderComptime(ifCond) is LitBool { Value: var holds }) { return LowerExpr(holds ? e.Arg5 : e.Arg8); }
                var (then, thenPre) = LowerArmIsolated(() => LowerExpr(e.Arg5));
                var (otherwise, elsePre) = LowerArmIsolated(() => LowerExpr(e.Arg8));
                var peer = PeerOfArms((e.Arg5, then), (e.Arg8, otherwise));
                return thenPre.Count > 0 || elsePre.Count > 0
                    ? HoistedValueIf(ifCond, then, thenPre, otherwise, elsePre, peer)
                    : new CondExpr(ifCond, AtPeerType(then, peer), AtPeerType(otherwise, peer)) { Type = peer };
            }
            // Value-position captured `if` — `if (opt) |x| thenE else elseE` (S4a). The payload binds
            // `x` in the then-branch, so a pure ternary can't express it; it hoists (ANF) to a result
            // temp assigned by a real `if`. See LowerIfCaptureExpr.
            case Zig.IfElseExpr ec:
                return LowerIfCaptureExprOf(ec, null);
            // A switch EXPRESSION reached with no result-location type (e.g. `x = switch(y){…}`
            // where the LHS type still flows in via LowerExprSink, or an inferred `const`). The
            // sink-carrying path is in LowerExprSink; here the arm types are inferred.
            case Zig.SwitchExpr s:         return LowerSwitchExpr(s.Arg2, s.Arg5, null);

            // A labeled value-block in a pure-expression position (an if/switch-expression arm, a
            // binary sub-operand) — it produces a value via statements, which a C# expression can't
            // host, so it's supported only as a full `=` / `return` / assignment RHS (intercepted in
            // DeclOf / LowerReturn / StmtAssign before reaching here). A clear deferred error.
            case Zig.LabeledBlock or Zig.LabeledSwitch or Zig.WhileValue or Zig.ForValue or Zig.InlineForValue or Zig.LabeledLoopExpr when _hoist is not null:
                return HoistChoice(expr, null);
            case Zig.LabeledBlock or Zig.LabeledSwitch:
                throw new IrUnsupportedException(
                    $"a labeled value-block (`{Tok(expr.Content is Zig.LabeledBlock lbl ? lbl.Arg0 : ((Zig.LabeledSwitch)expr.Content).Arg0)}: {{ … }}`) is supported only as a full initializer, " +
                    "`return`, or assignment right-hand side (including as a value-position if/switch branch there, " +
                    "Milestone Y part 1) — not inside a sub-expression yet");

            // `a orelse b`. A value optional → C#'s `??` (single-eval LHS, lazy RHS) via
            // NullCoalesce. An optional POINTER (to data or to a function) → `a != null ? a : b` (C# `??` doesn't apply
            // to pointers); the LHS is named twice there, so a non-trivial (side-effecting)
            // left operand is rejected rather than silently double-evaluated. `orelse return`
            // (a noreturn RHS) isn't expressible in the grammar yet — that's Milestone B2.
            // A control-flow `orelse` / `catch` (its fallback is noreturn): see LowerControlFlowFallbackExpr.
            case Zig.OrElse or Zig.CatchOp or Zig.CatchCapture when IsControlFlowFallback(expr, out _, out _, out _, out _):
                return LowerControlFlowFallbackExpr(expr);
            case Zig.OrElse o: return LowerOrElse(o, null);

            // `a catch b` — the error union's payload on success, else the fallback `b` (no
            // propagation). A simple, side-effect-free `b` keeps the eager `ErrUnion.Catch(a, b)`
            // (C# evaluates `b` before the call, which is observationally identical to Zig's lazy
            // form only when `b` has no side effects). A side-effecting `b` (Milestone N, part 3)
            // needs a LAZY lowering that runs `b` only on error, which requires a statement context
            // (a `const`/`var` initializer — see DeclOf / LowerCatchValue); in a sub-expression
            // position only the eager form is available.
            // It is lowered ONCE: a simple fallback stays an expression (the union call counts as a side effect), a
            // side-effecting one hoists its statements to a temp before the enclosing statement (the ANF pass).
            // `a catch |e| b` (Milestone N, part 3) binds the error to `e` for the fallback, which is a statement, so it
            // always hoists.
            case Zig.CatchOp or Zig.CatchCapture: return LowerCatchExpr(expr, null);

            // `a catch return [x]` / `a orelse return [x]` (control-flow fallback) — the `return` is a
            // statement. In a full-RHS position DeclOf/LowerStmt handle it; in a SUB-expression it is
            // hoisted to a temp before the enclosing statement (ANF): the conditional `return` and the
            // payload capture become buffer statements, and the construct evaluates to the payload temp.
            // The statement-shaped arms (road-to-zig-std) — `orelse break`, `catch |err| switch (err) {…}`,
            // `orelse { …; return; }` — take exactly the same hoist: a conditional arm, then the payload.
            case Zig.OrElseArm or Zig.CatchArm or Zig.CatchCaptureArm:
                return LowerControlFlowFallbackExpr(expr);
            // A jump in a position no construct above gives it (`f(return 1)`, `x + break`): zig accepts it, as a noreturn
            // operand, but nothing would run after it, so dotcc has no lowering for it.
            case Zig.ReturnExpr or Zig.FbBreak or Zig.FbBreakLabel or Zig.FbBreakLabelValue or Zig.FbBreakValue
              or Zig.FbContinue or Zig.FbContinueLabel or Zig.FbContinueLabelValue:
                throw new IrUnsupportedException(
                    "zig: a `return` / `break` / `continue` is lowered as an `orelse` / `catch` fallback, an `if` arm or a statement, "
                    + "not as an operand here");

            default: throw new IrUnsupportedException("zig expression: " + (expr.Content?.GetType().Name ?? "null"));
        }
    }

    /// <summary>Lower <c>a orelse b</c> with a value fallback. The payload and the fallback are each brought to the type of the
    /// <paramref name="place"/> that the whole lands at; with none they meet at a type, as the arms of an <c>if</c> do
    /// (<see cref="TypeOfFallback"/>). The left operand is evaluated once, the fallback only when it is taken.</summary>
    private CExpr LowerOrElse(Zig.OrElse o, CType? place)
    {
        CExpr Fallback() => place is null ? LowerExpr(o.Arg2) : LowerExprSink(o.Arg2, place);
        if (o.Arg0.Content is Zig.NullLit) { return Fallback(); }
        var left = LowerExpr(o.Arg0);
        if (left.Type.Unqualified is CType.Optional && KnownUnderComptime(left) is { } atComptime)
        {
            left = new ComptimeFold(atComptime) { Type = left.Type, Resolved = atComptime };
        }
        // A comptime-known optional (`comptime st.nextArg(null) orelse @compileError(…)`, std.fmt): its
        // payload, or the fallback when it is null; an untaken fallback is never lowered.
        if (left is ComptimeFold { Resolved: { } known } && left.Type.Unqualified is CType.Optional)
        {
            if (known is not DefaultLit) { return known; }
            var taken = Fallback();
            // A literal beside a `?u8` is a `u8`, as it is where the fallback is not settled here.
            return place is null && taken is LitInt
                   && left.Type.Unqualified is CType.Optional { Inner: var held }
                   && held.Unqualified is CType.Prim { IsComptimeInt: false }
                ? new Cast(held, taken) { Type = held }
                : taken;
        }
        // A comptime-only `?comptime_int` call (`std.simd.suggestVectorLength(u8) orelse 0`) may already be its
        // folded value: a payload literal, or `null` as a default.
        var foldedOptional = left is ComptimeFold { Resolved: { } fk } ? fk : left;
        // The null is a `DefaultLit` of the optional type (a user `?comptime_int` function, task #149).
        if ((left.Type.Unqualified is not CType.Optional and not CType.Pointer || foldedOptional is DefaultLit)
            && foldedOptional is LitInt or DefaultLit or Cast { Operand: LitInt }
            && ReturnsOptionalComptimeInt(o.Arg0.Content is Zig.PreComptime lpc ? lpc.Arg1 : o.Arg0))
        {
            return foldedOptional is DefaultLit ? Fallback() : foldedOptional;
        }
        var optional = left.Type.Unqualified as CType.Optional;
        // `a orelse b orelse c` under a written `comptime`: the first two already gave a payload, which is the value.
        if (optional is null && WrittenComptime && UnwrapGrouped(o.Arg0).Content is Zig.OrElse) { return left; }
        if (optional is null && !IsNullablePointer(left.Type)) { throw new IrUnsupportedException("zig `orelse` requires an optional left operand"); }
        var payload = optional?.Inner ?? left.Type;
        // `opt orelse null` is `opt`, whose payload converts at a place that has one. C# converts one optional into another, but
        // not one that is a flag alone (a `?u0` at a `?u8`, GH #483), so that one goes on as any other fallback does.
        if (o.Arg2.Content is Zig.NullLit && (place is null || UnionPlace(place) is null && (place.Unqualified is CType.Optional || IsNullablePointer(place))))
        {
            if (place is null || SamePayload(left.Type, place)) { return left; }
            RejectOtherPayload(payload, place);
            if (optional is not null && !_ir.IsZeroSize(payload) && ConvertsInOptional(payload, PayloadOf(place))) { return new Cast(place, left) { Type = place }; }
        }
        // C#'s `??` reads an optional once. An optional pointer and an optional array are read twice (PresentOr), so one that
        // is not a pure reread (`get(1) orelse &fallback`, a call) is bound to a temp first where the statement can hoist it
        // (task #193). The fallback is lowered after, so any hoist of its own is sequenced behind the temp.
        var readsOnce = optional is not null && payload.Unqualified is not CType.Array;
        if (!readsOnce && !IsPureReread(left) && _hoist is not null) { left = HoistLowered("orelse", new List<CStmt>(), left); }
        // The fallback runs only when the left is null, so what it hoists stays with it (task #203).
        var (right, rightHoisted) = LowerArmIsolated(() => LowerFallback(o.Arg2, payload, place));
        var type = TypeOfFallback(payload, o.Arg2, right, place);
        // A plain fallback at an error union's place: the payload, which the caller wraps once.
        if (UnionPlace(type) is { } union && PlainFallback(right, payload, union) is { } plain) { (right, type) = (plain, payload); }
        if (readsOnce && rightHoisted.Count == 0)
        {
            // `opt orelse error.E` is an ERROR UNION (zig peer-resolves the payload with the error): the payload when
            // there is one, else the error. Lowered at the payload type instead, the error's flat CODE was the value
            // (std.fmt.parseFloat's `parseInfOrNan(…) orelse error.InvalidCharacter` returned 10.0 for "abc").
            if (o.Arg2.Content is Zig.ErrorLit error && type.Unqualified is CType.ErrorUnion { Payload: var success } && SamePayload(payload, success))
            {
                return new Call("ErrUnion.OrError", new List<CExpr> { left, LowerErrorLit(Tok(error.Arg2)) }) { Type = type };
            }
            if (UnionPlace(type) is null && ConvertsInOptional(payload, PayloadOf(type))) { return new NullCoalesce(left, AtPeerType(right, type)) { Type = type }; }
        }
        return PresentOr(left, right, rightHoisted, type);
    }

    /// <summary>Whether an optional's payload of type <paramref name="own"/> becomes one of type <paramref name="wanted"/>
    /// while it is still in the optional: it is one already, or C# converts the one optional into the other, as it does for
    /// numbers and slices.</summary>
    private static bool ConvertsInOptional(CType own, CType wanted) => SamePayload(own, wanted)
        || IsNumber(own) && IsNumber(wanted)
        || own.Unqualified is CType.Slice from && wanted.Unqualified is CType.Slice to && from.Element.SameLayout(to.Element);

    /// <summary>The value of the optional <paramref name="left"/> when it has one, else <paramref name="right"/>, each at
    /// <paramref name="type"/>. The left operand is read twice, so it is bound to a temp unless it is a pure reread; the right
    /// one, with the statements it hoisted, is evaluated only when it is taken.</summary>
    private CExpr PresentOr(CExpr left, CExpr right, List<CStmt> rightHoisted, CType type)
    {
        if (!IsPureReread(left)) { left = HoistLowered("orelse", new List<CStmt>(), left); }
        var optional = left.Type.Unqualified as CType.Optional;
        CExpr present = optional is null
            ? new Binary(BinOp.Ne, left, new NullPtr { Type = NullType }) { Type = CType.Int }
            : new Member(left, "HasValue", false) { Type = CType.Bool };
        // An optional that the whole stays is taken as it is.
        var some = optional is null ? UnwrappedAt(left, type)
            : type.Unqualified is CType.Optional { Inner: var payload } && SamePayload(optional.Inner, payload) ? left
            : UnwrappedAt(new Member(left, "Value", false) { Type = optional.Inner }, type);
        return rightHoisted.Count > 0
            ? HoistedValueIf(present, some, new List<CStmt>(), right, rightHoisted, type)
            : new CondExpr(present, some, AtPeerType(right, type)) { Type = type };
    }

    /// <summary>The payload that an <c>orelse</c> or a <c>catch</c> takes out of its operand, at the type of the whole.</summary>
    private CExpr UnwrappedAt(CExpr unwrapped, CType type) => UnionPlace(type) is { } place ? UnwrappedAtUnion(unwrapped, place) : AtPeerType(unwrapped, type);

    /// <summary>Lower <c>a catch b</c> or <c>a catch |e| b</c> with a value fallback as an expression, hoisting what has to run
    /// before the enclosing statement. <paramref name="place"/> is as for <see cref="LowerOrElse"/>.</summary>
    private CExpr LowerCatchExpr(Item expr, CType? place)
    {
        var (caught, capture, fallback, what) = expr.Content switch
        {
            Zig.CatchOp c => (c.Arg0, (string?)null, c.Arg2, "catch"),
            Zig.CatchCapture c => (c.Arg0, Tok(c.Arg3), c.Arg5, "catch |e|"),
            _ => throw new IrUnsupportedException("internal: not a catch: " + (expr.Content?.GetType().Name ?? "null")),
        };
        var (pre, value) = LowerCatchValue(caught, capture, fallback, place);
        return pre.Count == 0 && capture is null ? value : HoistLowered(what, pre, value);
    }
}
