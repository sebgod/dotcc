#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Returns and control-flow fallbacks: <c>return</c> (with an error union, an error literal, a value
/// <c>if</c>), and <c>catch</c> / <c>orelse</c> whose fallback returns, breaks, continues, runs a block or a switch.
/// One concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    private CStmt LowerReturn(Item valueItem)
    {
        // `return {};` — the void value is what a bare `return;` returns: nothing to spell in C#
        // (`default(void)` is not an expression). In a `!void` function it is the success value.
        if (valueItem.Content is Zig.VoidValue) { return LowerReturnVoid(); }
        // `return unmanaged.replaceRangeAssumeCapacity(…);` in a `void` function (std.array_list): zig returns
        // the void call's (void) value; C# forbids a value on a void return, so the call is a statement first.
        if (_currentFnRet?.Unqualified is CType.VoidType)
        {
            return new Seq(new List<CStmt> { RunVoid(LowerExprSink(valueItem, CType.Void)), new Return(null) });
        }
        // The same in a `!void` function (`return self.insertAssumeCapacity(i, item);`): run the void call, then
        // return success.
        if (_currentFnRet is CType.ErrorUnion { Payload: CType.VoidType } voidUnion
            && valueItem.Content is Zig.CallArgs && IsVoidCall(valueItem))
        {
            return new Seq(new List<CStmt> { new ExprStmt(LowerExpr(valueItem)), new Return(new ErrUnionOk(null) { Type = voidUnion }) });
        }
        // Parentheses change nothing about what is returned, so the forms below see through them.
        if (_currentFnRet is CType.ErrorUnion)
        {
            while (valueItem.Content is Zig.Grouped grouped) { valueItem = grouped.Arg1; }
        }
        // `return blk: { … break :blk v; };` — a labeled value-block return (Milestone L, part 2).
        // Temp-fill against the function's return type, then `return` the result temp. In an error-
        // union function the temp has the union type, so it is returned as a union value is (GH #433).
        if (IsLabeledValue(valueItem))
        {
            return LowerLabeledValue(valueItem, _currentFnRet, ReturnTemp);
        }
        // `return switch (y) { … blk: {…} };` / `return if (c) blk:{…} else …;` — a value-position
        // if/switch with a statement-producing branch (Milestone Y, part 1): temp-fill against the
        // return type, then `return` the temp.
        if (IsValueControlFlowStmt(valueItem))
        {
            return LowerValueControlFlowStmt(valueItem, _currentFnRet, ReturnTemp);
        }
        if (_currentFnRet is CType.ErrorUnion eu)
        {
            // `return error.X;` or the set-qualified `return E.X;` (Milestone X, part 2) — both an
            // error return (the same flat code). Part 3: validate `E.X` membership, then reject an
            // error outside the set of the function's return type (a good compiler rejects illegal programs).
            string? errName = null;
            if (IsErrorLit(valueItem, out var bareName)) { errName = bareName; }
            else if (TryErrorSetMember(valueItem, out var qSet, out var spelled, out var qName))
            {
                ValidateSetMember(qSet, spelled, qName);
                // `E.X` has the type E, so the whole of E has to fit the function's set, not only X.
                if (!qSet.GoesInto(eu.Set)) { throw new CompileException(Expected(eu, ZigSetName(qSet))); }
                errName = qName;
            }
            if (errName is not null)
            {
                CheckReturnedErrorInSet(errName, eu);
                return ReturnErrorUnion(new ErrUnionErr(LowerErrorLit(errName)) { Type = eu }, eu);
            }
            // Every other value takes the union as its result type (GH #433), as at any other error-union place: an
            // error value is the failure, a plain one the success, a union passes, arm by arm.
            return ReturnErrorUnion(LowerExprSink(valueItem, eu), eu);
        }
        // An array-by-value return (the Milestone K cut, made sound). A `[N]T`-returning function
        // emits a `T*` signature, but `return t;` of a stackalloc array local would hand back a
        // dangling pointer into the dead callee frame, yet Zig arrays are value types. Copy what it stores,
        // a sentinel included, into a heap-owned buffer (ArrayByValReturn) so the result outlives the call. The
        // node's type is the array type, so the return coercion is a no-op. (An array in an `!T`
        // error-union function takes the path above — a follow-up; rare in practice.)
        if (_currentFnRet is CType.Array { Count: not null } retArr)
        {
            return ReturnArray(LowerExprSink(valueItem, retArr), retArr);
        }
        // The return type is the sink, so `return .member;` / `return .{…};` resolve against
        // a struct/enum-returning function.
        return new Return(LowerExprSink(valueItem, _currentFnRet));
    }
    /// <summary>Return the result temp of a value-position block, <c>if</c>, <c>switch</c> or loop, which was filled at the
    /// function's return type.</summary>
    private CStmt ReturnTemp(Symbol temp)
    {
        var value = new VarRef(temp) { Type = temp.Type };
        return _currentFnRet is CType.ErrorUnion eu ? ReturnErrorUnion(value, eu)
            : _currentFnRet is CType.Array { Count: not null } array ? ReturnArray(value, array) : new Return(value);
    }

    /// <summary>Return a copy of the array <paramref name="source"/> that outlives the function's frame.</summary>
    private static Return ReturnArray(CExpr source, CType.Array type)
        => new(new ArrayByValReturn(source, type.FlatElement, FlatElementCount(type)) { Type = type });

    /// <summary>Return <paramref name="value"/>, already of the union type, from an error-union function. An error must
    /// pass the function's <c>errdefer</c>s, which are C# catches of a thrown <c>ZigErrorReturn</c> and cannot see a
    /// direct return. So in a function with one, a returned error throws, and a value that may be an error goes through
    /// <c>try</c>, its payload returned as the success. A known success, and every function without an <c>errdefer</c>,
    /// keeps the direct, exception-free return.</summary>
    private CStmt ReturnErrorUnion(CExpr value, CType.ErrorUnion eu)
    {
        if (IsUnreachableCallExpr(value)) { return new ExprStmt(value); }
        if (!_currentFnHasErrdefer || IsKnownSuccess(value)) { return new Return(value); }
        if (value is ErrUnionErr failure) { return new ZigErrorThrow(failure.Code); }
        var tried = LowerTry(value);
        return eu.Payload.Unqualified is CType.VoidType
            ? new Seq(new List<CStmt> { new ExprStmt(tried), new Return(new ErrUnionOk(null) { Type = eu }) })
            : new Return(new ErrUnionOk(tried) { Type = eu });
    }

    /// <summary>Whether an error-union expression is a success on every path.</summary>
    private static bool IsKnownSuccess(CExpr value) => Unparen(value) switch
    {
        ErrUnionOk => true,
        CommaOp comma => IsKnownSuccess(comma.Items[^1]),
        CondExpr c => IsKnownSuccess(c.Then) && IsKnownSuccess(c.Else),
        SwitchExpr s => s.Arms.All(arm => IsKnownSuccess(arm.Value)),
        var leaf => IsUnreachableCallExpr(leaf),
    };

    /// <summary>Lower <c>return;</c> and <c>return {};</c>. In a <c>!void</c> function it is a success error union
    /// with no payload (<c>ZeroErrUnion&lt;Unit&gt;.Ok(default)</c>), which a <c>?E!void</c> one returns in its optional.
    /// In a <c>?void</c> function, or an <c>E!?void</c> one, <c>{}</c> is the optional that has a value. Otherwise a plain
    /// <c>return;</c>. A union of another payload has no such success, and zig refuses it.</summary>
    private CStmt LowerReturnVoid()
    {
        if (UnionPlace(_currentFnRet) is not { } place || ErrorUnionSink(place) is not { } eu)
        {
            if (_currentFnRet is not null && !Coerces(CType.Void, _currentFnRet)) { throw Mismatch(_currentFnRet, CType.Void); }
            return IsVoidOptional(_currentFnRet) ? new Return(new DefaultLit { Type = CType.Void }) : new Return(null);
        }
        if (!Coerces(CType.Void, eu.Payload)) { throw Mismatch(eu.Payload, CType.Void); }
        var value = IsVoidOptional(eu.Payload) ? new DefaultLit { Type = CType.Void } : null;
        return new Return(CoerceToUnionPlace(new ErrUnionOk(value) { Type = eu }, place));
    }

    /// <summary>Whether <paramref name="type"/> is zig's <c>?void</c>, whose payload lowers to <c>void</c> or to the runtime's
    /// <c>Unit</c>.</summary>
    private static bool IsVoidOptional(CType? type)
        => type?.Unqualified is CType.Optional { Inner: var inner }
            && inner.Unqualified is CType.VoidType or CType.Named { Name: RuntimeTypeNames.Unit };

    /// <summary>Lower a <c>catch</c> with a value fallback: the statements that must run first and the value. The payload and the
    /// fallback are each brought to the type of the <paramref name="place"/> that the whole lands at; with none they meet at a
    /// type, as the arms of an <c>if</c> do (<see cref="TypeOfFallback"/>). Three shapes:
    /// <list type="bullet">
    /// <item>one <see cref="ZigCatch"/> expression, with nothing to run first, where C# can choose in place
    /// (<see cref="CatchesInPlace"/>);</item>
    /// <item>otherwise the union is bound to a single-eval <c>__cE</c> temp, and the ternary <c>__cE.IsErr ? b : __cE.Value</c>
    /// runs <c>b</c> only on error;</item>
    /// <item>a capture <c>catch |e| b</c> binds <c>e</c> to the flat error code (<see cref="CType.ErrorSetType"/>) after that temp,
    /// then the same ternary with <c>e</c> in scope for <c>b</c>.</item>
    /// </list>
    /// The left operand must be an error union.</summary>
    private (List<CStmt> Pre, CExpr Value) LowerCatchValue(Item unionItem, string? capName, Item fallbackItem, CType? place)
    {
        var union = LowerExpr(unionItem);
        // A `comptime_int` has no runtime form, so a union carrying one (std.crypto.sha2's `pub const digest_length =
        // std.math.divCeil(comptime_int, digest_bits, 8) catch unreachable;`, task #160) is a compile-time value: evaluated
        // now, it takes the `comptime` path below, as `comptime f() catch unreachable` does.
        if (union is not ComptimeFold { Resolved: not null }
            && union.Type.Unqualified is CType.ErrorUnion { Payload.Unqualified: CType.Prim { IsComptimeInt: true } }
            && _ir.ResolveComptimeFold(union is ComptimeFold pending ? pending.Inner : union) is { } comptimeIntUnion)
        {
            union = new ComptimeFold(union is ComptimeFold inner ? inner.Inner : union) { Type = union.Type, Resolved = comptimeIntUnion };
        }
        if (union.Type.Unqualified is CType.ErrorUnion caughtUnion && KnownUnderComptime(union) is { } atComptime)
        {
            if (atComptime is ErrUnionOk)
            {
                union = new ComptimeFold(atComptime) { Type = union.Type, Resolved = atComptime };
            }
            else if (atComptime is ErrUnionErr)
            {
                return CaughtAtComptime(atComptime, caughtUnion, capName, fallbackItem, place);
            }
        }
        // `comptime f() catch unreachable` (std.Random.int's `comptime std.math.divCeil(u16, bits, 8) catch unreachable`,
        // task #117): zig's `comptime` takes the whole expression, so it is one compile-time value. The union is evaluated
        // already: a success is the payload, and the fallback never runs.
        if (union is ComptimeFold { Resolved: ErrUnionOk { Payload: null } })
        {
            return (new List<CStmt>(), new DefaultLit { Type = CType.Void });
        }
        if (union is ComptimeFold { Resolved: ErrUnionOk { Payload: { } comptimeValue } })
        {
            // At the payload's own type (`u16` from `divCeil(u16, …)`), not the literal's default `int`.
            return (new List<CStmt>(), comptimeValue is LitInt && union.Type?.Unqualified is CType.ErrorUnion { Payload: var foldPayload }
                ? new Cast(foldPayload, comptimeValue) { Type = foldPayload }
                : comptimeValue);
        }
        // `a catch b catch c` under a written `comptime`: the first two already gave a payload, which is the value.
        if (union.Type.Unqualified is not CType.ErrorUnion && WrittenComptime
            && UnwrapGrouped(unionItem).Content is Zig.CatchOp or Zig.CatchCapture)
        {
            return (new List<CStmt>(), union);
        }
        if (union.Type.Unqualified is not CType.ErrorUnion eu)
        {
            throw new IrUnsupportedException("zig `catch` requires an error-union left operand");
        }
        var payload = eu.Payload;
        var pre = new List<CStmt>();
        if (capName is not null)
        {
            // The fallback may read `e`, so it is bound first.
            union = HoistCatchUnion(union, pre);
            if (capName != "_")
            {
                var errorType = ErrorOf(eu);
                var errSym = DeclareCapture(capName, errorType);
                pre.Add(new DeclStmt(new List<LocalDecl> { new(errSym, new Member(union, "Code", false) { Type = errorType }) }));
            }
        }
        // The fallback runs only on error, so what it hoists stays with it (task #203).
        var (fallback, hoisted) = LowerArmIsolated(() => LowerFallback(fallbackItem, payload, place));
        var type = TypeOfFallback(payload, fallbackItem, fallback, place);
        // A plain fallback at an error union's place: the payload, which the caller wraps once.
        if (UnionPlace(type) is { } wrapped && PlainFallback(fallback, payload, wrapped) is { } plain) { (fallback, type) = (plain, payload); }
        if (capName is null && hoisted.Count == 0 && CatchesInPlace(payload, fallback, type))
        {
            return (pre, new ZigCatch(union, AtPeerType(fallback, type)) { Type = type });
        }
        return (pre, LazyCatchFallback(HoistCatchUnion(union, pre), CopiedFallback(fallback, type), hoisted, payload, type, pre));
    }

    /// <summary>A <c>catch</c> under a written <c>comptime</c> whose operand is the error <paramref name="failed"/> at compile
    /// time: the fallback is taken, so it is all there is, after <c>e</c> where it is captured.</summary>
    private (List<CStmt> Pre, CExpr Value) CaughtAtComptime(CExpr failed, CType.ErrorUnion eu, string? capName, Item fallbackItem, CType? place)
    {
        var pre = new List<CStmt>();
        if (capName is not null and not "_" && failed is ErrUnionErr { Code: var code })
        {
            var errorType = ErrorOf(eu);
            pre.Add(new DeclStmt(new List<LocalDecl> { new(DeclareCapture(capName, errorType), new Cast(errorType, code) { Type = errorType }) }));
        }
        var fallback = LowerFallback(fallbackItem, eu.Payload, place);
        return (pre, AtPeerType(fallback, TypeOfFallback(eu.Payload, fallbackItem, fallback, place)));
    }

    /// <summary>Whether <c>e catch b</c> is one expression in C#, the union read once and in place. Where the whole has the
    /// caught payload's type it is a call, which evaluates <paramref name="fallback"/> in any case, so that must be a value
    /// that is simple to read. Where it is an optional, or another number or slice, C#'s <c>??</c> takes the fallback only when
    /// it is wanted, over the payload as an optional.</summary>
    private static bool CatchesInPlace(CType payload, CExpr fallback, CType type)
    {
        if (UnionPlace(type) is not null || payload.Unqualified is CType.Array) { return false; }
        if (SamePayload(payload, type)) { return IsSimpleReeval(fallback) && (SliceOfPointee(payload) is null || type.Equals(payload)); }
        return payload.Unqualified is not (CType.Pointer or CType.Func or CType.Optional or CType.VoidType) && ConvertsInOptional(payload, PayloadOf(type));
    }

    /// <summary>An array <c>catch</c> fallback as a value of its own (GH #482), as the caught payload is: it is put into an
    /// error union and read back, the one way an array is copied out. Another fallback stays as it is.</summary>
    private CExpr CopiedFallback(CExpr fallback, CType type)
        => type.Unqualified is CType.Array && !IsUnreachableCallExpr(fallback)
            ? new Member(new ErrUnionOk(AtPeerType(fallback, type)) { Type = new CType.ErrorUnion(type) }, "Value", false) { Type = type }
            : fallback;

    /// <summary>The lazy value of <c>e catch b</c> over the once-read union <paramref name="union"/>: the ternary
    /// <c>union.IsErr ? b : union.Value</c>, or, when <c>b</c> hoisted statements (task #203), a statement <c>if</c>
    /// appended to <paramref name="pre"/> that runs them only on error and fills a result temp. The payload, of type
    /// <paramref name="payload"/>, and <c>b</c> meet at <paramref name="type"/>.</summary>
    private CExpr LazyCatchFallback(CExpr union, CExpr fallback, List<CStmt> fallbackHoisted, CType payload, CType type, List<CStmt> pre)
    {
        var isErr = new Member(union, "IsErr", false) { Type = CType.Bool };
        var value = UnwrappedAt(new Member(union, "Value", false) { Type = payload }, type);
        if (fallbackHoisted.Count == 0) { return new CondExpr(isErr, AtPeerType(fallback, type), value) { Type = type }; }
        if (type.Unqualified is CType.VoidType)
        {
            fallbackHoisted.Add(RunVoid(fallback));
            pre.Add(new If(isErr, new Block(fallbackHoisted), null));
            return new DefaultLit { Type = CType.Void };
        }
        var temp = _symbols.Declare(new Symbol { Name = "__anf" + _anfTempCounter++, Kind = SymKind.Var, Type = type });
        var target = new VarRef(temp) { Type = type, IsLValue = true };
        fallbackHoisted.Add(FillFromArm(target, fallback, type));
        pre.Add(new DeclStmt(new List<LocalDecl> { new(temp, null) }));
        pre.Add(new If(isErr, new Block(fallbackHoisted),
            new Block(new List<CStmt> { new ExprStmt(new Assign(null, target, value) { Type = type }) })));
        return new VarRef(temp) { Type = type };
    }
    /// <summary>Hoist a (possibly side-effecting) error-union operand to a single-eval <c>__cE</c>
    /// temp unless it is already a bare variable; append the decl to <paramref name="pre"/> and
    /// return a reference for re-reading it (the <c>.IsErr</c>/<c>.Code</c>/<c>.Value</c> sites).</summary>
    private CExpr HoistCatchUnion(CExpr union, List<CStmt> pre)
    {
        if (union is VarRef) { return union; }
        var tmp = _symbols.Declare(new Symbol { Name = "__cE", Kind = SymKind.Var, Type = union.Type });
        pre.Add(new DeclStmt(new List<LocalDecl> { new(tmp, union) }));
        return new VarRef(tmp) { Type = union.Type, IsLValue = true };
    }
    /// <summary>Recognize a control-flow <c>catch</c>/<c>orelse</c> fallback — one whose failure path
    /// runs a STATEMENT rather than yielding a value: <c>a catch return [v]</c> / <c>a orelse return
    /// [v]</c> (Milestone N, part 6), and the statement-shaped arms (road-to-zig-std): <c>break
    /// [:l [v]]</c>, <c>continue [:l]</c>, a <c>{ … }</c> block, a <c>switch</c>, and after a capture
    /// <c>catch |e| return [v]</c>. Yields the left operand, whether it is a <c>catch</c> (vs
    /// <c>orelse</c>), the <c>|e|</c> capture name (catch only; null when absent), and the ARM node that
    /// <see cref="LowerFallbackArm"/> dispatches on (for the legacy return forms, the node itself).</summary>
    private static bool IsControlFlowFallback(Item it, out Item lhs, out bool isCatch, out string? capture, out Item arm)
    {
        capture = null;
        arm = it;
        switch (it.Content)
        {
            // `a orelse return [v]`, `a catch break`, `a catch |e| return v`, `a orelse if (c) break else return`: an ordinary
            // orelse / catch whose fallback is noreturn (zig-grammar-peg P1b made the jumps expressions).
            // A `switch` fallback (`catch |err| switch (err) { … }`, zig-grammar-peg P3) is one too: its prongs yield or jump.
            case Zig.OrElse o when IsNoreturnArm(o.Arg2) || o.Arg2.Content is Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch:        lhs = o.Arg0; isCatch = false; arm = o.Arg2; return true;
            case Zig.CatchOp c when IsNoreturnArm(c.Arg2) || c.Arg2.Content is Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch:       lhs = c.Arg0; isCatch = true;  arm = c.Arg2; return true;
            case Zig.CatchCapture c when IsNoreturnArm(c.Arg5) || c.Arg5.Content is Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch:  lhs = c.Arg0; isCatch = true;  arm = c.Arg5; capture = Tok(c.Arg3); return true;
            case Zig.OrElseArm o:        lhs = o.Arg0; isCatch = false; arm = o.Arg2; return true;
            case Zig.CatchArm c:         lhs = c.Arg0; isCatch = true;  arm = c.Arg2; return true;
            case Zig.CatchCaptureArm c:  lhs = c.Arg0; isCatch = true;  arm = c.Arg5; capture = Tok(c.Arg3); return true;
            default: lhs = it; isCatch = false; return false;
        }
    }
    /// <summary>A control-flow <c>orelse</c> / <c>catch</c> (see <see cref="IsControlFlowFallback"/>) in a SUB-expression:
    /// hoisted to a temp before the enclosing statement (ANF). The conditional jump and the payload capture become buffer
    /// statements, and the construct evaluates to the payload temp. In a full-RHS position DeclOf / LowerStmt handle it.
    /// <paramref name="resultSink"/> is the type of the place the result lands at, when there is one.</summary>
    private CExpr LowerControlFlowFallbackExpr(Item expr, CType? resultSink = null)
    {
        IsControlFlowFallback(expr, out var cfLhs, out var cfIsCatch, out var cfCap, out var cfArm);
        // Under a written `comptime`, with a value to go on with, the fallback is not lowered.
        CExpr? lhs = null;
        if (WrittenComptime)
        {
            lhs = LowerExpr(cfLhs);
            if (KnownUnderComptime(lhs) is { } atComptime)
            {
                if (cfIsCatch && atComptime is ErrUnionOk { Payload: { } success }) { return success; }
                if (!cfIsCatch && atComptime is not DefaultLit && lhs.Type.Unqualified is CType.Optional) { return atComptime; }
                lhs = new ComptimeFold(atComptime) { Type = lhs.Type, Resolved = atComptime };
            }
        }
        var buf = RequireHoistable(cfIsCatch ? "catch (control-flow fallback)" : "orelse (control-flow fallback)");
        Symbol? anfSym = null;
        var cfStmt = LowerControlFlowFallback(cfLhs, cfIsCatch, cfCap, cfArm, payload =>
        {
            anfSym = _symbols.Declare(new Symbol { Name = "__anf" + _anfTempCounter++, Kind = SymKind.Var, Type = payload.Type });
            // A `void` payload (`.e = h() catch return`) has no temp: only the jump is left to emit.
            return ResultTempDecl(anfSym, payload.Type, payload);
        }, resultSink, lhs);
        if (anfSym is not { } payloadSym)
        {
            throw new IrUnsupportedException("internal: control-flow fallback did not bind a payload");
        }
        buf.Add(cfStmt);
        return new VarRef(payloadSym) { Type = payloadSym.Type };
    }

    /// <summary>True for a jump expression: <c>break</c> / <c>continue</c>, plain, labeled or with a value (the
    /// <c>fb*</c> records, zig-grammar-peg P1b).</summary>
    private static bool IsJumpArm(Item arm) => arm.Content is Zig.FbBreak or Zig.FbBreakLabel or Zig.FbBreakLabelValue or Zig.FbBreakValue
        or Zig.FbContinue or Zig.FbContinueLabel or Zig.FbContinueLabelValue;

    /// <summary>True for an expression that never yields a value: a jump, a <c>return</c>, or an <c>if</c> both of whose
    /// arms are one. As an <c>orelse</c> / <c>catch</c> fallback it makes the construct a control-flow fallback.</summary>
    private static bool IsNoreturnArm(Item arm) => IsJumpArm(arm) || arm.Content is Zig.ReturnExpr or Zig.SwitchExprEmpty
        || arm.Content is Zig.IfElseExpr { Arg4: null, Arg7: null } ie && IsNoreturnArm(ie.Arg5) && IsNoreturnArm(ie.Arg8);

    /// <summary><c>catch |e| return if (c) a else b</c> (task #146): the condition first, then one of two returns, which is
    /// what the value <c>if</c> under a <c>return</c> means. A comptime-known condition keeps only its return.</summary>
    private CStmt LowerReturnIf(Item condItem, Item thenItem, Item elseItem)
    {
        if (TryFoldComptimeCondition(condItem) is { } taken)
        {
            return Hoisted(() => LowerReturn(taken ? thenItem : elseItem));
        }
        return AfterOperand(condItem, cond => new If(cond, Hoisted(() => LowerReturn(thenItem)), Hoisted(() => LowerReturn(elseItem))));
    }
    /// <summary>Lower a control-flow fallback's ARM (see <see cref="IsControlFlowFallback"/>) to the
    /// statement that runs on the error / none path. Every form reuses the ordinary statement lowering
    /// of the same construct — a <c>return</c>, a (labeled) <c>break</c> / <c>continue</c>, a block —
    /// so a fallback arm means exactly what that statement means where it stands. What its value hoists runs with it, and
    /// not when there is a value to go on with. The value-yielding
    /// <c>switch</c> arm is handled by the caller (it fills a result, it is not a jump).</summary>
    private CStmt LowerFallbackArm(Item arm)
    {
        LeaveToTheWhole();
        return arm.Content switch
        {
            Zig.ReturnExpr { Arg1: null } => LowerReturnVoid(),
            Zig.ReturnExpr { Arg1.Content: Zig.IfElseExpr { Arg4: null, Arg7: null } ri } when !HasTypeArm(ri) => LowerReturnIf(ri.Arg2, ri.Arg5, ri.Arg8),
            Zig.ReturnExpr { Arg1: { } returned } => Hoisted(() => LowerReturn(returned)),
            Zig.FbBreak          => LowerUnlabeledBreak(),
            Zig.FbContinue       => new Continue(),
            Zig.FbBreakLabel b   => LowerLabeledLoopJump(Tok(b.Arg2), isContinue: false),
            Zig.FbBreakLabelValue b => Hoisted(() => LowerLabeledBreak(Tok(b.Arg2), b.Arg3)),
            Zig.FbBreakValue b   => Hoisted(() => LowerBreakValue(b.Arg1)),
            Zig.FbContinueLabel c => LowerLabeledLoopJump(Tok(c.Arg2), isContinue: true),
            Zig.FbContinueLabelValue c => LowerSwitchContinue(Tok(c.Arg2), c.Arg3),
            Zig.FbBlock b        => LowerStmt(b.Arg0),
            Zig.SwitchExprEmpty empty => new ExprStmt(LowerEmptySwitch(empty)),   // `catch |err| switch (err) {}`: an empty error set
            Zig.IfElseExpr { Arg4: null, Arg7: null } j when IsNoreturnArm(j.Arg5) && IsNoreturnArm(j.Arg8) => LowerIfExits(j.Arg2, () => LowerFallbackArm(j.Arg5), () => LowerFallbackArm(j.Arg8)),
            _ => throw new IrUnsupportedException("internal: fallback arm " + (arm.Content?.GetType().Name ?? "null")),
        };
    }
    /// <summary>Whether a fallback arm can finish NORMALLY — i.e. fall off its end into the code after
    /// it. A jump never does; a block does unless its last statement is itself a jump (or
    /// <c>unreachable</c> / <c>@panic</c>). Where the fallback must produce the payload (a <c>const v = a
    /// orelse { … };</c>), an arm that can fall through would leave <c>v</c> without a value — zig rejects
    /// that as a type error (a <c>void</c> block where a <c>T</c> is expected), and so does dotcc.</summary>
    private static bool ArmCanFallThrough(Item arm) => arm.Content switch
    {
        Zig.FbBlock b => b.Arg0.Content is not Zig.Block blk || Flatten(blk.Arg1) is not { Count: > 0 } stmts
                         || !IsNoReturnStmt(stmts[^1]),
        _ => false,
    };
    /// <summary>A statement that never completes normally: a <c>return</c>, a <c>break</c> /
    /// <c>continue</c> (labeled or not), <c>unreachable;</c>, or a <c>@panic(…)</c> / <c>@trap()</c> call.
    /// Conservative — a nested <c>if</c> whose both arms jump still counts as falling through.</summary>
    private static bool IsNoReturnStmt(Item stmt) => stmt.Content switch
    {
        Zig.StmtReturn or Zig.StmtReturnVoid or Zig.StmtBreak or Zig.StmtContinue
          or Zig.StmtBreakValue or Zig.StmtBreakLabelValue or Zig.StmtBreakLabel or Zig.StmtContinueLabel
          or Zig.StmtContinueLabelValue => true,
        Zig.StmtExpr { Arg0.Content: Zig.Ident u } when Tok(u.Arg0) == "unreachable" => true,   // an identifier in this grammar
        Zig.StmtExpr { Arg0.Content: Zig.BuiltinCall { Arg2: not null } bc } when Tok(bc.Arg0) is "@panic" or "@trap" => true,
        _ => false,
    };
    /// <summary>Lower a control-flow <c>catch</c>/<c>orelse</c> fallback (Milestone N, part 6): <c>a
    /// catch return [v]</c> / <c>a orelse return [v]</c>. The left operand — an error union (for
    /// <c>catch</c>) or an optional (for <c>orelse</c>) — is hoisted to a single-eval temp; on the
    /// error / none path the <c>return</c> runs as an EARLY-OUT (lowered via
    /// <see cref="LowerReturn"/>/<see cref="LowerReturnVoid"/>, so it wraps correctly in a <c>!T</c>
    /// function — incl. <c>return error.X</c>). On the success path the unwrapped payload is consumed
    /// by <paramref name="bind"/> (a decl initializer binds it; an expression-statement passes null
    /// and discards it). Emitted as <c>{ var __cf = a; if (&lt;none/error&gt;) { return …; }
    /// [bind(payload)] }</c>. <paramref name="resultSink"/> is the declared type of what binds the result, when there is
    /// one: an optional or an error union there types a value arm's result (see below).</summary>
    private CStmt LowerControlFlowFallback(Item lhsItem, bool isCatch, string? capture, Item arm, Func<CExpr, CStmt>? bind,
        CType? resultSink = null, CExpr? loweredLhs = null)
    {
        var lhs = loweredLhs ?? LowerExpr(lhsItem);
        // An optional dotcc already folded to its compile-time VALUE (std.unicode's `std.simd.suggestVectorLength(u16) orelse
        // break :vectorized`, task #144): with no none path, the fallback never runs and the payload is that value.
        if (!isCatch && lhs.Type.Unqualified is not (CType.Optional or CType.Pointer) && ComptimeLong(lhs) is { } knownPayload)
        {
            var payloadLit = ComptimeVarLit(knownPayload, lhs.Type);
            return bind is null ? new Seq(new List<CStmt>()) : bind(payloadLit);
        }
        // A compile-time-known OPTIONAL (a call returning `?comptime_int`, which zig evaluates at compile time: `const n =
        // pick(T) orelse break :blk;`, task #149): a value binds as the payload, and null takes a jump arm NOW. The jump ends
        // the block, whose rest zig never analyses (LowerStmtsWithDefers stops after a terminator), so a `@Vector(n, u8)`
        // past it is never lowered.
        var knownOptional = lhs switch
        {
            ComptimeFold { Resolved: { } resolved } when lhs.Type.Unqualified is CType.Optional => resolved,
            DefaultLit when lhs.Type.Unqualified is CType.Optional && ReturnsOptionalComptimeInt(lhsItem) => lhs,
            _ => null,
        };
        if (!isCatch && knownOptional is not null && lhs.Type.Unqualified is CType.Optional { Inner: var knownInner })
        {
            if (knownOptional is DefaultLit && arm.Content is not (Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch) && !ArmCanFallThrough(arm))
            {
                return LowerFallbackArm(arm);
            }
            if (knownOptional is not DefaultLit && ComptimeLong(knownOptional) is { } knownValue)
            {
                var payloadLit = ComptimeVarLit(knownValue, knownInner);
                return bind is null ? new Seq(new List<CStmt>()) : bind(payloadLit);
            }
        }
        var pre = new List<CStmt>();
        CExpr lhsRef;
        // The array of an optional is where the optional is, so one in a variable is read into the temp as well: what is bound
        // is a value, which a store to the variable no longer changes.
        if (lhs is VarRef && lhs.Type.Unqualified is not CType.Optional { Inner.Unqualified: CType.Array }) { lhsRef = lhs; }
        else
        {
            var tmp = _symbols.Declare(new Symbol { Name = "__cf", Kind = SymKind.Var, Type = lhs.Type });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(tmp, lhs) }));
            lhsRef = new VarRef(tmp) { Type = lhs.Type, IsLValue = true };
        }

        CExpr test;       // true on the path that must `return` (error for catch, none for orelse)
        CExpr payload;    // the unwrapped success value
        var ct = lhsRef.Type.Unqualified;
        if (isCatch)
        {
            if (ct is not CType.ErrorUnion eu)
            {
                throw new IrUnsupportedException("zig `catch` with a control-flow fallback requires an error-union left operand");
            }
            test = new Member(lhsRef, "IsErr", false) { Type = CType.Bool };
            payload = new Member(lhsRef, "Value", false) { Type = eu.Payload };
        }
        else if (ct is CType.Optional opt)
        {
            test = new Unary(UnOp.LogNot, new Member(lhsRef, "HasValue", false) { Type = CType.Bool }) { Type = CType.Int };
            payload = new Member(lhsRef, "Value", false) { Type = opt.Inner };
        }
        else if (IsNullablePointer(ct))
        {
            // A niche optional pointer (`?*T` → bare `T*`): none is null, the unwrapped value is the
            // pointer itself.
            test = new Binary(BinOp.Eq, lhsRef, new NullPtr { Type = new CType.Pointer(CType.Void) }) { Type = CType.Int };
            payload = lhsRef;
        }
        else
        {
            throw new IrUnsupportedException("zig `orelse` with a control-flow fallback requires an optional left operand");
        }

        // A value-yielding `switch` arm fills a result declared in the ENCLOSING scope (the consumer
        // reads it after the `if`), so it is declared before the failure path's own scope opens.
        // A `switch` arm over a `!void` whose result nobody binds (`self.shrinkAndFreePrecise(…) catch |e|
        // switch (e) { error.OutOfMemory => { …; return; } };` in array_list) yields no value: it is a
        // statement switch on the failure path, so its prongs may be void blocks.
        var voidSwitch = arm.Content is Zig.SwitchExpr && bind is null && payload.Type.Unqualified.Equals(CType.Void);
        // With an arm that yields a value, the payload and the arm are each brought to the type of the place the whole lands at
        // (`const lnum: ?usize = parseUnsigned(…) catch |err| switch (err) { error.InvalidCharacter => null, … };` in
        // std.SemanticVersion.order, task #195), or meet at a type. With one that jumps there is only the payload, which what
        // binds it converts, unless it is an error union's success (GH #433).
        var valueArm = !voidSwitch && arm.Content is Zig.SwitchExpr or Zig.LabeledBlock or Zig.LabeledSwitch;
        var voidPayload = IsVoidValueType(payload.Type);
        if (UnionPlace(resultSink) is { } place) { payload = UnwrappedAtUnion(payload, place); }
        else if (resultSink is not null) { RejectOtherPayload(payload.Type, resultSink); }
        Symbol? switchResult = valueArm
            ? _symbols.Declare(new Symbol { Name = "__cfv" + _anfTempCounter++, Kind = SymKind.Var, Type = payload.Type })
            : null;
        // The failure path, in its own scope: `catch |e|` binds the error code first (a `_` binds
        // nothing), then the arm runs.
        _symbols.EnterScope();
        try
        {
            var onFail = new List<CStmt>();
            if (capture is { } cap && cap != "_")
            {
                var errorType = ct is CType.ErrorUnion failed ? ErrorOf(failed) : CType.ErrorSet;
                var errSym = DeclareCapture(cap, errorType);
                onFail.Add(new DeclStmt(new List<LocalDecl> { new(errSym, new Member(lhsRef, "Code", false) { Type = errorType }) }));
            }
            if (switchResult is { } result)
            {
                // A value-yielding `switch` arm (`a catch |err| switch (err) { error.X => 0, else => return err }`) or labeled
                // block arm (`x orelse init: { …; break :init v; }`, std.fmt.ArgState) FILLS a result on the failure path, each
                // prong a value or a jump, and the success path fills it with the payload, so the consumer reads one temp
                // either way.
                var filled = new FilledTemp(this) { Temp = result, Sink = resultSink, Into = _destinations.GetValueOrDefault(arm) };
                var onSuccess = Supply(filled, lhsItem, payload);
                CStmt Fill(Symbol temp) => Supply(filled, arm, new VarRef(temp) { Type = temp.Type });
                onFail.Add(IsLabeledValue(arm) ? LowerLabeledValue(arm, resultSink, Fill, payload.Type) : LowerValueControlFlowStmt(arm, resultSink, Fill, payload.Type));
                var type = Settle(filled) ?? payload.Type;
                pre.Add(ResultTempDecl(result, type, null));
                pre.Add(new If(test, new Block(onFail), new Block(new List<CStmt> { onSuccess })));
                // The consumer binds AFTER the failure scope closes (below) — a `const v = …` must be
                // visible to the statements that follow, not only inside the arm.
                payload = new VarRef(result) { Type = type };
            }
            else if (voidSwitch && arm.Content is Zig.SwitchExpr voidSw)
            {
                onFail.Add(LowerSwitchStmt(voidSw.Arg2, voidSw.Arg5));
                pre.Add(new If(test, new Block(onFail), null));
            }
            else
            {
                // `h() catch {}` at an `E!void` place: the void block's value is the success, as the void payload's is. At a
                // `void` or a `?void` place (a field of a struct literal, GH #483) both are the one value there is.
                var landing = ErrorUnionSink(resultSink)?.Payload ?? resultSink;
                var voidSuccess = voidPayload && (landing?.Unqualified is CType.VoidType || IsVoidOptional(landing));
                if (voidSuccess && ArmCanFallThrough(arm))
                {
                    // Either way the value is `{}`: an optional's `.Value` would panic after the block.
                    payload = new DefaultLit { Type = CType.Void };
                    if (UnionPlace(resultSink) is { } union) { payload = UnwrappedAtUnion(payload, union); }
                }
                if (bind is not null && !voidSuccess && ArmCanFallThrough(arm))
                {
                    throw new IrUnsupportedException(
                        $"zig `{(isCatch ? "catch" : "orelse")} {{ … }}`: where the fallback must produce a value, the block must "
                        + "not fall through — end it with `return`, `break`, `continue` or `unreachable` "
                        + (voidPayload
                            ? "(or make it a statement of its own: a `void` block as a value is not lowered here yet)"
                            : "(a `void` block is not a value of the payload type; zig rejects this too)"));
                }
                onFail.Add(LowerFallbackArm(arm));
                pre.Add(new If(test, new Block(onFail), null));
            }
        }
        finally
        {
            _symbols.ExitScope();
        }
        if (bind is not null) { pre.Add(bind(payload)); }
        return pre.Count == 1 ? pre[0] : new Seq(pre);
    }
    /// <summary>A value <c>if (c) return v else w</c> (std.fmt.parse_float's FloatStream.first): the then arm leaves the
    /// function, so the statement hoists <c>if (c) return v;</c> ahead of itself and the expression is <c>w</c>.</summary>
    private CExpr LowerIfReturnThen(Item condItem, Item returnedItem, Item elseItem, CType? sink)
        => LowerIfEarlyReturn(condItem, returnOnTrue: true, returnedItem, elseItem, sink);

    /// <summary>A value <c>if (c) v else return e</c> (std.heap.MemoryPool.create's <c>… else if (growable) x else return
    /// error.OutOfMemory;</c>, task #200), the mirror of <see cref="LowerIfReturnThen"/>: the statement hoists
    /// <c>if (!c) return e;</c> ahead of itself and the expression is <c>v</c>.</summary>
    private CExpr LowerIfElseReturn(Item condItem, Item thenItem, Item returnedItem, CType? sink)
        => LowerIfEarlyReturn(condItem, returnOnTrue: false, returnedItem, thenItem, sink);

    /// <summary>The shared body of <see cref="LowerIfReturnThen"/> and <see cref="LowerIfElseReturn"/>: one arm returns
    /// from the function, the other is the value. The condition is evaluated exactly once, before the rest of the
    /// statement, as zig does; when it is comptime-known not to take the returning arm, the return is dropped.</summary>
    private CExpr LowerIfEarlyReturn(Item condItem, bool returnOnTrue, Item returnedItem, Item valueItem, CType? sink)
        => LowerIfEarlyExit(condItem, returnOnTrue, () => Hoisted(() => LowerReturn(returnedItem)), valueItem, sink,
            returnOnTrue ? "zig value `if (c) return x else y`" : "zig value `if (c) x else return y`");

    /// <summary>A value <c>if</c> with a <c>break</c> / <c>continue</c> arm (GH #283: <c>const y = if (x &lt; 100) x else
    /// break;</c>), the jump twin of <see cref="LowerIfEarlyReturn"/>: the statement hoists <c>if (c) jump;</c> (or <c>if
    /// (!c)</c>) ahead of itself, the jump lowered as the statement it spells (<see cref="LowerFallbackArm"/>), and the
    /// expression is the other arm.</summary>
    private CExpr LowerIfEarlyJump(Item condItem, bool jumpOnTrue, Item jumpArm, Item valueItem, CType? sink)
        => LowerIfEarlyExit(condItem, jumpOnTrue, () => LowerFallbackArm(jumpArm), valueItem, sink,
            jumpOnTrue ? "zig value `if (c) break else y`" : "zig value `if (c) x else break`");

    /// <summary>The shared body of <see cref="LowerIfEarlyReturn"/> and <see cref="LowerIfEarlyJump"/>: one arm leaves (the
    /// <paramref name="exit"/> statement), the other is the value. The condition is evaluated exactly once, before the
    /// rest of the statement, as zig does; when it is comptime-known not to take the exit, the exit is dropped.</summary>
    private CExpr LowerIfEarlyExit(Item condItem, bool exitOnTrue, System.Func<CStmt> exit, Item valueItem, CType? sink,
        string what)
    {
        if (TryFoldComptimeCondition(condItem) is { } known && known != exitOnTrue)
        {
            return sink is null ? LowerExpr(valueItem) : LowerExprSink(valueItem, sink);
        }
        var cond = LowerExpr(condItem);
        var test = exitOnTrue ? cond : new Unary(UnOp.LogNot, cond) { Type = CType.Int };
        var early = exit();
        RequireHoistable(what).Add(new If(test, early, null));
        return sink is null ? LowerExpr(valueItem) : LowerExprSink(valueItem, sink);
    }

    /// <summary>An <c>if</c> whose arms both leave, as a fallback (GH #283, std.Io.Dispatch's <c>… orelse if (concurrency)
    /// return error.ConcurrencyUnavailable else break :maybe_queue null;</c>): the condition, then one of the two exits. A
    /// comptime-known condition keeps only its exit.</summary>
    private CStmt LowerIfExits(Item condItem, System.Func<CStmt> thenExit, System.Func<CStmt> elseExit)
    {
        if (TryFoldComptimeCondition(condItem) is { } taken) { return taken ? thenExit() : elseExit(); }
        return AfterOperand(condItem, cond => new If(cond, thenExit(), elseExit()));
    }
}
