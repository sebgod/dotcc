#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Frontends;

/// <summary>A zig array read as a VALUE by a loop (GH #432): <c>for (a) |x|</c> walks what <c>a</c> held when the loop
/// started, whatever its body then stores there. dotcc's array is its element pointer, so the loop needs a copy, but only
/// when the body could store to the array: most loops only read, and they walk it in place. The array that an <c>if</c> or a
/// <c>switch</c> captures by value is one too.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>A copy of the array <paramref name="source"/> names. Its declaration and the copying are added to
    /// <paramref name="into"/>.</summary>
    private VarRef ArrayValueCopy(CExpr source, CType.Array type, List<CStmt> into)
    {
        if (type.Count is null)
        {
            throw new IrUnsupportedException($"zig `for`: an array of unknown length ({type.Describe()}) cannot be copied");
        }
        var copy = _symbols.Declare(new Symbol
        {
            Name = "__each" + (_anfTempCounter++).ToString(CultureInfo.InvariantCulture), Kind = SymKind.Var, Type = type,
        });
        into.Add(ArrayValueCopyDecl(copy, type, source));
        return new VarRef(copy) { Type = type, IsLValue = true };
    }

    /// <summary>What binds a by-value capture to its payload, ahead of the lowered <paramref name="body"/> that reads it. An
    /// array payload is the one in the optional or the union, so <paramref name="capture"/> names a copy of it if the body may
    /// store there.</summary>
    private CStmt BindPayload(Symbol capture, CExpr payload, IReadOnlyList<CStmt> body)
    {
        var into = new List<CStmt>();
        var value = payload.Type.Unqualified is CType.Array array && MayStoreTo(payload, new Seq(body)) ? ArrayValueCopy(payload, array, into) : payload;
        into.Add(new DeclStmt(new List<LocalDecl> { new(capture, value) }));
        return into.Count == 1 ? into[0] : new Seq(into);
    }

    /// <summary>The element <paramref name="at"/> of <paramref name="array"/>, as an lvalue.</summary>
    private static CExpr ElementOf(CExpr array, CType.Array type, long at) =>
        new DotCC.Ir.Index(array, new LitInt(at.ToString(CultureInfo.InvariantCulture), at) { Type = CType.Int }) { Type = type.Element, IsLValue = true };

    /// <summary>How the copies of an unrolled <c>inline for</c> read the elements of the array <paramref name="array"/>, walked
    /// by value: in place when nothing can store to it, as the constants a <c>comptime var</c> holds now, else from a
    /// copy, which is added to <paramref name="into"/>.</summary>
    private Func<long, CExpr> ArrayValueElements(CExpr array, CType.Array type, List<CStmt> into)
    {
        if (!IsArrayLvalue(array) || IsUnwritable(array)) { return at => ElementOf(array, type, at); }
        if (_ir.EvalComptimeValue(array) is IrModule.CtArray known)
        {
            var elems = known.Elems.Select(e => _ir.SpliceComptimeValue(e)
                ?? throw new IrUnsupportedException("`inline for` over a comptime array: an element has no static form")).ToList();
            return at => elems[(int)at];
        }
        var copy = ArrayValueCopy(array, type, into);
        return at => ElementOf(copy, type, at);
    }

    /// <summary>True for storage no zig statement can store to: a const binding, or a field or element of one, reached through
    /// no pointer. (A pointer to const only promises that IT does not store.)</summary>
    private bool IsUnwritable(CExpr lvalue) => OwnVariable(lvalue) is { } variable && IsConstBinding(variable);

    /// <summary>The variable whose own storage <paramref name="lvalue"/> names, or null for one reached through a pointer or a
    /// slice, whose storage may be any.</summary>
    private Symbol? OwnVariable(CExpr lvalue) => lvalue switch
    {
        Paren p => OwnVariable(p.Inner),
        _ when PointedArrayPointee(lvalue) is not null => null,
        VarRef v => v.Sym,
        Member { Arrow: false } m => OwnVariable(m.Base),
        TupleIndex t => OwnVariable(t.Tuple),
        DotCC.Ir.Index ix when ix.Base.Type.Unqualified is CType.Array => OwnVariable(ix.Base),
        _ => null,
    };

    /// <summary>Could running <paramref name="body"/> change the array value <paramref name="array"/>? No for a fresh value (a
    /// literal, a call's result) and for one nothing can store to. Otherwise yes, unless every effect in the body is a store
    /// to a variable of its own: a different one than the array's or, for an array reached through a pointer, a scalar
    /// whose address nothing took. A call may store anywhere, and so may whatever this does not know.</summary>
    private bool MayStoreTo(CExpr array, CStmt body)
    {
        if (!IsArrayLvalue(array) || IsUnwritable(array)) { return false; }
        var own = OwnVariable(array);
        return !Spares(body);

        bool SparesTarget(CExpr target) => SparesAll(target) && OwnVariable(target) is { } stored
            && (own is not null
                ? !ReferenceEquals(stored, own)
                : !stored.AddressTaken && stored.Type.Unqualified is (CType.Prim or CType.Enum or CType.Pointer or CType.Slice));

        bool SparesAll(params CExpr?[] parts) => parts.All(part => part switch
        {
            null or LitInt or LitBool or LitFloat or LitStr or NullPtr or DefaultLit or VarRef or EnumConstRef or SizeOfExpr or OffsetOf
                or ComptimeFold => true,
            Assign a => SparesTarget(a.Target) && SparesAll(a.Value),
            Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec } step => SparesTarget(step.Operand),
            Unary u => SparesAll(u.Operand),
            Paren p => SparesAll(p.Inner),
            Cast c => SparesAll(c.Operand),
            BitCast c => SparesAll(c.Operand),
            Binary b => SparesAll(b.Left, b.Right),
            CondExpr c => SparesAll(c.Cond, c.Then, c.Else),
            DotCC.Ir.Index ix => SparesAll(ix.Base, ix.Idx),
            Member m => SparesAll(m.Base),
            NullCoalesce n => SparesAll(n.Left, n.Right),
            SliceNew s => SparesAll(s.Ptr, s.Len),
            StructInit s => s.Members.All(m => SparesAll(m.Value)),
            TupleNew t => t.Elements.All(e => SparesAll(e)),
            TupleIndex t => SparesAll(t.Tuple),
            ErrUnionOk o => SparesAll(o.Payload),
            ErrUnionErr e => SparesAll(e.Code),
            ZigTry t => SparesAll(t.Inner),
            ZigCatch c => SparesAll(c.Union, c.Fallback),
            SwitchExpr s => SparesAll(s.Subject) && s.Arms.All(arm => SparesAll(arm.Value)),
            _ => false,
        });

        bool Spares(CStmt? s) => s switch
        {
            null or Break or Continue or Goto or FallthroughMarker => true,
            Block b => b.Stmts.All(Spares),
            Seq q => q.Stmts.All(Spares),
            Labeled l => Spares(l.Body),
            ExprStmt e => SparesAll(e.Expr),
            DeclStmt d => d.Decls.All(l => SparesAll(l.Init)),
            ArrayDecl a => SparesAll(a.CountExpr) && (a.Inits?.All(e => SparesAll(e)) ?? true),
            Return r => SparesAll(r.Value),
            If i => SparesAll(i.Cond) && Spares(i.Then) && Spares(i.Else),
            While w => SparesAll(w.Cond) && Spares(w.Body),
            DoWhile d => SparesAll(d.Cond) && Spares(d.Body),
            For f => Spares(f.Init) && SparesAll(f.Cond, f.Post) && Spares(f.Body),
            Switch sw => SparesAll(sw.Subject) && sw.Sections.All(section => section.Body.All(Spares)),
            CaseLabelStmt c => Spares(c.Body),
            DeferGuard g => Spares(g.Body) && Spares(g.Cleanup),
            ZigErrorThrow t => SparesAll(t.Code),
            _ => false,
        };
    }
}
