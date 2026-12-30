#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Capture forms of <c>if</c>: <c>if (opt) |x|</c>, <c>if (err_union) |x| … else |e|</c>, pointer captures
/// <c>|*x|</c>, as statements and as values, and a comptime-known optional selecting its branch. One concern of the
/// <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Lower a captured <c>if</c> statement: <c>if (opt) |x|</c> over an optional, an optional pointer or an
    /// error union (with <c>else |e|</c>). <paramref name="byRef"/> is the by-ref form <c>if (opt) |*x|</c> (task #94):
    /// <c>x</c> points AT the payload in place (a value optional's <c>o.?</c>, an optional
    /// pointer's own slot), so the condition is used as the lvalue it names rather than copied.</summary>
    private CStmt LowerIfCapture(Item condItem, string capName, Item thenItem, Item? elseItem, string? errCapName,
        bool byRef = false, bool thenCaptured = true)
    {
        // Comptime fold (S4b): a captured `if` on a comptime-known optional (a `comptime x: ?T` seed)
        // selects the taken branch at lowering time. `null` → the else (empty if absent); a known payload
        // → the then with `x` bound to the literal. Only for the plain optional form (no `else |e|`).
        if (errCapName is null && TryComptimeOptionalCond(condItem, out var copt))
        {
            if (byRef)
            {
                throw new IrUnsupportedException(
                    "zig `if (opt) |*x|` over a comptime-known optional: a comptime value has no runtime payload to point at");
            }
            if (!copt.HasValue) { return elseItem is { } el ? LowerStmt(el) : new Seq(new List<CStmt>()); }
            using var symbolScope = EnterSymbolScope();
            BindFoldedCapture(capName, copt.Value, copt.Inner);
            var folded = LowerStmt(thenItem);
            symbolScope.Dispose();
            return folded;
        }

        return AfterOperand(condItem, cond => LowerIfCaptureOf(cond, condItem, capName, thenItem, elseItem, errCapName, byRef, thenCaptured));
    }

    /// <summary><see cref="LowerIfCapture"/> over its condition, lowered to <paramref name="cond"/>.</summary>
    private CStmt LowerIfCaptureOf(CExpr cond, Item condItem, string capName, Item thenItem, Item? elseItem, string? errCapName, bool byRef,
        bool thenCaptured)
    {
        if (!thenCaptured) { RejectIgnoredErrorPayload(cond.Type); }
        var ct = cond.Type.Unqualified;

        // Hoist a side-effecting condition to a single-eval temp (a bare var is already re-readable).
        var pre = new List<CStmt>();
        CExpr condRef;
        // By ref, the condition IS the storage the capture points into (`@field(init_values, tag)`), so a repeatable
        // lvalue is used as is, and any other is reached through its address, evaluated once (`list[next()].o`). What is no
        // place is a temporary, and the capture points into that.
        var isConst = byRef && IsReadOnly(condItem, cond);
        if (cond is VarRef || byRef && cond.IsLValue && IsRepeatableLValue(cond))
        {
            condRef = cond;
        }
        else if (byRef && cond.IsLValue && !IsTemporary(condItem) && !IsPartOfPicked(condItem, cond))
        {
            var place = AddressOfLValue(cond);
            var tmp = _symbols.Declare(new Symbol { Name = "__cap", Kind = SymKind.Var, Type = place.Type });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(tmp, place) }));
            condRef = new Unary(UnOp.Deref, new VarRef(tmp) { Type = place.Type, IsLValue = true }) { Type = cond.Type, IsLValue = true };
        }
        else
        {
            var tmp = _symbols.Declare(new Symbol { Name = "__cap", Kind = SymKind.Var, Type = cond.Type });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(tmp, cond) }));
            condRef = new VarRef(tmp) { Type = cond.Type, IsLValue = true };
        }

        CExpr test;
        CExpr payloadInit;
        CType payloadType;
        if (ct is CType.Optional opt)
        {
            if (errCapName is not null)
            {
                throw new IrUnsupportedException(
                    "zig `if (optional) |x| … else |e|`: an optional has no error to capture (use a plain `else`)");
            }
            test = new Member(condRef, "HasValue", false) { Type = CType.Bool };
            payloadInit = new Member(condRef, "Value", false) { Type = opt.Inner, IsLValue = true };
            payloadType = opt.Inner;
            if (byRef)
            {
                // Into a `const` optional, or one that a call returned, the capture is a `*const T` (a store through it is
                // rejected, task #95).
                payloadType = new CType.Pointer(isConst ? opt.Inner.WithQuals(TypeQual.Const) : opt.Inner);
                payloadInit = AddressOfLValue(payloadInit) with { Type = payloadType };
            }
        }
        else if (IsNullablePointer(ct))
        {
            if (errCapName is not null)
            {
                throw new IrUnsupportedException(
                    "zig `if (optional pointer) |x| … else |e|`: a pointer optional has no error to capture (use a plain `else`)");
            }
            test = condRef;        // a pointer condition tests non-null
            payloadInit = condRef; // the unwrapped pointer is the same value
            payloadType = cond.Type;
            if (byRef)
            {
                // `|*p|` of an optional pointer points at the pointer variable itself (a `*const` one when the variable is).
                payloadInit = AddressOfLValue(condRef);
                if (isConst) { payloadInit = payloadInit with { Type = new CType.Pointer(cond.Type.WithQuals(TypeQual.Const)) }; }
                payloadType = payloadInit.Type;
            }
        }
        else if (ct is CType.ErrorUnion && byRef)
        {
            throw new IrUnsupportedException("zig `if (error_union) |*x|`: a by-ref capture of an error union's payload is not modeled");
        }
        else if (ct is CType.ErrorUnion eu)
        {
            // Error union (Milestone M, part 3): bind the success payload to `x` in the then-branch,
            // the error to `e` (the runtime `ushort Code`) in the else-branch. We test `__cap.IsErr`
            // (a clean bool) and emit the ERROR branch as the C# `if`, success as `else` — so no `!`
            // is needed. NOTE: this is a value inspection (`.IsErr`), NOT `try`, so it never throws a
            // ZigErrorReturn — the error is handled HERE and does not propagate to the function's
            // boundary catch. The captured error binds as a `CType.ErrorSetType` of the union's set (rendered `ushort`, the
            // flat global code), so `e == error.Foo` compares codes (Milestone N) — what un-erased
            // the part-3 cut: a USED named `|e|` is now valid in both compilers.
            var errStmts = new List<CStmt>();
            using (EnterSymbolScope())
            {
                if (errCapName is not null && errCapName != "_")
                {
                    var errorType = ErrorOf(eu);
                    var errSym = DeclareCapture(errCapName, errorType);
                    errStmts.Add(new DeclStmt(new List<LocalDecl> { new(errSym, new Member(condRef, "Code", false) { Type = errorType }) }));
                }
                if (elseItem is not null) { errStmts.Add(LowerStmt(elseItem)); }
            }

            var okStmts = new List<CStmt>();
            using (EnterSymbolScope())
            {
                if (capName != "_")
                {
                    var okSym = DeclareCapture(capName, eu.Payload);
                    okStmts.Add(new DeclStmt(new List<LocalDecl> { new(okSym, new Member(condRef, "Value", false) { Type = eu.Payload }) }));
                }
                okStmts.Add(LowerStmt(thenItem));
            }

            var errTest = new Member(condRef, "IsErr", false) { Type = CType.Bool };
            CStmt euIf = new If(errTest, new Block(errStmts), new Block(okStmts));
            if (pre.Count > 0) { pre.Add(euIf); return new Block(pre); }
            return euIf;
        }
        else
        {
            throw new IrUnsupportedException(
                "zig `if (...) |x|` requires an optional (or error-union) condition");
        }

        // then-branch: bind the payload at the top, with `x` in scope while lowering the branch.
        var thenStmts = new List<CStmt>();
        using (EnterSymbolScope())
        {
            var capSym = capName == "_" ? null : DeclareCapture(capName, payloadType);
            thenStmts.Add(LowerStmt(thenItem));
            if (capSym is not null) { thenStmts.Insert(0, BindPayload(capSym, payloadInit, thenStmts)); }
        }
        var thenBlock = new Block(thenStmts);

        var elseStmt = elseItem is null ? null : LowerStmt(elseItem);

        CStmt ifStmt = new If(test, thenBlock, elseStmt);
        if (pre.Count > 0)
        {
            pre.Add(ifStmt);
            return new Block(pre);
        }
        return ifStmt;
    }
    /// <summary>Declare what a payload capture binds. zig assigns to none ("cannot assign to constant"), whether it holds the
    /// payload or the pointer to it.</summary>
    private Symbol DeclareCapture(string name, CType type)
    {
        var capture = _symbols.Declare(new Symbol { Name = name, Kind = SymKind.Var, Type = type });
        _zigConstBindings.Add(capture);
        return capture;
    }

    /// <summary><c>&amp;lvalue</c>, marking the variable at its root address-taken, as <c>&amp;x</c> in source does.</summary>
    private static CExpr AddressOfLValue(CExpr lvalue)
    {
        var root = lvalue;
        while (root is Member or TupleIndex) { root = root is Member m ? m.Base : ((TupleIndex)root).Tuple; }
        if (root is VarRef { Sym: { Kind: SymKind.Var or SymKind.Param } rootSym }) { rootSym.AddressTaken = true; }
        return new Unary(UnOp.AddrOf, lvalue) { Type = new CType.Pointer(lvalue.Type) };
    }
    /// <summary>Lower a VALUE-position captured <c>if</c> — <c>if (opt) |x| thenE else elseE</c> (S4a),
    /// the expression sibling of <see cref="LowerIfCapture"/>. A pure ternary can't bind the payload
    /// <c>x</c>, so this hoists (ANF): a result temp is declared before the enclosing statement and
    /// assigned by a real <c>if</c> whose then-branch binds <c>x = opt.Value</c> (or the unwrapped
    /// pointer). <c>else</c> is mandatory (the grammar requires it — a value is yielded on both paths).
    /// The optional / optional-pointer forms mirror <see cref="LowerIfCapture"/>; an error-union value
    /// <c>if</c> is a separate (later) shape. Like the value <c>IfExpr</c> ternary, the branch
    /// expressions are lowered as values (a side-effecting sub-expression that itself hoists would be a
    /// shared latent limitation — the common case is pure branches / a comptime-known optional).</summary>
    /// <summary>True when a captured-<c>if</c> condition is a comptime-known OPTIONAL — a bare identifier
    /// (optionally parenthesized) resolving to a <c>comptime x: ?T</c> generic seed in
    /// <see cref="_comptimeOptionalVars"/>. Yields the seed (<c>HasValue</c> / payload <c>Value</c> /
    /// <c>Inner</c> type) so <see cref="LowerIfCapture"/> / <see cref="LowerIfCaptureExpr"/> can fold to
    /// the taken branch at lowering time (road-to-zig-std S4b).</summary>
    /// <summary>True when a call's callee is declared to return <c>?comptime_int</c> (so the call is comptime by its
    /// type): a plain function, a generic's template, or a function of another module, by its return-type AST.</summary>
    private bool ReturnsOptionalComptimeInt(Item call)
    {
        // Answered from the callee's DECLARED return type where it is a generic template (the call itself may
        // already have folded to its payload literal).
        var calleeAst = call.Content switch
        {
            Zig.CallArgs { Arg2: not null } ca => ca.Arg0,
            Zig.CallArgs { Arg2: null } cn => cn.Arg0,
            _ => null,
        };
        if (calleeAst is not null && DeclaredReturnIsOptionalComptimeInt(calleeAst)) { return true; }
        var callee = call.Content switch
        {
            Zig.CallArgs { Arg2: not null } ca => ca.Arg0,
            Zig.CallArgs { Arg2: null } cn => cn.Arg0,
            _ => null,
        };
        if (callee is null) { return false; }
        CExpr lowered;
        using (EnterThrowawayHoist()) { lowered = LowerExpr(call); }
        // The lowered return type of a `?comptime_int` is `Int128?` (comptime_int is the interpreter's 128 bits).
        return lowered.Type?.Unqualified is CType.Optional { Inner: var inner } && inner.Unqualified == CType.Int128;
    }
    /// <summary>True when a callee names a generic whose declared return type is <c>?comptime_int</c>, found through a
    /// module path (<c>std.simd.suggestVectorLength</c>) or by bare name.</summary>
    private bool DeclaredReturnIsOptionalComptimeInt(Item callee)
    {
        (ZigLowering Owner, Symbol Sym)? decl = callee.Content switch
        {
            Zig.Field f when ResolveModulePath(f.Arg0)?.Lowering is { } module => module.ResolveExportedDecl(Tok(f.Arg2)),
            Zig.Ident id => _symbols.Resolve(Tok(id.Arg0)) is { } s ? (this, s) : null,
            _ => null,
        };
        return decl is { } d && d.Owner._genericFns.TryGetValue(d.Sym, out var g)
            && g.RetType.Content is Zig.TyOptional { Arg1: var inner } && IsComptimeIntType(inner);
    }
    private bool TryComptimeOptionalCond(Item condItem, out (bool HasValue, long Value, CType Inner) info)
    {
        info = default;
        var cur = condItem;
        while (cur.Content is Zig.Grouped g) { cur = g.Arg1; }
        // `f_attr.defaultValue(f_type)` over a comptime `field_attrs` entry (std.mem.zeroInit, task #162): checked before a
        // call is lowered below, since the receiver has no runtime value.
        if (TryFieldAttrDefaultValue(cur, out info)) { return true; }
        // `ptrInfo.sentinel()` over a folded `@typeInfo` pointer or array (std.json.static's innerParse, task #213).
        if (TryTypeInfoSentinel(cur, out info)) { return true; }
        // `if (comptime f()) |x|`: a comptime OPTIONAL value (the comptime engine's E2 runs the call now,
        // lowering its body on demand), so `x` is a comptime integer and the branch folds.
        // A call returning `?comptime_int` (`if (std.simd.suggestVectorLength(T)) |block_len|` in std.mem) is
        // comptime by its type, exactly as if it were spelled `comptime`.
        var comptimeByType = cur.Content is Zig.CallArgs && ReturnsOptionalComptimeInt(cur);
        if (cur.Content is Zig.PreComptime || comptimeByType)
        {
            CExpr inner;
            using (EnterThrowawayHoist()) { inner = LowerExpr(cur.Content is Zig.PreComptime pc ? pc.Arg1 : cur); }
            // A comptime-only `?comptime_int` call may already be its folded value: the payload literal itself.
            CType payload;
            if (inner.Type?.Unqualified is CType.Optional { Inner: var optionalPayload }) { payload = optionalPayload; }
            else if (comptimeByType && inner is LitInt or Cast { Operand: LitInt }) { payload = inner.Type ?? CType.Long; }
            else { return false; }
            // A `?comptime_int` payload is an untyped number: bind it as a plain `long` literal.
            if (payload.Unqualified == CType.Int128) { payload = CType.Long; }
            switch (_ir.ResolveComptimeFold(inner))
            {
                case DefaultLit:
                    info = (false, 0, payload);
                    return true;
                case { } lit when _ir.ConstEval(lit) is { } v:
                    info = (true, v, payload);
                    return true;
                default:
                    return false;
            }
        }
        return cur.Content is Zig.Ident id
            && _symbols.Resolve(Tok(id.Arg0)) is { } sym
            && _comptimeOptionalVars.TryGetValue(sym, out info);
    }
    /// <summary>Bind a folded captured-<c>if</c> payload <paramref name="capName"/> to its comptime
    /// literal for the taken then-branch (road-to-zig-std S4b). <c>_</c>
    /// binds nothing. The caller wraps this in a fresh scope.</summary>
    private void BindFoldedCapture(string capName, long value, CType inner)
    {
        if (capName == "_") { return; }
        _comptimeVars[_symbols.Declare(new Symbol { Name = capName, Kind = SymKind.Var, Type = inner })] = (value, inner);
    }
    /// <summary>A value-position <c>if (x) |v| a else [|e|] b</c> (<c>ifExprCapture</c>): its payloads read, then
    /// <see cref="LowerIfCaptureExpr"/>. A by-reference capture there is a loud cut.</summary>
    private CExpr LowerIfCaptureExprOf(Zig.IfElseExpr ec, CType? sink)
    {
        var (capture, byRef, _) = PayloadParts(ec.Arg4);
        if (byRef)
        {
            throw new IrUnsupportedException("zig value `if (x) |*v| …`: a by-reference capture in an `if` expression is not supported yet");
        }
        return LowerIfCaptureExpr(ec.Arg2, capture ?? "_", ec.Arg5, ec.Arg8, sink, PayloadParts(ec.Arg7).Name,
            thenCaptured: capture is not null);
    }
    /// <summary>zig's "error union payload is ignored": <c>if (eu) a else |e| b</c> with no then-capture is legal only over a
    /// <c>!void</c>; a payload must be captured, if only as <c>|_|</c>.</summary>
    private static void RejectIgnoredErrorPayload(CType condType)
    {
        if (condType.Unqualified is CType.ErrorUnion { Payload: var payload } && !payload.Unqualified.Equals(CType.Void))
        {
            throw new CompileException("zig: error union payload is ignored (capture it with `|_|`)");
        }
    }
    private CExpr LowerIfCaptureExpr(Item condItem, string capName, Item thenItem, Item elseItem, CType? sink = null,
        string? errCapName = null, bool thenCaptured = true)
    {
        // Comptime fold (S4b): if the condition is a comptime-known optional (a generic instance's
        // `comptime x: ?T` seed), select the taken branch NOW — no runtime test, no hoist. A comptime
        // `null` yields the else; a comptime-known payload yields the then with `x` bound to the literal.
        if (TryComptimeOptionalCond(condItem, out var copt))
        {
            if (!copt.HasValue) { return LowerFoldedBranch(elseItem, sink); }
            using var foldedScope = EnterSymbolScope();
            BindFoldedCapture(capName, copt.Value, copt.Inner);
            var folded = LowerFoldedBranch(thenItem, sink);
            foldedScope.Dispose();
            return folded;
        }

        var buf = RequireHoistable("value `if (opt) |x| … else …`");
        var cond = LowerExpr(condItem);
        if (!thenCaptured) { RejectIgnoredErrorPayload(cond.Type); }
        var ct = cond.Type.Unqualified;

        // Single-eval the condition (a bare var is already re-readable; anything else binds to a temp).
        CExpr condRef;
        if (cond is VarRef)
        {
            condRef = cond;
        }
        else
        {
            var ctmp = _symbols.Declare(new Symbol { Name = "__ifcapc" + _anfTempCounter++, Kind = SymKind.Var, Type = cond.Type });
            buf.Add(new DeclStmt(new List<LocalDecl> { new(ctmp, cond) }));
            condRef = new VarRef(ctmp) { Type = cond.Type, IsLValue = true };
        }

        CExpr test;
        CExpr payloadInit;
        CType payloadType;
        if (ct is CType.Optional opt)
        {
            test = new Member(condRef, "HasValue", false) { Type = CType.Bool };
            payloadInit = new Member(condRef, "Value", false) { Type = opt.Inner };
            payloadType = opt.Inner;
        }
        else if (IsNullablePointer(ct))
        {
            test = condRef;          // a pointer condition tests non-null
            payloadInit = condRef;   // the unwrapped pointer is the same value
            payloadType = cond.Type;
        }
        else if (ct is CType.ErrorUnion eu)
        {
            // An error union (`if (r.getSize()) |size| … else |_| …`): the success payload binds in the then arm, the
            // error code (as in the statement form) in the else arm. A value inspection, never a `try`.
            test = new Unary(UnOp.LogNot, new Member(condRef, "IsErr", false) { Type = CType.Bool }) { Type = CType.Bool };
            payloadInit = new Member(condRef, "Value", false) { Type = eu.Payload };
            payloadType = eu.Payload;
        }
        else
        {
            throw new IrUnsupportedException(
                "zig value-position `if (...) |x| ... else ...` requires an optional, optional-pointer or error-union condition");
        }
        if (errCapName is not null && ct is not CType.ErrorUnion)
        {
            throw new IrUnsupportedException("zig value `if (x) |v| … else |e| …`: only an error union has an error to capture");
        }

        // then-branch: bind the payload to `x`, then lower the then value (which may use `x`).
        var thenStmts = new List<CStmt>();
        using var thenScope = EnterSymbolScope();
        var capSym = capName == "_" ? null : DeclareCapture(capName, payloadType);
        var thenVal = LowerCaptureBranch(thenItem, sink, thenStmts);
        if (capSym is not null) { thenStmts.Insert(0, BindPayload(capSym, payloadInit, [.. thenStmts, new ExprStmt(thenVal)])); }
        thenScope.Dispose();

        var elseStmts = new List<CStmt>();
        using var elseScope = EnterSymbolScope();
        if (errCapName is not null && errCapName != "_")
        {
            var errorType = ct is CType.ErrorUnion failed ? ErrorOf(failed) : CType.ErrorSet;
            var errSym = _symbols.Declare(new Symbol { Name = errCapName, Kind = SymKind.Var, Type = errorType });
            elseStmts.Add(new DeclStmt(new List<LocalDecl> { new(errSym, new Member(condRef, "Code", false) { Type = errorType }) }));
        }
        var elseVal = LowerCaptureBranch(elseItem, sink, elseStmts);
        elseScope.Dispose();
        var resultType = sink ?? PeerOfArms((thenItem, thenVal), (elseItem, elseVal));

        // A result temp (declared before the statement), assigned by each branch of a real `if`.
        var resSym = _symbols.Declare(new Symbol { Name = "__ifcap" + _anfTempCounter++, Kind = SymKind.Var, Type = resultType });
        if (sink is null && AreStringLiterals(thenVal, elseVal)) { _stringLiteralSyms.Add(resSym); }
        buf.Add(ResultTempDecl(resSym, resultType, new DefaultLit { Type = resultType }));
        var resRef = new VarRef(resSym) { Type = resultType, IsLValue = true };
        thenStmts.Add(FillFromArm(resRef, thenVal, resultType));
        elseStmts.Add(FillFromArm(resRef, elseVal, resultType));
        buf.Add(new If(test, new Block(thenStmts), new Block(elseStmts)));
        return new VarRef(resSym) { Type = resultType };
    }
    /// <summary>The one arm that is left of a value-position capture <c>if</c> whose condition the compiler knows. It is the
    /// whole value, so what it hoists goes ahead of the statement.</summary>
    private CExpr LowerFoldedBranch(Item item, CType? sink) => IsLabeledValue(item) && _hoist is null
        ? throw new IrUnsupportedException("a labeled value block as a folded `if` arm needs a statement position")
        : IsLabeledValue(item) ? HoistChoice(item, sink)
        : sink is { } s ? LowerExprSink(item, s) : LowerExpr(item);

    /// <summary>One arm's value of a value-position capture <c>if</c>, at the result type when there is one. The statements that
    /// it needs (task #203; a labeled value block, <c>if (p.peek(0)) |b| init: { …; break :init .left; } else null</c>,
    /// std.fmt's Placeholder.parse) go to <paramref name="into"/>, ahead of the arm's assignment.</summary>
    private CExpr LowerCaptureBranch(Item item, CType? sink, List<CStmt> into)
    {
        if (!IsLabeledValue(item))
        {
            var (branchValue, branchHoisted) = LowerArmIsolated(() => sink is { } bs ? LowerExprSink(item, bs) : LowerExpr(item));
            into.AddRange(branchHoisted);
            return branchValue;
        }
        Symbol? result = null;
        into.Add(LowerLabeledValue(item, sink, temp =>
        {
            result = temp;
            return new Seq(new List<CStmt>());
        }));
        return result is { } r ? new VarRef(r) { Type = r.Type }
            : throw new IrUnsupportedException("internal: a labeled value block produced no result");
    }
}
