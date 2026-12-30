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

    /// <summary>Each <c>comptime var</c> of a struct or an array, and each pointer to one that a function was given at compile
    /// time: what the calls of an operand may write to.</summary>
    private readonly List<Symbol> _comptimeMemory = [];

    /// <summary>Those of <see cref="_comptimeMemory"/> that are in scope.</summary>
    private IReadOnlyList<Symbol> VisibleComptimeMemory()
        => _comptimeMemory.Count == 0 ? [] : _comptimeMemory.FindAll(variable => ReferenceEquals(_symbols.Resolve(variable.Name), variable));

    /// <summary>The operand that <see cref="LowerComptimeOperand"/> computed last, with its value.</summary>
    private (Item Operand, CExpr Value)? _computedOperand;

    /// <summary>A value that a check of a declaration's initializer already computed, for the declaration to take.
    /// Computing it again would run its comptime calls again (a <c>comptime st.take(null)</c> would take twice).</summary>
    private (Item Operand, CExpr Value)? _operandToReuse;

    /// <summary>Lower the operand of a written <c>comptime</c>, at <paramref name="sink"/> when the place has a type. The
    /// value is folded at once where it can be, else after the last body is lowered.</summary>
    private CExpr LowerComptimeOperand(Item operand, CType? sink)
    {
        if (_operandToReuse is { } computed && ReferenceEquals(computed.Operand, operand))
        {
            return computed.Value;
        }
        // Part of an operand around it, which is computed as a whole.
        if (_ir.OperandMemory is not null) { return sink is null ? LowerExpr(operand) : LowerExprSink(operand, sink); }
        _symbols.EnterScope();
        var outer = WrittenComptime;
        WrittenComptime = true;
        _ir.OperandMemory = VisibleComptimeMemory() is { Count: > 0 } variables ? new IrModule.ComptimeMemory { Variables = variables } : null;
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
            _ir.OperandMemory = null;   // all of it is there now: what has not run yet runs in order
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
            _ir.OperandMemory = null;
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
        // The IR types a comparison and an `and` C's `int`.
        var valueType = IsZigBoolValue(inner) ? CType.Bool : inner.Type;
        var type = isVoid ? CType.Int : valueType;
        var result = _symbols.Declare(new Symbol { Name = "__ct" + _anfTempCounter++, Kind = SymKind.Var, Type = type });
        if (isVoid) { ahead.Add(RunVoid(inner)); }
        ahead.Add(new DeclStmt(new List<LocalDecl> { new(result, isVoid ? new LitInt("1", 1) { Type = CType.Int } : inner) }));
        var value = _ir.ResolveComptimeBlock(new Block(ahead), result, out var returned);
        if (returned) { throw new CompileException("zig: function called at runtime cannot return value at comptime"); }
        if (value is null) { throw _ir.ComptimeFoldFailure(inner); }
        if (isVoid) { return new DefaultLit { Type = CType.Void }; }
        return new ComptimeFold(value) { Type = value is LitBool ? CType.Bool : valueType, Resolved = value };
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

    /// <summary>The memory of the operand at hand while everything ahead has run, with how many of its reads are ahead, else
    /// null.</summary>
    private (IrModule.ComptimeMemory Memory, int Ahead)? OpenMemory()
        => _ir.OperandMemory is { Hidden: false } memory ? (memory, memory.Reads.Count) : null;

    /// <summary>What is lowered from here on may not run, may run more than once or is a statement: the operand runs it when it
    /// is computed as a whole, and nothing behind it reads the memory of comptime variables until then.</summary>
    private void LeaveToTheWhole()
    {
        if (_ir.OperandMemory is { } memory) { memory.Hidden = true; }
    }

    /// <summary>Run <paramref name="value"/>, just lowered, which began when <paramref name="open"/> was open and
    /// <paramref name="buffer"/> held <paramref name="before"/>. If part of it was left to the whole, it is that whole, unless
    /// it put statements ahead of itself.</summary>
    private CExpr Run((IrModule.ComptimeMemory Memory, int Ahead)? open, HoistBuffer? buffer, (int Statements, int Operands) before, CExpr value)
    {
        if (open is not var (memory, ahead) || !ReferenceEquals(memory, _ir.OperandMemory) || memory.Hidden && buffer?.Count != before.Statements) { return value; }
        memory.Hidden = false;
        memory.Hidden = !_ir.RunAtItsTurn(memory, value, ahead, MayStore);
        return value;
    }

    /// <summary>Under a written <c>comptime</c>, what <paramref name="lowered"/> is at compile time, so that the side of an
    /// <c>orelse</c>, a <c>catch</c>, an <c>and</c>, an <c>or</c> or an <c>if</c> that is not taken is never lowered. Null
    /// outside one, or when it does not evaluate.</summary>
    private CExpr? KnownUnderComptime(CExpr lowered)
    {
        if (!WrittenComptime) { return null; }
        if (_ir.ResolveComptimeFold(lowered) is { } known && !ReferenceEquals(known, lowered)) { return known; }
        LeaveToTheWhole();
        return null;
    }

    /// <summary>Under a written <c>comptime</c>, the taken arm of an <c>if</c> with an arm that needs statements. Null for
    /// anything else, or when the condition does not evaluate; it is then lowered again, so what it ran is undone.</summary>
    private CExpr? TakenUnderComptime(Item item, CType? sink)
    {
        if (!WrittenComptime || UnwrapGrouped(item).Content is not Zig.IfElseExpr { Arg4: null, Arg7: null } choice) { return null; }
        var before = OpenMemory() is var (memory, _) ? _ir.SaveMemory(memory.Variables) : null;
        CExpr? known;
        using (EnterFreshHoist()) { known = KnownUnderComptime(LowerExpr(choice.Arg2)); }
        if (known is LitBool { Value: var holds } && (holds ? choice.Arg5 : choice.Arg8) is var arm && !IsNoreturnArm(arm))
        {
            return IsLabeledValue(arm) || IsValueControlFlowStmt(arm) ? HoistChoice(arm, sink)
                : sink is null ? LowerExpr(arm) : LowerExprSink(arm, sink);
        }
        before?.Restore();
        LeaveToTheWhole();
        return null;
    }
}
