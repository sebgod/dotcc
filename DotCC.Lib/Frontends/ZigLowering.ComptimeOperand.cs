#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>zig's <c>comptime E</c> (GH #164): all of <c>E</c> is computed at compile time, so no call of it is left in the
/// program, a side that zig never analyses is never lowered, and what it needs ahead of itself is run by the interpreter.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>Whether what is being lowered is part of the operand of a <c>comptime</c> that the program spells. The body of
    /// a function that the operand calls is not, nor is a const's initializer that is lowered for a use of its own.</summary>
    private bool WrittenComptime { get; set; }

    /// <summary>The calls and the reads of <c>comptime var</c> parts that the operand has evaluated so far, in the order zig
    /// runs them, none of them computed yet. Null outside an operand, and in what may not run or runs more than once (an arm,
    /// a statement, a throwaway lowering). See <see cref="SettleComptime"/>.</summary>
    private List<CExpr>? _unsettled;

    /// <summary>The operand that <see cref="LowerComptimeOperand"/> computed last, with its value.</summary>
    private (Item Operand, CExpr Value)? _computedOperand;

    /// <summary>A value that a check of a declaration's initializer already computed, for the declaration to take, once.
    /// Computing it again would run its comptime calls again (a <c>comptime st.take(null)</c> would take twice).</summary>
    private (Item Operand, CExpr Value)? _operandToReuse;

    /// <summary>Lower the operand of a written <c>comptime</c>, at <paramref name="sink"/> when the place has a type. The
    /// value is folded at once where it can be, else after the last body is lowered.</summary>
    private CExpr LowerComptimeOperand(Item operand, CType? sink)
    {
        if (_operandToReuse is { } computed && ReferenceEquals(computed.Operand, operand))
        {
            _operandToReuse = null;
            return computed.Value;
        }
        // What an operand around this one has written before it runs first.
        SettleComptime();
        _symbols.EnterScope();
        var outer = WrittenComptime;
        var outerUnsettled = _unsettled;
        WrittenComptime = true;
        _unsettled ??= [];
        try
        {
            CExpr inner;
            List<CStmt> ahead;
            using (EnterComptime())
            using (EnterFreshHoist())
            {
                inner = sink is null ? LowerExpr(operand) : LowerExprSink(operand, sink);
                ahead = [.. _hoist ?? []];
            }
            if (ahead.Count > 0) { return Computed(operand, RunComptimeOperand(inner, ahead)); }
            // A string literal, or a name of known text, is a pointer to static bytes, which `comptime` leaves as it is. Its
            // value as an array would be a copy in the frame, which a pointer to it may outlive.
            var isLiteral = IsStringLiteralValue(inner);
            if (isLiteral && AsBytes(TryEvalComptime(operand)) is not null) { return inner; }
            // A call of the runtime library (the curated `Alignment.fromByteUnits` carrier) is none that the interpreter runs:
            // it stays as it is, its arguments as written.
            if (sink is not null && inner is Call { CalleeSym: null } && inner.Type.Unqualified is not CType.Prim) { return inner; }
            var fold = new ComptimeFold(inner) { Type = inner.Type };
            // Evaluated NOW when it can be (the comptime engine's E2 lowers a pending callee on demand),
            // so a position that needs the value during lowering has it; otherwise after the drain.
            if (_ir.ResolveComptimeFold(inner) is { } now)
            {
                if (isLiteral) { return inner; }
                // A folded `a or b` is zig's `bool`, though the IR types the operator C's `int`.
                if (now is LitBool) { return Computed(operand, new ComptimeFold(inner) { Type = CType.Bool, Resolved = now }); }
                fold.Resolved = now;
                return Computed(operand, fold);
            }
            // At a typed place, an aggregate or a curated value (the runtime `Alignment` carrier) that does not fold is a
            // pure expression, which stays as it is.
            if (sink is not null && inner.Type.Unqualified is not CType.Prim) { return inner; }
            _pendingComptimeFolds.Add(fold);
            return fold;
        }
        finally
        {
            WrittenComptime = outer;
            _unsettled = outerUnsettled;
            _symbols.ExitScope();
        }
    }

    /// <summary>Note that <paramref name="operand"/> has been computed to <paramref name="value"/>.</summary>
    private CExpr Computed(Item operand, CExpr value)
    {
        _computedOperand = (operand, value);
        return value;
    }

    /// <summary>The value of a <c>comptime</c> operand that needs the statements <paramref name="ahead"/> of itself (a
    /// <c>catch |e|</c>, a jump in a fallback): the interpreter runs them, and none of them is in the program.</summary>
    private CExpr RunComptimeOperand(CExpr inner, List<CStmt> ahead)
    {
        var isVoid = IsVoidValueType(inner.Type);
        var type = isVoid ? CType.Int : inner.Type;
        var result = _symbols.Declare(new Symbol { Name = "__ct" + _anfTempCounter++, Kind = SymKind.Var, Type = type });
        if (isVoid) { ahead.Add(RunVoid(inner)); }
        ahead.Add(new DeclStmt(new List<LocalDecl> { new(result, isVoid ? new LitInt("1", 1) { Type = CType.Int } : inner) }));
        var value = _ir.ResolveComptimeBlock(new Block(ahead), result, out var returned);
        if (returned) { throw new CompileException("zig: function called at runtime cannot return value at comptime"); }
        if (value is null) { throw _ir.ComptimeFoldFailure(inner); }
        if (isVoid) { return new DefaultLit { Type = CType.Void }; }
        return new ComptimeFold(value) { Type = value is LitBool ? CType.Bool : inner.Type, Resolved = value };
    }

    /// <summary>Nothing is under a written <c>comptime</c> until the guard is disposed.</summary>
    private WrittenComptimeScope LeaveWrittenComptime() => new(this);

    /// <summary>Restores <see cref="WrittenComptime"/> on dispose.</summary>
    private readonly struct WrittenComptimeScope : System.IDisposable
    {
        private readonly ZigLowering _owner;
        private readonly bool _saved;

        internal WrittenComptimeScope(ZigLowering owner)
        {
            _owner = owner;
            _saved = owner.WrittenComptime;
            owner.WrittenComptime = false;
        }

        public void Dispose() => _owner.WrittenComptime = _saved;
    }

    /// <summary>Note <paramref name="value"/>, a call or a read that the operand of a <c>comptime</c> has just lowered.</summary>
    private CExpr Unsettled(CExpr value)
    {
        _unsettled?.Add(value);
        return value;
    }

    /// <summary>Compute what the operand has written so far, in that order, before a value of it is asked for while it is
    /// still being lowered. Each is computed once: the value of the whole takes what is computed here.</summary>
    private void SettleComptime()
    {
        if (_unsettled is not { Count: > 0 } written) { return; }
        CExpr[] due = [.. written];
        written.Clear();
        foreach (var part in due) { _ir.SettleComptimeValue(part); }
    }

    /// <summary>Under a written <c>comptime</c>, what <paramref name="lowered"/> is at compile time, so that the side of an
    /// <c>orelse</c>, a <c>catch</c>, an <c>and</c> or an <c>or</c> that is not taken is never lowered. Null outside one, or
    /// when it does not evaluate.</summary>
    private CExpr? KnownUnderComptime(CExpr lowered)
    {
        if (!WrittenComptime) { return null; }
        SettleComptime();
        return _ir.ResolveComptimeFold(lowered) is { } known && !ReferenceEquals(known, lowered) ? known : null;
    }
}
