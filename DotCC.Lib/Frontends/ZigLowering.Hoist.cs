#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>The ANF statement hoist: a construct that lowers to statements, in a sub-expression, puts them into a
/// per-statement buffer and evaluates to a temp. What the statement evaluates before them keeps its place
/// (<c>ZigLowering.Order.cs</c>). One concern of the <see cref="ZigLowering"/> binder.</summary>
internal sealed partial class ZigLowering
{
    // ---- ANF statement-hoist (the "sub-expression positions" milestone) --------------------------
    //
    // A value-producing construct that lowers to STATEMENTS (a side-effecting/capturing `catch`, a
    // `catch return` / `orelse return`) works at a full RHS (const/var/return/assignment) but not in
    // a SUB-expression (`x + (a catch b())`). The ANF hoist lifts it to a temp before the enclosing
    // statement: `Hoisted` installs a per-statement buffer at each eval-safe point, and the construct
    // appends its pre-statements + a result temp and evaluates to a bare VarRef.

    /// <summary>Lower a statement (via <paramref name="lower"/>) under a fresh ANF hoist buffer, then
    /// prepend any hoisted statements as a brace-less <see cref="Seq"/> (the result temps stay in the
    /// enclosing block scope). A statement with no hoist returns unchanged. Installed only at
    /// eval-safe statement points — NOT a loop condition (re-evaluated per iteration).</summary>
    private CStmt Hoisted(Func<CStmt> lower)
    {
        using var _ = EnterFreshHoist();
        var stmt = lower();
        if (_hoist is not { Count: > 0 } hoisted) { return stmt; }
        if (stmt is ExprStmt whole) { whole.Expr = InOrder(whole.Expr); }
        return new Seq(new List<CStmt>(hoisted) { stmt });
    }

    /// <summary>Lower a statement that evaluates an operand once, ahead of the rest of itself: the condition of an <c>if</c>, the
    /// operand of a <c>switch</c>. What the operand hoists comes before the statement, and what the rest of it hoists stays
    /// where it is.</summary>
    private CStmt AfterOperand(Item operandItem, Func<CExpr, CStmt> rest)
    {
        CExpr operand;
        List<CStmt> before;
        using (EnterFreshHoist())
        {
            operand = LowerExpr(operandItem);
            before = [.. _hoist ?? []];
        }
        var stmt = rest(operand);
        return before.Count == 0 ? stmt : new Seq([.. before, stmt]);
    }

    /// <summary>Finish a sub-expression hoist: append its <paramref name="pre"/>-computing statements and a <c>__anfN</c>
    /// temp that holds <paramref name="value"/> to the statement's buffer, and return what reads the temp. Refused where
    /// nothing can be hoisted (<see cref="RequireHoistable"/>).</summary>
    private CExpr HoistLowered(string what, List<CStmt> pre, CExpr value)
    {
        var buf = RequireHoistable(what);
        buf.AddRange(pre);
        var (fill, held) = Temporary(InOrder(value));
        buf.AddRange(fill);
        buf.Evaluate(held);
        return held;
    }

    /// <summary>A temporary of its own for <paramref name="value"/>: the statements that fill it, and what reads it. A
    /// <c>void</c> value (<c>self.resize(a, 0, false) catch unreachable;</c> over a <c>!void</c>, std.bit_set's deinit, task
    /// #130) has nothing to hold, so it runs as a statement.</summary>
    private (IReadOnlyList<CStmt> Fill, CExpr Held) Temporary(CExpr value)
    {
        if (IsUnreachableCallExpr(value) || value.Type.Unqualified is CType.VoidType) { return ([RunVoid(value)], new DefaultLit { Type = value.Type }); }
        var temp = _symbols.Declare(new Symbol { Name = "__anf" + _anfTempCounter++, Kind = SymKind.Var, Type = value.Type });
        if (IsStringLiteralValue(value)) { _stringLiteralSyms.Add(temp); }
        return ([new DeclStmt(new List<LocalDecl> { new(temp, value) })], new VarRef(temp) { Type = value.Type });
    }

    /// <summary>Return the active hoist buffer, or throw a clear error when a statement-lowering
    /// construct appears where it can't be hoisted (e.g. in a global's initializer). Returning the (non-null) buffer avoids a
    /// null-forgiving deref at the call site.</summary>
    private HoistBuffer RequireHoistable(string what) => _hoist ?? throw new IrUnsupportedException(
        $"zig `{what}` is lowered as a `const`/`var` initializer, `return`, assignment, or expression statement — this position (e.g. a global's initializer) isn't hoistable; bind it to a `const` first");

    /// <summary>Lower one arm of a value <c>if</c> under its own hoist buffer (task #203): a statement the arm hoists (the
    /// early return of <c>c and (opt orelse return false)</c>, a labeled block) runs only when the arm is taken, so it must not join the enclosing statement's buffer, which runs whichever way the test goes.
    /// <paramref name="lowerArm"/> lowers the arm; returns its value and what it hoisted (empty when nothing).</summary>
    private (CExpr Value, List<CStmt> Hoisted) LowerArmIsolated(Func<CExpr> lowerArm)
    {
        // Outside a hoistable position there is no buffer to keep the arm's statements out of: an arm that needs one is
        // rejected there, as before.
        if (_hoist is null)
        {
            using var noHoist = new HoistScope(this, null, records: false);
            return (lowerArm(), new List<CStmt>());
        }
        using (new HoistScope(this, new HoistBuffer(), records: false))
        {
            var value = lowerArm();
            return (value, _hoist is { Count: > 0 } armHoisted ? new List<CStmt>(armHoisted) : new List<CStmt>());
        }
    }

    /// <summary>The statement that fills a result temp from one arm of a value <c>if</c>, switch, block or loop: the arm's
    /// value stored in <paramref name="target"/> at the type of the whole, or, when the arm is <c>unreachable</c> (which has
    /// no value), the trap run where it stands. A temp is never assigned an <c>unreachable</c>. A <c>void</c> result has no
    /// temp (<see cref="ResultTempDecl"/>), so only the arm's effect is left.</summary>
    private CStmt FillFromArm(CExpr target, CExpr value, CType type) => IsUnreachableCallExpr(value)
        ? new ExprStmt(value)
        : type.Unqualified is CType.VoidType
        ? RunVoid(value)
        : new ExprStmt(StoreOf(target, value, type));

    /// <summary>The declaration of a result temp, set to <paramref name="init"/> when given. A <c>void</c> one has no
    /// storage and no C# spelling: the symbol stands for the void value, as a <c>void</c> local does, and only what
    /// <paramref name="init"/> does is left to emit.</summary>
    private static CStmt ResultTempDecl(Symbol temp, CType type, CExpr? init) => type.Unqualified is CType.VoidType
        ? init is null ? new Seq(new List<CStmt>()) : RunVoid(init)
        : new DeclStmt(new List<LocalDecl> { new(temp, init) });

    /// <summary>Run a value where a <c>void</c> one is wanted, for its effect alone: nothing when it has none. A value of
    /// another type is refused, since dropping it would lose it (an error code beside a <c>void</c> arm).</summary>
    private static CStmt RunVoid(CExpr value)
    {
        if (IsUnreachableCallExpr(value)) { return new ExprStmt(value); }
        if (!IsVoidValueType(value.Type))
        {
            throw new IrUnsupportedException($"expected a value of type 'void', found {value.Type.Describe()}");
        }
        return IsErasableVoid(value) ? new Seq(new List<CStmt>()) : new ExprStmt(value);
    }

    /// <summary>A value <c>if</c> an arm of which hoisted statements (<see cref="LowerArmIsolated"/>): no longer a ternary,
    /// but a statement <c>if</c> hoisted ahead of the enclosing statement, each branch running its arm's statements and
    /// filling one result temp, which is the value.</summary>
    private CExpr HoistedValueIf(CExpr cond, CExpr then, List<CStmt> thenPre, CExpr otherwise, List<CStmt> elsePre, CType type)
    {
        var buf = RequireHoistable("value `if` whose arm needs a statement");
        cond = InOrder(cond);
        if (type.Unqualified is CType.VoidType)
        {
            thenPre.Add(RunVoid(then));
            elsePre.Add(RunVoid(otherwise));
            buf.Add(new If(cond, new Block(thenPre), new Block(elsePre)));
            return new DefaultLit { Type = CType.Void };
        }
        var temp = _symbols.Declare(new Symbol { Name = "__anf" + _anfTempCounter++, Kind = SymKind.Var, Type = type });
        if (AreStringLiterals(then, otherwise)) { _stringLiteralSyms.Add(temp); }
        var target = new VarRef(temp) { Type = type, IsLValue = true };
        thenPre.Add(FillFromArm(target, then, type));
        elsePre.Add(FillFromArm(target, otherwise, type));
        buf.Add(new DeclStmt(new List<LocalDecl> { new(temp, null) }));
        buf.Add(new If(cond, new Block(thenPre), new Block(elsePre)));
        return new VarRef(temp) { Type = type };
    }

    /// <summary>A switch expression an arm of which hoisted statements (<see cref="LowerArmIsolated"/>), or whose result is
    /// <c>void</c> (C# has no switch expression of <c>void</c> calls), the switch counterpart of
    /// <see cref="HoistedValueIf"/>: a statement switch hoisted ahead of the enclosing statement, each
    /// section running its arm's statements and filling one result temp.</summary>
    private CExpr HoistedValueSwitch(CExpr subject, IReadOnlyList<SwitchExprArm> arms, IReadOnlyList<List<CStmt>> armHoists, CType type)
    {
        var buf = RequireHoistable("switch expression whose prong needs a statement");
        subject = InOrder(subject);
        var isVoid = type.Unqualified is CType.VoidType;
        var temp = isVoid ? null : _symbols.Declare(new Symbol { Name = "__anf" + _anfTempCounter++, Kind = SymKind.Var, Type = type });
        if (temp is not null && AreStringLiterals(arms.Select(a => a.Value).ToArray())) { _stringLiteralSyms.Add(temp); }
        var sections = new List<SwitchSection>();
        for (var i = 0; i < arms.Count; i++)
        {
            var body = new List<CStmt>(armHoists[i]);
            var value = arms[i].Value;
            // A void result has no value to store.
            body.Add(temp is null
                ? RunVoid(value)
                : FillFromArm(new VarRef(temp) { Type = type, IsLValue = true }, value, type));
            if (!EndsInJump(body)) { body.Add(new Break()); }
            sections.Add(new SwitchSection(arms[i].Labels ?? new List<SwitchLabel> { new SwitchLabel(null) },
                new List<CStmt> { new Block(body) }));
        }
        if (temp is null)
        {
            buf.Add(new Switch(subject, sections));
            return new DefaultLit { Type = CType.Void };
        }
        buf.Add(new DeclStmt(new List<LocalDecl> { new(temp, null) }));
        buf.Add(new Switch(subject, sections));
        return new VarRef(temp) { Type = type };
    }
}
