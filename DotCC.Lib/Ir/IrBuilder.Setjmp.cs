#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

/// <summary>
/// Where a <c>setjmp</c> stands. C allows one only where little is under way when control comes back (C11 7.13.1.1p4): as the
/// controlling expression of a statement, alone, under <c>!</c> or compared with a constant, or as a statement of its own.
/// Programs also keep its value, <c>int r = setjmp(b);</c>, which C leaves undefined and every compiler takes. The binder makes
/// two statements of each: the place where control comes back (<see cref="SetjmpPoint"/>), and the statement that had the call,
/// which reads the value from a variable in its place. <see cref="SetjmpRegions"/> does the rest.
/// </summary>
internal sealed partial class IrBuilder
{
    /// <summary>The calls of <c>&lt;setjmp.h&gt;</c>'s <c>setjmp</c> in the current function that no statement has taken yet, by
    /// identity, since two equal calls are two, and where they are. What is left of them when the function ends is in a place
    /// that dotcc has no way back to.</summary>
    private readonly Dictionary<Call, SrcPos> _setjmpCalls = new(ReferenceEqualityComparer.Instance);

    /// <summary>What the <c>setjmp</c>s of the current function return. One variable does for all of them, since each statement
    /// reads it as soon as control is there. Null in a function without any.</summary>
    private Symbol? _setjmpValue;

    /// <summary>Whether <c>setjmp</c> is something of the program's own in the current scope, a variable or a function: a call of
    /// it is an ordinary one then.</summary>
    private bool SetjmpShadowed() => _symbols.Resolve("setjmp") is { } own && own is not { Kind: SymKind.Func, FromSystemHeader: true };

    /// <summary>See what <paramref name="e"/>, a call of a <c>setjmp</c> or its name, does with it. It must be the object that the
    /// tree gets, since <see cref="TakeSetjmp"/> looks for that.</summary>
    private void NoteSetjmp(CExpr e, SrcPos pos)
    {
        if (e is Call call)
        {
            if (!SetjmpShadowed()) { _setjmpCalls[call] = pos; }
        }
        else if (e is VarRef { Sym.FromSystemHeader: true })
        {
            throw new DotCC.CompileException($"setjmp at {pos}: it can only be called. A longjmp comes back to the call, "
                + "and through a pointer to the function there is none to see (C11 7.13p3 leaves it undefined)");
        }
    }

    /// <summary>Take the <c>setjmp</c> out of <paramref name="e"/>, which reads its value from the variable then. Null, with
    /// <paramref name="e"/> as it was, when it has none, or has one that more is under way around.</summary>
    private SetjmpPoint? TakeSetjmp(ref CExpr e)
    {
        if (_setjmpCalls.Count == 0) { return null; }
        var value = _setjmpValue ?? SetjmpRegions.Local("__sjval", CType.Int);
        Call? call = null;
        CExpr? Take(CExpr x) => x switch
        {
            Call c when _setjmpCalls.ContainsKey(c) => Found(c),
            Paren p => Take(p.Inner) is { } inner ? p with { Inner = inner } : null,
            Cast c => Take(c.Operand) is { } operand ? c with { Operand = operand } : null,
            Unary { Op: UnOp.LogNot or UnOp.Neg or UnOp.Plus or UnOp.BitNot } u => Take(u.Operand) is { } operand ? u with { Operand = operand } : null,
            // What comes after it by C's order of evaluation may do anything.
            Binary b when b.Op is BinOp.LogAnd or BinOp.LogOr || DoesNothing(b.Right) => Take(b.Left) is { } left ? b with { Left = left } : null,
            Binary b when DoesNothing(b.Left) => Take(b.Right) is { } right ? b with { Right = right } : null,
            CondExpr c => Take(c.Cond) is { } tested ? c with { Cond = tested } : null,
            Assign { CompoundOp: null } a when DoesNothing(a.Target) => Take(a.Value) is { } stored ? a with { Value = stored } : null,
            _ => null,
        };
        CExpr Found(Call c)
        {
            call = c;
            return new VarRef(value) { Type = CType.Int, IsLValue = true, Pos = c.Pos };
        }
        if (Take(e) is not { } rest || call is null) { return null; }
        var point = new SetjmpPoint(call.Args[0], value) { Pos = _setjmpCalls[call] };
        _setjmpCalls.Remove(call);
        _setjmpValue = value;
        e = rest;
        return point;
    }

    /// <summary>Whether <paramref name="e"/> has no effect, so that evaluating it again when control comes back makes no
    /// difference.</summary>
    private static bool DoesNothing(CExpr e)
    {
        var nothing = true;
        StmtTree.VisitExpr(e, x => nothing &= x is not (Assign { } or Call or IndirectCall or VaArgGet
            or Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec }), () => nothing = false);
        return nothing;
    }

    /// <summary><paramref name="s"/> as what runs when control comes to <paramref name="point"/>, if there is one.</summary>
    private static CStmt After(SetjmpPoint? point, CStmt s) => point is null ? s : new Seq([point, s]) { Pos = s.Pos };

    /// <summary>A declaration with each <c>setjmp</c> in it ahead of the variable that keeps its value: what is declared before
    /// that one is not initialized again.</summary>
    private CStmt WithSetjmps(CStmt declared)
    {
        if (_setjmpCalls.Count == 0) { return declared; }
        if (declared is Seq q) { return q with { Stmts = q.Stmts.Select(WithSetjmps).ToList() }; }
        if (declared is not DeclStmt d) { return declared; }
        var stmts = new List<CStmt>();
        var variables = new List<LocalDecl>();
        void Declare()
        {
            if (variables.Count > 0) { stmts.Add(d with { Decls = variables }); }
            variables = [];
        }
        foreach (var v in d.Decls)
        {
            if (v.Init is not { } init || TakeSetjmp(ref init) is not { } point) { variables.Add(v); continue; }
            Declare();
            stmts.Add(point);
            variables.Add(v with { Init = init });
        }
        Declare();
        return stmts is [var one] ? one : new Seq(stmts) { Pos = d.Pos };
    }

    /// <summary>The body of a loop that is controlled by a <c>setjmp</c>: control comes back to where the condition is tested,
    /// which is in the body then, ahead of the rest or behind it.</summary>
    private static Block TestedInside(SetjmpPoint point, CExpr cond, CStmt body, bool first)
    {
        var test = new If(new Unary(UnOp.LogNot, cond) { Type = CType.Int }, new Break { Pos = point.Pos }, null) { Pos = point.Pos };
        return new Block(first ? [point, test, body] : [body, point, test]) { Pos = body.Pos };
    }

    /// <summary>A condition that is always true.</summary>
    private static CExpr Always => new LitInt("1", 1) { Type = CType.Int };

    /// <summary>A <c>while</c> loop, whose condition may be a <c>setjmp</c>.</summary>
    private CStmt BuildWhile(CExpr cond, CStmt body)
        => TakeSetjmp(ref cond) is { } point ? new While(Always, TestedInside(point, cond, body, first: true)) : new While(cond, body);

    /// <summary>A <c>for</c> loop, whose condition may be a <c>setjmp</c>.</summary>
    private CStmt BuildFor(CStmt? init, CExpr? cond, CExpr? post, CStmt body)
        => cond is { } tested && TakeSetjmp(ref tested) is { } point
            ? new For(init, null, post, TestedInside(point, tested, body, first: true)) : new For(init, cond, post, body);

    /// <summary>A <c>do</c> loop, whose condition may be a <c>setjmp</c>. A <c>continue</c> goes to the condition, so a body with one
    /// cannot have the condition behind it.</summary>
    private CStmt BuildDoWhile(CStmt body, CExpr cond)
        => !Continues(body) && TakeSetjmp(ref cond) is { } point
            ? new DoWhile(TestedInside(point, cond, body, first: false), Always) : new DoWhile(body, cond);

    /// <summary>Whether <paramref name="s"/> has a <c>continue</c> of the loop around it.</summary>
    private static bool Continues(CStmt s) => s is Continue || s is not (While or DoWhile or For) && s.SubStatements().Any(Continues);

    /// <summary>A <c>setjmp</c> that no statement took is an error: called as a function it would return 0, and the
    /// <c>longjmp</c> would find nobody.</summary>
    private void RejectStraySetjmp()
    {
        if (_setjmpCalls.Count == 0) { return; }
        var where = _setjmpCalls.Values.OrderBy(p => p.Line).ThenBy(p => p.Column).First();
        _setjmpCalls.Clear();
        throw new DotCC.CompileException(
            $"setjmp at {where}: this use of setjmp is not supported. dotcc takes a setjmp call where C11 7.13.1.1 allows one (as the "
            + "controlling expression of an `if`, a `switch` or a loop, alone, negated or compared with a constant, or as a statement of "
            + "its own), and as the value of an initializer or an assignment: `T r = setjmp(env);`.");
    }
}
