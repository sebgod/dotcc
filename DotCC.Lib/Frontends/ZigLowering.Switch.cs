#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Switches: prongs (values, ranges, <c>inline</c> prongs, captures), a tagged-union switch, a switch
/// statement and a switch expression, and a comptime integer switch folded to its taken prong. One concern of the
/// <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Lower a statement switch's bare-expression prong body. A nested <c>switch</c> there is itself a
    /// STATEMENT (std.math.sqrt's <c>.int =&gt; |I| switch (I.signedness) { .unsigned =&gt; return …, … }</c>), so
    /// its prongs may return or raise, which a switch EXPRESSION's may not; anything else is an expression
    /// statement.</summary>
    private CStmt LowerProngExprStmt(Item e) => e.Content switch
    {
        // In a LABELED switch (`r: switch (x) { 0 => 10, … }`), a bare value prong is the switch's value: `break :r 10`.
        // (`unreachable` stays the trap it is.) Each is a statement of its own prong, so what its value hoists
        // (`0 => a orelse return 9`, `… else continue :round .away`) runs in that prong, not ahead of the whole switch,
        // where the statement holding a labeled value switch had taken it (GH #286).
        _ when _activeSwitchValueLabel is { } valueLabel && !IsUnreachableItem(e) => Hoisted(() => LowerLabeledBreak(valueLabel, e)),
        // `=> if (c) x,` / `=> if (c) { … } else { … },` (zig-grammar-peg P3a): an `if` whose arms are statements.
        _ when IsStatementIf(e) => LowerStatementIf(e),
        _ when IsVoidLoop(e) => LowerStmt(e),
        Zig.SwitchExpr s => LowerSwitchStmt(s.Arg2, s.Arg5),
        _ => Hoisted(() => new ExprStmt(LowerExpr(e))),
    };
    /// <summary>The label a labeled switch hands to its OWN switch statement (<see cref="LowerLabeledValue"/>), taken
    /// by that switch as it starts, so no switch nested in one of its prongs inherits it.</summary>
    private string? _pendingSwitchValueLabel;
    /// <summary>The label of the labeled switch whose prongs are being lowered (null inside any other switch):
    /// its bare value prongs break to it (<see cref="LowerProngExprStmt"/>).</summary>
    private string? _activeSwitchValueLabel;
    /// <summary>True when <paramref name="e"/> is the bare <c>unreachable</c>.</summary>
    private static bool IsUnreachableItem(Item e) => e.Content is Zig.Ident { Arg0: var tok } && Tok(tok) == "unreachable";
    /// <summary>zig's <c>unreachable</c>: the loud trap C23's <c>unreachable()</c> also lowers to.</summary>
    private static Call UnreachableCall() => new("__dotcc_unreachable", new List<CExpr>(), new List<CType>(), null) { Type = CType.Void };
    /// <summary>The prong a switch over a comptime-known integer subject takes (case values, ranges, then
    /// <c>else</c>), or null when the subject does not fold or the prong captures.</summary>
    private ZigProng? TrySelectConstProng(Item subjectItem, Item prongsItem)
    {
        CExpr subject;
        // A subject with no value lowering (`@typeInfo(T)`, a comptime tag) is the comptime-tag path's, not this one.
        try
        {
            using (EnterThrowawayHoist()) { subject = LowerExpr(subjectItem); }
        }
        catch (IrUnsupportedException)
        {
            return null;
        }
        if (_ir.ConstEval(subject) is not { } v) { return null; }
        ZigProng? elseProng = null;
        foreach (var prongItem in Flatten(prongsItem))
        {
            var prong = DecomposeProng(prongItem);
            if (prong.CaptureName is { } cap && cap != "_") { return null; }
            if (prong.CaseVals.Content is Zig.CaseElse) { elseProng = prong; continue; }
            foreach (var label in LowerCaseVals(prong.CaseVals, subject))
            {
                if (label.CaseExpr is not { } ce || _ir.ConstEval(ce) is not { } lo) { return null; }
                var hi = label.HiExpr is { } he ? _ir.ConstEval(he) : lo;
                if (hi is null) { return null; }
                if (v >= lo && v <= hi) { return prong; }
            }
        }
        return elseProng;
    }
    /// <summary>Lower one prong's body (a block, a value, a <c>return</c>, a jump, an assignment) as a statement:
    /// the prong a comptime subject selected, or any prong of a runtime switch once its capture is bound.</summary>
    private CStmt LowerSelectedProng(ZigProng prong) => prong switch
    {
        { Block: { } blk } => LowerBlock(blk),
        { Expr: { } e } => LowerProngExprStmt(e),
        { Return: { } r } => Hoisted(() => LowerReturn(r)),
        { ReturnsVoid: true } => LowerReturnVoid(),
        { Jump: { } j } => LowerProngJump(j),
        { Assign: { } a } => LowerAssignProngBody(a.Target, a.Op, a.Value),
        _ => new Seq(new List<CStmt>()),
    };
    /// <summary>A prong body of a RUNTIME switch: as <see cref="LowerSelectedProng"/>, but a <c>comptime { … }</c> arm needs
    /// a comptime subject, as zig requires.</summary>
    private CStmt LowerRuntimeProngBody(ZigProng prong) => prong.Comptime
        ? throw new IrUnsupportedException("zig `=> comptime { … }` prong in a switch whose subject is not comptime-known")
        : LowerSelectedProng(prong);
    /// <summary>True for an <c>if</c> expression whose arms are statements rather than values (zig-grammar-peg P3a): an
    /// else-less one (zig's <c>else</c> is optional), or one with a non-empty <c>{ … }</c> block arm. Its value is void, so
    /// it has a meaning only where a statement stands (an expression statement, a prong body).</summary>
    private static bool IsStatementIf(Item e) => e.Content is Zig.IfThenExpr
        || e.Content is Zig.IfElseExpr { Arg4: null, Arg7: null } ie && (ie.Arg5.Content is Zig.Block || ie.Arg8.Content is Zig.Block);

    /// <summary>Lower an <see cref="IsStatementIf">statement <c>if</c></see>. A condition that folds at compile time keeps
    /// only the taken arm, so an untaken <c>@compileError</c> / switch / block is never analysed (what the retired
    /// <c>=&gt; if (c) …</c> prong forms did); otherwise a runtime <c>if</c>.</summary>
    private CStmt LowerStatementIf(Item e)
    {
        switch (e.Content)
        {
            case Zig.IfThenExpr { Arg4: null } n:
                if ((TryFoldComptimeCondition(n.Arg2) ?? TryFoldTypeIfCondition(n.Arg2)) is { } takenThen)
                {
                    return takenThen ? LowerArmStmt(n.Arg5) : new Seq(new List<CStmt>());
                }
                return new If(LowerExpr(n.Arg2), LowerArmStmt(n.Arg5), null);
            case Zig.IfThenExpr c:
            {
                var (capture, byRef, _) = PayloadParts(c.Arg4);
                return LowerIfCapture(c.Arg2, capture ?? "_", c.Arg5, null, null, byRef);
            }
            case Zig.IfElseExpr { Arg4: null, Arg7: null } ie:
                if ((TryFoldComptimeCondition(ie.Arg2) ?? TryFoldTypeIfCondition(ie.Arg2)) is { } taken)
                {
                    return LowerArmStmt(taken ? ie.Arg5 : ie.Arg8);
                }
                return new If(LowerExpr(ie.Arg2), LowerArmStmt(ie.Arg5), LowerArmStmt(ie.Arg8));
            default:
                throw new IrUnsupportedException("internal: statement if " + (e.Content?.GetType().Name ?? "null"));
        }
    }

    /// <summary>One arm of a <see cref="LowerStatementIf">statement <c>if</c></see>: a block, a jump, a nested statement
    /// <c>if</c>, a <c>switch</c> statement, or an expression statement.</summary>
    private CStmt LowerArmStmt(Item arm) => arm.Content switch
    {
        Zig.Block => LowerBlock(arm),
        Zig.VoidValue => new Seq(new List<CStmt>()),   // an empty `{}` arm
        // A parenthesized arm (`for (xs) |x| (if (x <= 0) break false) else true`, std's compress/flate/Compress.zig): the
        // parentheses group, so the arm inside is the statement.
        Zig.Grouped g => LowerArmStmt(g.Arg1),
        _ when IsNoreturnArm(arm) => LowerExitArm(arm),
        _ when IsStatementIf(arm) => LowerStatementIf(arm),
        _ when IsVoidLoop(arm) => LowerStmt(arm),
        Zig.SwitchExpr s => LowerSwitchStmt(s.Arg2, s.Arg5),
        _ => Hoisted(() => new ExprStmt(LowerExpr(arm))),
    };
    /// <summary>A copy of an unrolled body with its TRAILING jump removed, and which jump it was: a <c>break</c>
    /// (a plain one, or the goto the inline loop's break target lowers to under a switch), a
    /// <c>continue</c>, or none. Only the last statement is inspected, through nested blocks.</summary>
    private static (CStmt Body, CStmt? Jump) TrimTrailingJump(CStmt s, string breakLabel)
    {
        switch (s)
        {
            case Break or Continue:
                return (new Seq(new List<CStmt>()), s);
            case Goto g when g.Label == breakLabel:
                return (new Seq(new List<CStmt>()), new Break());
            case Block { Stmts.Count: > 0 } b:
            {
                var (last, jump) = TrimTrailingJump(b.Stmts[^1], breakLabel);
                if (jump is null) { return (s, null); }
                var stmts = new List<CStmt>(b.Stmts.Take(b.Stmts.Count - 1)) { last };
                return (new Block(stmts), jump);
            }
            case Seq { Stmts.Count: > 0 } q:
            {
                var (last, jump) = TrimTrailingJump(q.Stmts[^1], breakLabel);
                if (jump is null) { return (s, null); }
                var stmts = new List<CStmt>(q.Stmts.Take(q.Stmts.Count - 1)) { last };
                return (new Seq(stmts), jump);
            }
            // The cleanup still runs, then the copy ends.
            case DeferGuard g:
            {
                var (body, jump) = TrimTrailingJump(g.Body, breakLabel);
                return jump is null ? (s, null) : (g with { Body = body }, jump);
            }
            default:
                return (s, null);
        }
    }
    /// <summary>True when a statement contains a <c>goto</c> to <paramref name="label"/> outside a nested loop or
    /// switch.</summary>
    private static bool ContainsGotoTo(CStmt s, string label) =>
        s is Goto g && g.Label == label || InSameLoop(s).Any(x => ContainsGotoTo(x, label));
    /// <summary>The assignment an assignment prong performs (<c>lhs = rhs</c>, or a compound <c>lhs += rhs</c>), shared by
    /// the plain form and its capture twin (<c>.on =&gt; |v| total += v</c>, task #109). A saturating operator had read
    /// as a plain <c>=</c> here (<see cref="CompoundOpOf"/> has none), so <c>x +|= y</c> in a prong stored <c>y</c>.</summary>
    private CStmt LowerAssignProngBody(Item lhs, Item opItem, Item rhs) => LowerAssignOpStmt(lhs, opItem, rhs);
    /// <summary>The binary operator of a compound continue-expression assignment (<c>i += 1</c>), or null
    /// for a plain <c>=</c>.</summary>
    private static BinOp? CompoundOpOf(Item opItem) => opItem.Content switch
    {
        Zig.AopAdd or Zig.AopAddWrap => BinOp.Add,
        Zig.AopSub or Zig.AopSubWrap => BinOp.Sub,
        Zig.AopMul or Zig.AopMulWrap => BinOp.Mul,
        Zig.AopDiv => BinOp.Div,
        Zig.AopMod => BinOp.Mod,
        Zig.AopShl => BinOp.Shl,
        Zig.AopShr => BinOp.Shr,
        Zig.AopBitAnd => BinOp.BitAnd,
        Zig.AopBitOr => BinOp.BitOr,
        Zig.AopBitXor => BinOp.BitXor,
        _ => null,
    };
    /// <summary>The operator of a saturating assignment (<c>x +|= y</c>), or null for any other.</summary>
    private static BinOp? SaturatingOpOf(Item opItem) => opItem.Content switch
    {
        Zig.AopAddSat => BinOp.Add,
        Zig.AopSubSat => BinOp.Sub,
        Zig.AopMulSat => BinOp.Mul,
        Zig.AopShlSat => BinOp.Shl,
        _ => null,
    };
    /// <summary>Lower a <c>switch</c> statement, counting it as a barrier for an unlabeled <c>break</c>
    /// in its prongs (<see cref="LoopBreakTarget"/>).</summary>
    private CStmt LowerSwitchStmt(Item subjectItem, Item prongsItem)
    {
        var previousLabel = _activeSwitchValueLabel;
        _activeSwitchValueLabel = _pendingSwitchValueLabel;   // this switch's own label, or null for any other switch
        _pendingSwitchValueLabel = null;
        var continueLabel = _pendingSwitchContinueLabel;      // a labeled switch's label, which a continue may name
        _pendingSwitchContinueLabel = null;
        try { return WithSwitchBarrier(() => LowerSwitchStmtCore(subjectItem, prongsItem, continueLabel)); }
        finally { _activeSwitchValueLabel = previousLabel; }
    }
    /// <summary>Run <paramref name="lowerSwitch"/>, which builds a C# <c>switch</c>, as a barrier for an
    /// unlabeled <c>break</c> in its prongs (<see cref="LoopBreakTarget"/>).</summary>
    private T WithSwitchBarrier<T>(Func<T> lowerSwitch)
    {
        var loop = _loopBreakTargets.Count > 0 ? _loopBreakTargets.Peek() : null;
        if (loop is not null) { loop.SwitchDepth++; }
        try { return lowerSwitch(); }
        finally { if (loop is not null) { loop.SwitchDepth--; } }
    }
    /// <summary>Lower a JUMP prong body (<c>=&gt; break</c>, <c>=&gt; continue :outer</c>,
    /// <c>=&gt; break :blk v</c>) exactly as the matching statement lowers.</summary>
    private CStmt LowerProngJump(Item jump) => jump.Content switch
    {
        Zig.FbBreak => LowerUnlabeledBreak(),
        Zig.FbBreakLabel b => LowerLabeledLoopJump(Tok(b.Arg2), isContinue: false),
        Zig.FbBreakLabelValue b => Hoisted(() => LowerLabeledBreak(Tok(b.Arg2), b.Arg3)),
        Zig.FbBreakValue b => Hoisted(() => LowerBreakValue(b.Arg1)),
        Zig.FbContinue => new Continue(),
        Zig.FbContinueLabel c => LowerLabeledLoopJump(Tok(c.Arg2), isContinue: true),
        Zig.FbContinueLabelValue c => LowerSwitchContinue(Tok(c.Arg2), c.Arg3),
        _ => throw new IrUnsupportedException("zig switch jump prong: " + (jump.Content?.GetType().Name ?? "null")),
    };
    /// <summary>The body of <see cref="LowerSwitchStmt"/>. <paramref name="continueLabel"/> is the switch's label when it
    /// is a labeled switch, whose prongs a <c>continue :label operand</c> may run again (<see cref="LowerRedispatchingSwitch"/>);
    /// a compile-time-selected prong is lowered alone, as before.</summary>
    private CStmt LowerSwitchStmtCore(Item subjectItem, Item prongsItem, string? continueLabel = null)
    {
        // A switch over a comptime-known VALUE selects its prong now, as zig does. While an `inline` loop
        // unrolls (`switch (fmt[i])` in std.Io.Writer.print) the loop's comptime control (a `break` in the
        // taken prong) must be known to know when to stop unrolling; and in a generic instance (the scope
        // LowerIfStmt folds a constant condition in, too) an unselected prong is never analysed
        // (std.Io.Writer.printValue's `switch (fmt.len)` over a comptime format string, whose other prongs
        // call `invalidFmtError`, a `@compileError`).
        if ((_inlineUnrollDepth > 0 || _inGenericInstance) && TrySelectConstProng(subjectItem, prongsItem) is { } constProng)
        {
            return LowerSelectedProng(constProng);
        }
        // A COMPTIME subject — `switch (@typeInfo(T))` / `switch (info.signedness)` — selects its
        // prong at lowering time and lowers ONLY that one (road-to-zig-std S5).
        if (SelectComptimeProng(subjectItem, prongsItem, out var ctPayload) is { } ctProng)
        {
            EnterComptimeProng(ctProng, ctPayload);
            try
            {
                return LowerSelectedProng(ctProng);
            }
            finally
            {
                ExitComptimeProng();
            }
        }
        var subject = LowerExpr(subjectItem);
        RejectUnhandledErrors(subject.Type, prongsItem);
        if (UnionSubject(subject) is { Info: var info })
        {
            return LowerUnionSwitch(subject, prongsItem, info);
        }
        if (continueLabel is not null)
        {
            return LowerRedispatchingSwitch(continueLabel, subject, s => LowerSwitch(s, prongsItem));
        }
        return LowerSwitch(subject, prongsItem);
    }
    /// <summary>Lower a non-union <c>switch (subject) { prong, … }</c> to the C IR
    /// <see cref="Switch"/>. Each prong (<c>CaseVals =&gt; Block</c>) becomes a
    /// <see cref="SwitchSection"/>: its case values are the labels (<c>else</c> → the null
    /// default label), and its braced block is the body. Zig switch has NO fall-through, so a
    /// terminating <see cref="Break"/> is appended to any section that doesn't already end
    /// control flow — otherwise the C# backend would synthesize C's fall-through jump. A capture <c>|x|</c> binds a
    /// payload only on a tagged-union switch, and on an ERROR switch the error itself (below); anything else rejects it,
    /// as zig does.</summary>
    private CStmt LowerSwitch(CExpr subject, Item prongsItem)
    {
        var sections = new List<SwitchSection>();
        var prongs = Flatten(prongsItem);
        // A switch over an error value binds a prong capture to that error (`error.ReadFailed, error.EndOfStream => |e|
        // return e`, `else => |e| return e` all through std.Io.Reader, task #202): the narrowed error zig binds is the
        // subject's code. The subject is read once into a temp when a capture reads it again.
        var errorType = subject.Type is { Unqualified: CType.ErrorSetType } et ? et : null;
        var errorSwitch = errorType is not null;
        var pre = new List<CStmt>();
        if (errorType is { } swType && subject is not VarRef && prongs.Any(p => DecomposeProng(p).CaptureName is not null))
        {
            var st = _symbols.Declare(new Symbol { Name = "__sw" + _blockLabelCounter++, Kind = SymKind.Var, Type = swType });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(st, subject) }));
            subject = new VarRef(st) { Type = swType, IsLValue = true };
        }
        foreach (var prongItem in prongs)
        {
            var view = DecomposeProng(prongItem);
            if (errorSwitch && view.CaptureName is not null && prongItem.Content is not Zig.InlineProng)
            {
                sections.Add(LowerErrorCaptureSection(prongItem, prongsItem, subject));
                continue;
            }
            // `inline 0, 1, 2, 3 => |count| { … }` (std.hash.XxHash32's finalize, task #87): one section per case value, the
            // capture a comptime constant of that value (so the body's `inline for (0..count)` unrolls).
            if (prongItem.Content is Zig.InlineProng inlineProng)
            {
                sections.AddRange(LowerInlineProngSections(prongItem, prongsItem, subject));
                continue;
            }
            if (view.CaptureName is not null)
            {
                throw new IrUnsupportedException(
                    "zig switch payload capture `|x|` is only valid on a tagged-union switch");
            }
            // The body as a statement (`=> { … }`, `1 => doThing()`, `.lt => return .lt`, a jump, an assignment, a loop).
            // A `return` reuses the statement return-lowering (error-union wrapping / errdefer routing), so an `E!T` prong
            // return propagates correctly.
            var caseVals = view.CaseVals;
            var body = new List<CStmt> { LowerRuntimeProngBody(view) };
            var labels = LowerCaseVals(caseVals, subject); // case values compare against the subject
            if (!EndsInJump(body)) { body.Add(new Break()); }   // no Zig fall-through
            sections.Add(new SwitchSection(labels, body));
        }
        // A switch over an enum with no `else` names every member (zig checks it), so no value reaches past it: an
        // unreachable default says so to C#, which otherwise sees a function whose every prong returns as falling off
        // its end (std.array_hash_map's capacityIndexSize, CS0161, task #135). An error switch with no `else` names every
        // error of its set the same way (std.Io.Reader.peekDelimiterInclusive's `} else |err| switch (err) { … }`, task
        // #202).
        if ((subject.Type?.Unqualified is CType.Enum or CType.ErrorSetType || IsZigBoolValue(subject))
            && sections.All(s => s.Labels.All(l => l.CaseExpr is not null)))
        {
            sections.Add(new SwitchSection(new List<SwitchLabel> { new SwitchLabel(null) }, new List<CStmt>
            {
                new ExprStmt(new Call("__dotcc_unreachable", new List<CExpr>(), new List<CType>(), null) { Type = CType.Void }),
            }));
        }
        if (pre.Count == 0) { return new Switch(subject, sections); }
        pre.Add(new Switch(subject, sections));
        return new Seq(pre);
    }

    /// <summary>One section of an error switch whose prong captures the error (<c>… => |e| return e</c>, task #202): the
    /// capture is bound to the subject's code in the section's own scope, then the prong body runs.</summary>
    private SwitchSection LowerErrorCaptureSection(Item prongItem, Item prongsItem, CExpr subject)
    {
        var prong = DecomposeProng(prongItem);
        var labels = LowerCaseVals(prong.CaseVals, subject);
        var stmts = new List<CStmt>();
        _symbols.EnterScope();
        try
        {
            if (prong.CaptureName is { } cap && cap != "_")
            {
                var capSym = DeclareCapture(cap, ProngCaptureType(subject.Type, prongItem, prongsItem));
                stmts.Add(new DeclStmt(new List<LocalDecl> { new(capSym, subject) }));
            }
            stmts.Add(LowerRuntimeProngBody(prong));
        }
        finally
        {
            _symbols.ExitScope();
        }
        if (!EndsInJump(stmts)) { stmts.Add(new Break()); }   // no Zig fall-through
        return new SwitchSection(labels, new List<CStmt> { new Block(stmts) });
    }
    /// <summary>The sections of an <c>inline</c> prong of a runtime integer switch: the body instantiated once per case
    /// value (a range expands, up to 256 values), each with its <c>|x|</c> capture bound as a comptime constant of that
    /// value. <c>inline else</c> would need the subject type's whole value set, and is a loud cut.</summary>
    private List<SwitchSection> LowerInlineProngSections(Item inlineItem, Item prongsItem, CExpr subject)
    {
        var captured = ProngCaptureType(subject.Type, inlineItem, prongsItem);
        var prong = DecomposeProng(inlineItem.Content is Zig.InlineProng inline ? inline.Arg1 : inlineItem);
        if (prong.CaseVals.Content is Zig.CaseElse)
        {
            throw new IrUnsupportedException("zig `inline else =>` in a runtime switch is not supported yet (list the case values)");
        }
        long Value(Item item) => _ir.ConstEval(LowerExpr(item))
            ?? throw new IrUnsupportedException("zig `inline` prong: a case value must be comptime-known");
        var sections = new List<SwitchSection>();
        foreach (var (lo, hi) in WalkCaseValItems(prong.CaseVals))
        {
            var first = Value(lo);
            var last = hi is { } h ? Value(h) : first;
            if (last - first > 256) { throw new IrUnsupportedException("zig `inline` prong: a range of more than 256 values"); }
            for (var v = first; v <= last; v++)
            {
                _symbols.EnterScope();
                CStmt lowered;
                try
                {
                    if (prong.CaptureName is { } cap && cap != "_")
                    {
                        var capSym = _symbols.Declare(new Symbol { Name = cap, Kind = SymKind.Var, Type = captured });
                        _comptimeVars[capSym] = (v, captured);
                    }
                    lowered = LowerSelectedProng(prong);
                }
                finally
                {
                    _symbols.ExitScope();
                }
                var body = new List<CStmt> { lowered };
                if (!EndsInJump(body)) { body.Add(new Break()); }
                var label = ComptimeVarLit(v, subject.Type);
                sections.Add(new SwitchSection(new List<SwitchLabel> { new SwitchLabel(label) }, body));
            }
        }
        return sections;
    }
    /// <summary>What a <c>switch</c> over <paramref name="subject"/> compares, asked by all three forms (statement, value
    /// with statements, switch expression): for a tagged union or a pointer to one, the union's
    /// <see cref="ZigUnionInfo"/> and whether the subject is the pointer (the tag is compared, never the union). Null
    /// for any other subject, which is compared as it stands.</summary>
    private (ZigUnionInfo Info, bool IsPointer)? UnionSubject(CExpr subject)
    {
        var (name, isPointer) = subject.Type.Unqualified switch
        {
            CType.Named n => (n.Name, false),
            CType.Pointer { Pointee: var pe } when pe.Unqualified is CType.Named pn => (pn.Name, true),
            _ => (null, false),
        };
        return name is not null && _unions.TryGetValue(name, out var info) ? (info, isPointer) : null;
    }

    /// <summary>Lower a <c>switch</c> over a tagged union: switch on the <see cref="TagFieldName"/>
    /// discriminant, with <c>.variant</c> case labels resolving against the tag enum. A
    /// <c>|x|</c> payload capture binds <c>x</c> to the matched variant's payload field (by value),
    /// and a by-reference <c>|*x|</c> capture (Milestone M, part 4) binds <c>x</c> to a <c>*T</c>
    /// pointer INTO that payload field, so <c>x.* = …</c> writes through to the (mutable) union — at
    /// the top of that prong's block. The subject is hoisted to a temp first (unless it is already a
    /// simple variable) so each capture re-reads it without re-evaluating a side-effecting subject
    /// expression.</summary>
    /// <summary>True for a plain value prong, <c>v =&gt; expr</c>: no capture, not <c>inline</c>, a value body. A switch made
    /// of these alone can be a C# switch expression.</summary>
    private static bool IsPlainValueProng(Item prong)
        => prong.Content is not Zig.InlineProng && DecomposeProng(prong) is { Expr: not null, CaptureName: null };
    /// <summary>True for a prong whose payload capture is by reference (<c>|*x|</c>), directly or under <c>inline</c>.</summary>
    private static bool IsRefCaptureProng(Item prong) => DecomposeProng(prong).ByRef;
    private CStmt LowerUnionSwitch(CExpr subject, Item prongsItem, ZigUnionInfo info, Func<Item, CStmt>? fillValue = null)
    {
        // A VALUE switch (`const n: u8 = switch (spec) { .none => 1, .number => |v| v * 4 };`) passes
        // `fillValue`: each prong's value expression fills the result temp instead of being a statement.
        CStmt ProngValue(Item valueItem) => fillValue is { } fill ? fill(valueItem)
            : IsStatementIf(valueItem) ? LowerStatementIf(valueItem)   // `.lib => |n| if (n == w) return true,` (P3a)
            : IsVoidLoop(valueItem) ? LowerStmt(valueItem)   // `.list => |l| for (l.items) |e| h.update(e),` (std's Build.zig)
            : new ExprStmt(LowerExpr(valueItem));
        var isPtr = UnionSubject(subject) is { IsPointer: true };
        var pre = new List<CStmt>();
        CExpr unionRef;
        if (subject is VarRef)
        {
            unionRef = subject;   // a bare variable — safe to re-reference per prong
        }
        else if (subject.IsLValue && !isPtr && Flatten(prongsItem).Any(IsRefCaptureProng))
        {
            // `switch (e.*) { .len => |*l| l.* -= n, … }` (std's http.zig): a by-reference capture points INTO the subject,
            // so the switch reaches it through its address, evaluated once. A copy in a temp made the writes vanish.
            var addr = AddressOfLValue(subject);
            var ptmp = _symbols.Declare(new Symbol { Name = "__unp", Kind = SymKind.Var, Type = addr.Type });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(ptmp, addr) }));
            unionRef = new Unary(UnOp.Deref, new VarRef(ptmp) { Type = addr.Type }) { Type = subject.Type, IsLValue = true };
        }
        else
        {
            var tmp = _symbols.Declare(new Symbol { Name = "__un", Kind = SymKind.Var, Type = subject.Type });
            pre.Add(new DeclStmt(new List<LocalDecl> { new(tmp, subject) }));
            unionRef = new VarRef(tmp) { Type = subject.Type, IsLValue = true };
        }
        var disc = new Member(unionRef, info.TagFieldName, isPtr) { Type = info.TagType, IsLValue = true };

        var sections = new List<SwitchSection>();
        foreach (var prongItem in Flatten(prongsItem))
        {
            // `inline .a, .b => |x| …` (std.json.static's `inline .number, .allocated_number, .string, .allocated_string =>
            // |slice| slice`, task #212): one prong per listed variant, so the capture takes each variant's own payload type
            // (a plain multi-variant capture requires them to share one). Without a capture it is the prong as written.
            if (prongItem.Content is Zig.InlineProng inlineProng)
            {
                var inlined = DecomposeProng(inlineProng.Arg1);
                if (inlined.CaseVals.Content is Zig.CaseElse)
                {
                    throw new IrUnsupportedException(
                        $"zig `inline else =>` in a switch over the tagged union '{info.Name}' is not supported yet (list the variants)");
                }
                if (inlined.CaptureName is null or "_")
                {
                    AddUnionSection(inlineProng.Arg1, null);
                    continue;
                }
                RejectUnionRange(inlined.CaseVals, info);
                foreach (var (variantItem, _) in WalkCaseValItems(inlined.CaseVals)) { AddUnionSection(inlineProng.Arg1, variantItem); }
                continue;
            }
            AddUnionSection(prongItem, null);
        }

        // One prong's section: its labels (or the single variant `onlyCase` an unrolled `inline` prong stands for), its
        // capture bound to that variant's payload, and its body.
        void AddUnionSection(Item prongItem, Item? onlyCase)
        {
            // A prong body is a Block, a bare expr, a `return [e]`, a jump, an assignment or a loop, each with an optional
            // `|x|` / `|*x|` payload capture. The body is lowered INSIDE the capture scope so it sees the binding.
            var view = DecomposeProng(prongItem);
            var caseVals = view.CaseVals;
            var captureName = view.CaptureName;
            var captureByRef = view.ByRef;
            if (onlyCase is null) { RejectUnionRange(caseVals, info); }
            // `.variant` → EnumConstRef(U_Tag.variant); an unrolled `inline` prong has the one variant it stands for.
            var labels = onlyCase is { } one
                ? new List<SwitchLabel> { new SwitchLabel(CaseLabelValue(one, info.TagType, info.TagType)) }
                : LowerCaseVals(caseVals, info.TagType);

            // Lower the body statements; a `return` reuses the statement return-lowering (error-union
            // wrapping / errdefer). For a block the statements are flattened (so a leading capture decl
            // sits in the same scope); the other forms are a single statement.
            List<CStmt> LowerProngBody() =>
                view.Block is { } blockBody && !view.Comptime ? new List<CStmt>(LowerBlock(blockBody).Stmts)
                : view.Expr is { } exprBody ? new List<CStmt> { ProngValue(exprBody) }
                : new List<CStmt> { LowerRuntimeProngBody(view) };

            List<CStmt> body;
            if (captureName is not null && captureName != "_")
            {
                var variant = CaptureVariantName(onlyCase ?? caseVals, info, captureName);
                var payloadType = info.Variants[variant];
                var isVoid = payloadType.Unqualified is CType.VoidType;
                if (isVoid && captureByRef)
                {
                    throw new IrUnsupportedException(
                        $"union '{info.Name}' variant '{variant}' is void, so it has no storage for `|*{captureName}|` to point at");
                }
                using var symbolScope = EnterSymbolScope();
                // By-value (`|x|`): `var x = __un.__payload.variant;` (a copy). By-reference (`|*x|`):
                // `T* x = &(__un.__payload.variant);`, a pointer into the union's payload field, so
                // `x.* = …` writes through to the union, unless that is a constant or what a call returned.
                var isConst = isPtr ? subject.Type.Unqualified is CType.Pointer { Pointee.IsConst: true }
                    : IsConstStorage(subject) || subject is not VarRef && !subject.IsLValue;
                var bindType = captureByRef ? new CType.Pointer(isConst ? payloadType.WithQuals(TypeQual.Const) : payloadType) : payloadType;
                var capSym = DeclareCapture(captureName, bindType);
                var combined = new List<CStmt>();
                // A `void` capture is declared and never emitted, as a `void` local is.
                if (!isVoid)
                {
                    var payloadName = info.PayloadTypeName
                        ?? throw new IrUnsupportedException($"internal: union '{info.Name}' has no payload union");
                    var payloadBase = new Member(unionRef, info.PayloadFieldName, isPtr) { Type = new CType.Named(payloadName), IsLValue = true };
                    var payloadField = new Member(payloadBase, variant, false) { Type = payloadType, IsLValue = true };
                    CExpr capInit = captureByRef ? new Unary(UnOp.AddrOf, payloadField) { Type = bindType } : payloadField;
                    if (captureByRef && unionRef is VarRef { Sym: { } uvar }) { uvar.AddressTaken = true; }
                    combined.AddRange(LowerProngBody());
                    combined.Insert(0, BindPayload(capSym, capInit, combined));
                }
                else { combined.AddRange(LowerProngBody()); }
                symbolScope.Dispose();
                body = new List<CStmt> { new Block(combined) };
            }
            else
            {
                body = view.Block is { } plainBlock && !view.Comptime ? new List<CStmt> { LowerBlock(plainBlock) } : LowerProngBody();
            }
            if (!EndsInJump(body)) { body.Add(new Break()); }   // no Zig fall-through
            sections.Add(new SwitchSection(labels, body));
        }

        // A Zig union switch is exhaustive; C# can't prove a tag switch covers every case, so
        // without an `else` it would reject the enclosing function ("not all code paths return",
        // CS0161). Make the LAST prong the `default` — for an exhaustive switch (which valid Zig
        // requires) the last variant's tag is the only value that reaches it, so this is
        // semantics-preserving and needs no synthetic statement.
        if (sections.Count > 0 && !sections.Any(s => s.Labels.Any(l => l.CaseExpr is null)))
        {
            sections[^1] = sections[^1] with { Labels = new List<SwitchLabel> { new SwitchLabel(null) } };
        }

        var sw = new Switch(disc, sections);
        if (pre.Count == 0) { return sw; }
        pre.Add(sw);
        return new Block(pre);   // { var __un = subject; switch (__un.__tag) { … } }
    }
    /// <summary>The payload <c>.variant</c> a tagged-union capture prong binds. A single-variant prong
    /// (<c>.a =&gt; |x|</c>) returns that variant. A MULTI-variant capture prong (<c>.a, .b =&gt; |x|</c>,
    /// Milestone Z) is allowed only when every listed variant shares the SAME payload type, slices with and without a
    /// sentinel counting as the plain slice they have in common. Then the FIRST variant of that type is
    /// bound: in the explicit-layout payload union every variant
    /// overlaps at offset 0, so reading one (the field of the same type) aliases whichever variant
    /// actually matched. An <c>else</c>, an unknown variant, or variants with differing payload types is
    /// rejected (a capture binds to one <c>|x|</c>, so one payload type).</summary>
    private string CaptureVariantName(Item caseVals, ZigUnionInfo info, string captureName)
    {
        if (caseVals.Content is Zig.CaseElse)
        {
            throw new IrUnsupportedException(
                $"a tagged-union capture prong (`|{captureName}|`) cannot capture on `else` — it has no single payload type");
        }
        var vals = Flatten(caseVals);
        var variants = new List<string>(vals.Count);
        foreach (var v in vals)
        {
            if (v.Content is not Zig.EnumLit el)
            {
                throw new IrUnsupportedException(
                    "a tagged-union capture prong must list `.variant` values");
            }
            var name = Tok(el.Arg1);
            if (!info.Variants.ContainsKey(name))
            {
                throw new IrUnsupportedException($"union '{info.Name}' has no variant '{name}'");
            }
            variants.Add(name);
        }
        // A multi-variant capture binds to a single `|x|`, so every listed variant must carry the
        // same payload type. One variant's payload field aliases the rest (all at offset 0).
        var first = variants[0];
        if (variants.Count == 1) { return first; }
        CType? shared = info.Variants[first].Unqualified;
        for (var i = 1; i < variants.Count; i++)
        {
            shared = CommonType(shared, info.Variants[variants[i]].Unqualified) ?? throw new IrUnsupportedException(
                $"a multi-variant capture prong `.{first}, .{variants[i]} => |{captureName}|` requires every " +
                "listed variant to share the same payload type");
        }
        return variants.Find(v => shared is not null && shared.Equals(info.Variants[v].Unqualified)) ?? throw new IrUnsupportedException(
            $"a multi-variant capture prong `.{first}, … => |{captureName}|` over slices with different sentinels is not supported");
    }
    /// <summary>Lower a prong's case values to switch labels: <c>else</c> → the single null
    /// (default) label; otherwise each comma-separated element → one label, lowered against the
    /// subject type as its sink (so a <c>.member</c> case resolves when switching on an enum). An
    /// inclusive range element <c>lo...hi</c> (Milestone L, part 4) becomes a range label
    /// (<see cref="SwitchLabel.HiExpr"/> set) → a relational pattern in the backend.</summary>
    private List<SwitchLabel> LowerCaseVals(Item caseVals, CExpr subject)
        => IsZigBoolValue(subject) ? LowerCaseVals(caseVals, CType.Int, CType.Bool) : LowerCaseVals(caseVals, subject.Type);

    /// <summary>The labels of a prong for a subject of type <paramref name="sink"/>, which zig may type otherwise
    /// (<paramref name="place"/>): a <c>bool</c> is switched over as a number, and its labels are <c>true</c> and
    /// <c>false</c>.</summary>
    private List<SwitchLabel> LowerCaseVals(Item caseVals, CType sink, CType? place = null)
    {
        if (caseVals.Content is Zig.CaseElse)
        {
            return new List<SwitchLabel> { new SwitchLabel(null) };
        }
        var labels = new List<SwitchLabel>();
        foreach (var (lo, hi) in WalkCaseValItems(caseVals))
        {
            labels.Add(hi is null
                ? new SwitchLabel(CaseLabelValue(lo, sink, place ?? sink))
                : new SwitchLabel(CaseLabelValue(lo, sink, place ?? sink), CaseLabelValue(hi, sink, place ?? sink)));
        }
        return labels;
    }
    /// <summary>One case value: lowered at the zig type <paramref name="place"/> of the subject, and an integer one that names a
    /// comptime const (std.sort.pdq's `max_swaps => .decreasing`, `const max_swaps = 4 * 3;`) folded to a literal, since a C#
    /// case label must be a constant of the subject's type. So is one that names an error const.</summary>
    private CExpr CaseLabelValue(Item item, CType sink, CType place)
    {
        CExpr lowered;
        using (EnterComptimeArgument()) { lowered = LowerExprSink(item, place); }   // zig evaluates it at compile time
        if (lowered is not LitInt && sink.Unqualified is CType.Prim { Integer: true } && ComptimeLong(lowered) is { } v)
        {
            return ComptimeVarLit(v, sink);
        }
        if (lowered is not LitInt && KnownError(lowered) is { } error)
        {
            return LowerErrorLit(error, (lowered.Type.Unqualified as CType.ErrorSetType)?.Set);
        }
        return lowered;
    }
    /// <summary>Walk a (non-<c>else</c>) <c>CaseVals</c> comma-list into its elements, each a single
    /// value (<c>Hi</c> null) or an inclusive range <c>lo...hi</c> (<c>Hi</c> set). Mirrors the
    /// grammar's right-recursive list shape over the plain (<c>CaseVals…</c>) and range
    /// (<c>CaseRange…</c>) productions.</summary>
    private static List<(Item Lo, Item? Hi)> WalkCaseValItems(Item caseVals)
    {
        var items = new List<(Item, Item?)>();
        var it = caseVals;
        while (true)
        {
            switch (it.Content)
            {
                case Zig.CaseValsCons c:  items.Add((c.Arg0, null));   it = c.Arg2; continue;  // [Expr ',' CaseVals]
                case Zig.CaseValsOne o:   items.Add((o.Arg0, null));   return items;           // [Expr]
                case Zig.CaseValsTrail t: items.Add((t.Arg0, null));   return items;           // [Expr ','] trailing comma
                case Zig.CaseRangeTrail r: items.Add((r.Arg0, r.Arg2)); return items;          // [Expr '...' Expr ',']
                case Zig.CaseRangeCons r: items.Add((r.Arg0, r.Arg2)); it = r.Arg4; continue;  // [Expr '...' Expr ',' CaseVals]
                case Zig.CaseRangeOne r:  items.Add((r.Arg0, r.Arg2)); return items;           // [Expr '...' Expr]
                default:
                    throw new IrUnsupportedException(
                        "zig switch case values: " + (it.Content?.GetType().Name ?? "null"));
            }
        }
    }
    /// <summary>True when a <c>CaseVals</c> list contains an inclusive range element
    /// (<c>lo...hi</c>) — used to reject ranges where they aren't supported yet (a switch
    /// EXPRESSION arm, a tagged-union switch).</summary>
    private static bool CaseValsContainsRange(Item caseVals) => caseVals.Content switch
    {
        Zig.CaseRangeOne or Zig.CaseRangeCons or Zig.CaseRangeTrail => true,
        Zig.CaseValsCons c => CaseValsContainsRange(c.Arg2),
        _ => false,
    };
    /// <summary>Reject an inclusive range in a tagged-union switch prong — a union's variants are
    /// not ordered, so <c>.a...c</c> is meaningless (and not valid Zig).</summary>
    private static void RejectUnionRange(Item caseVals, ZigUnionInfo info)
    {
        if (CaseValsContainsRange(caseVals))
        {
            throw new IrUnsupportedException(
                $"an inclusive range (`lo...hi`) isn't valid in a switch on the tagged union '{info.Name}' (its variants aren't ordered)");
        }
    }
    /// <summary>Lower a switch EXPRESSION `switch (subj) { v => e, …, else => e }` (Milestone L) to
    /// the C# switch-expression IR (<see cref="SwitchExpr"/>). Each prong must YIELD a value — a
    /// bare-expr body `v => e` lowered at the result <paramref name="sink"/> (so a nested `.member`
    /// / `.{…}` / cast resolves). `else` → the `_` default arm; a multi-value prong `a, b => e`
    /// becomes one arm with both labels (rendered `a or b`). The subject is lowered once. Deferred
    /// (clear error): a block-bodied prong (`=> { … break :blk v; }`, needs the labeled-block
    /// increment) and a tagged-union payload capture `|x|` in expression position.</summary>
    private CExpr LowerSwitchExpr(Item subjectItem, Item prongsItem, CType? sink)
    {
        // A COMPTIME subject folds to the selected prong's value (road-to-zig-std S5) — which is also
        // what makes a `|i|` capture work in expression position, where a RUNTIME switch expression
        // still can't bind one (there is nothing to bind at comptime: the payload is the fold).
        if (SelectComptimeProng(subjectItem, prongsItem, out var ctPayload) is { } ctProng)
        {
            if (ctProng.Expr is not { } ctValue)
            {
                throw new IrUnsupportedException(
                    "zig `switch (@typeInfo(T))` in value position: the selected prong must yield a value "
                    + "(`.int => expr`); a block-bodied prong needs a `const`/`return` statement context");
            }
            EnterComptimeProng(ctProng, ctPayload);
            try { return LowerExprSink(ctValue, sink); }
            finally { ExitComptimeProng(); }
        }
        if (TryFoldComptimeIntSwitch(subjectItem, prongsItem, sink) is { } folded) { return folded; }
        var subjectImpure = _hoistImpureSeen;
        var subject = LowerExpr(subjectItem);
        RejectUnhandledErrors(subject.Type, prongsItem);
        // A tagged union is compared by its tag: the labels below are lowered at the tag enum.
        var union = UnionSubject(subject);
        if (union is { Info: var info, IsPointer: var isPtr })
        {
            subject = new Member(subject, info.TagFieldName, isPtr) { Type = info.TagType };
        }
        var arms = new List<SwitchExprArm>();
        var armValues = new List<(Item, CExpr)>();
        // What each arm hoisted: an arm runs only when selected, so its statements stay with it (task #203).
        var armHoists = new List<List<CStmt>>();
        var hasBlockProng = false;
        foreach (var prongItem in Flatten(prongsItem))
        {
            var pe = DecomposeProng(prongItem);
            // A block prong (`.b => {}`) is a void value, which only a switch that is void altogether takes (see below).
            if (pe is { Block: { } voidBlock, Expr: null, CaptureName: null, Comptime: false } && prongItem.Content is not Zig.InlineProng)
            {
                if (union is { Info: var blockRanged }) { RejectUnionRange(pe.CaseVals, blockRanged); }
                hasBlockProng = true;
                armHoists.Add(new List<CStmt> { WithSwitchBarrier(() => LowerBlock(voidBlock)) });
                var voidValue = new DefaultLit { Type = CType.Void };
                armValues.Add((voidBlock, voidValue));
                arms.Add(new SwitchExprArm(pe.CaseVals.Content is Zig.CaseElse ? null : LowerCaseVals(pe.CaseVals, subject), voidValue));
                continue;
            }
            if (pe is not { Expr: { } peValue, CaptureName: null } || prongItem.Content is Zig.InlineProng)
            {
                throw new IrUnsupportedException(
                    "zig switch-expression prong must yield a value (`v => expr`); a block-bodied prong " +
                    "(a labeled `break :blk v`) is supported only as a full `const`/`var`/`return`/assignment RHS " +
                    "(Milestone Y, part 1), not in a sub-expression; a `|x|` capture in a switch expression is not supported yet");
            }
            if (union is { Info: var ranged }) { RejectUnionRange(pe.CaseVals, ranged); }
            // A jump the arm hoists (`o orelse break`) ends up in the statement switch, and leaves the loop around it.
            var (value, hoisted) = WithSwitchBarrier(() => LowerArmIsolated(() => LowerExprSink(peValue, sink)));
            armHoists.Add(hoisted);
            armValues.Add((peValue, value));
            // `else` → the `_` default arm; otherwise the prong's case values become the arm's
            // labels (a multi-value prong → several, rendered `a or b`), reusing LowerCaseVals so an
            // inclusive range `lo...hi` lowers to a relational-pattern label exactly as in a
            // statement switch.
            arms.Add(pe.CaseVals.Content is Zig.CaseElse
                ? new SwitchExprArm(null, value)
                : new SwitchExprArm(LowerCaseVals(pe.CaseVals, subject), value));
        }
        // A Zig switch over an error set or enum is exhaustive — real zig proves the prongs cover
        // every member, so no `else` is required. dotcc renders an error set as a flat `ushort` and
        // an enum value can hold any backing int, so C# can't prove coverage and rejects the switch
        // EXPRESSION (CS8509 "not all values covered"). Mirror the union-switch fix: with no `else`,
        // collapse the LAST arm to the `_` default — for an exhaustive switch (which valid Zig
        // requires) only that arm's values reach it, so it is semantics-preserving. (Milestone X,
        // part 3b.) A plain integer subject is left alone: there an `else` IS required, so a missing
        // default reflects a genuinely non-exhaustive switch.
        if ((subject.Type.Unqualified is CType.ErrorSetType or CType.Enum || IsZigBoolValue(subject))
            && arms.Count > 0
            && !arms.Any(a => a.Labels is null))
        {
            arms[^1] = arms[^1] with { Labels = null };
        }
        // The result type is the sink, else what the arms meet at.
        var resultType = sink ?? PeerOfArms(armValues);
        // Arms that are all `void` (`_ = switch (u) { .a => bump(), .b => bump() };`) leave a statement switch, run ahead.
        var isVoid = resultType.Unqualified is CType.VoidType
            && arms.All(a => IsVoidValueType(a.Value.Type) || IsUnreachableCallExpr(a.Value));
        if (hasBlockProng && !isVoid)
        {
            throw new IrUnsupportedException(
                "a block-bodied prong in a zig switch expression yields 'void', where the switch yields "
                + $"{resultType.Describe()}; a value from a block (`v => blk: {{… break :blk v;}}`) is supported only as a full "
                + "`const`/`var`/`return`/assignment RHS");
        }
        return isVoid || armHoists.Any(h => h.Count > 0)
            ? HoistedValueSwitch(subject, subjectImpure, arms, armHoists, resultType)
            : new SwitchExpr(subject, arms.Select(a => a with { Value = AtPeerType(a.Value, resultType) }).ToList()) { Type = resultType };
    }
    /// <summary>A switch EXPRESSION over a compile-time-known integer whose prongs a runtime C# switch
    /// expression cannot carry (a <c>|x|</c> capture): std.math.IntFittingRange's
    /// <c>switch (to) { 0 =&gt; 0, else =&gt; |pos_max| 1 + log2(pos_max) }</c>. The subject and every case value
    /// evaluate at compile time, the matching prong's value is lowered with its capture bound to the subject,
    /// and nothing else is. Null when every prong is a plain <c>v =&gt; e</c> (the runtime lowering handles it,
    /// unchanged) or the subject is not comptime-known.</summary>
    private CExpr? TryFoldComptimeIntSwitch(Item subjectItem, Item prongsItem, CType? sink)
    {
        var prongs = Flatten(prongsItem);
        // An all-value switch stays a runtime C# switch, unless a prong is a `@compileError` (std.math.floatMantissaBits'
        // `else => @compileError("unknown floating point type …")`): zig never analyses an unselected prong, so a
        // comptime-known subject must select before any other prong lowers.
        if (prongs.All(IsPlainValueProng) && !prongs.Any(p => DecomposeProng(p).Expr?.Content is Zig.BuiltinCall { Arg2: not null } cb
                                                                && Tok(cb.Arg0) == "@compileError"))
        {
            return null;
        }
        IrModule.CtInt? Eval(Item item)
        {
            using (EnterThrowawayHoist())
            {
                try { return Foresee(LowerExpr(item)) as IrModule.CtInt; }
                catch (IrUnsupportedException) { return null; }
            }
        }
        if (Eval(subjectItem) is not { } subject) { return null; }
        ZigProng? chosen = null;
        foreach (var prongItem in prongs)
        {
            var prong = DecomposeProng(prongItem);
            if (prong.CaseVals.Content is Zig.CaseElse) { chosen ??= prong; continue; }
            foreach (var (lo, hi) in WalkCaseValItems(prong.CaseVals))
            {
                if (Eval(lo) is not { } low || (hi is { } h ? Eval(h) : low) is not { } high) { return null; }
                if (subject.Value >= low.Value && subject.Value <= high.Value) { chosen = prong; goto Selected; }
            }
        }
        Selected:
        if (chosen is null)
        {
            throw new IrUnsupportedException(
                $"zig `switch` over the comptime value {subject.Value}: no prong matches it and there is no `else`");
        }
        if (chosen.Expr is not { } value)
        {
            throw new IrUnsupportedException(
                "zig `switch` over a comptime integer in value position: the selected prong must yield a value (`v => expr`)");
        }
        if (chosen.CaptureName is not { } capture || capture == "_") { return LowerExprSink(value, sink); }
        var prev = _comptimeValues.GetValueOrDefault(capture);
        _comptimeValues[capture] = _ir.SpliceComptimeValue(subject)
            ?? throw new IrUnsupportedException($"zig `switch` capture `|{capture}|`: the comptime subject has no literal form");
        try { return LowerExprSink(value, sink); }
        finally
        {
            if (prev is { } p) { _comptimeValues[capture] = p; } else { _comptimeValues.Remove(capture); }
        }
    }
}
