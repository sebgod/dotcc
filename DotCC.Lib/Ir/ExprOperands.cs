#nullable enable

using System;
using System.Collections.Generic;

namespace DotCC.Ir;

/// <summary>What an expression node needs of one of its operands.</summary>
internal enum OperandUse
{
    /// <summary>Its value, before the node does anything.</summary>
    Value,

    /// <summary>Only where it is: nothing is read out of it, but the pointers and indices that lead there are.</summary>
    Place,

    /// <summary>Its value, if the node comes to it at all: an arm of a conditional, the right side of <c>&amp;&amp;</c>.</summary>
    Maybe,
}

/// <summary>The operands of each expression node and what it needs of them, in one table: whoever asks what an expression
/// reads, or rewrites a part of one, goes through it.</summary>
internal static class ExprOperands
{
    /// <summary>Whether <paramref name="e"/> names an object, not only a value: an lvalue, or a variable, what a pointer
    /// points at, or a part of either. A part of a value is none, whatever the front end says of it.</summary>
    internal static bool NamesObject(CExpr e) => e switch
    {
        VarRef or Index or Unary { Op: UnOp.Deref } => true,
        Paren p => NamesObject(p.Inner),
        Member m => m.Arrow || NamesObject(m.Base),
        TupleIndex t => NamesObject(t.Tuple),
        _ => e.IsLValue,
    };

    /// <summary><paramref name="node"/> with every operand replaced by what <paramref name="map"/> makes of it: the node
    /// itself when it changes none. The operands come in the order in which C# evaluates them.</summary>
    /// <param name="use">What is needed of the node itself. Of a place (<see cref="IsPlace"/>) only the parts that lead there are
    /// operands.</param>
    internal static CExpr Map(CExpr node, OperandUse use, Func<CExpr, OperandUse, CExpr> map)
    {
        CExpr Value(CExpr e) => map(e, OperandUse.Value);
        CExpr Place(CExpr e) => map(e, OperandUse.Place);
        CExpr Maybe(CExpr e) => map(e, OperandUse.Maybe);
        CExpr? Optional(CExpr? e) => e is null ? null : Value(e);
        // An array is the address of its first element to whatever does not take it as a value.
        CExpr Scalar(CExpr e) => map(e, e.Type?.Unqualified is CType.Array ? OperandUse.Place : OperandUse.Value);
        static bool Same(CExpr? a, CExpr? b) => ReferenceEquals(a, b);

        switch (node)
        {
            case Paren n: { var e = map(n.Inner, use); return Same(e, n.Inner) ? n : n with { Inner = e }; }
            case Unary n:
            {
                var e = n.Op is UnOp.AddrOf or UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec ? Place(n.Operand) : Scalar(n.Operand);
                return Same(e, n.Operand) ? n : n with { Operand = e };
            }
            case Binary n:
            {
                var (l, r) = (Scalar(n.Left), n.Op is BinOp.LogAnd or BinOp.LogOr ? Maybe(n.Right) : Scalar(n.Right));
                return Same(l, n.Left) && Same(r, n.Right) ? n : n with { Left = l, Right = r };
            }
            case Assign n:
            {
                var (t, v) = (Place(n.Target), Value(n.Value));
                return Same(t, n.Target) && Same(v, n.Value) ? n : n with { Target = t, Value = v };
            }
            // An array becomes a pointer or a number by its address, and anything else by its value (an optional array).
            case Cast n:
            {
                var e = n.Target.Unqualified is CType.Pointer or CType.Prim ? Scalar(n.Operand) : Value(n.Operand);
                return Same(e, n.Operand) ? n : n with { Operand = e };
            }
            case BitCast n: { var e = Value(n.Operand); return Same(e, n.Operand) ? n : n with { Operand = e }; }
            case CondExpr n:
            {
                var (c, t, f) = (Value(n.Cond), Maybe(n.Then), Maybe(n.Else));
                return Same(c, n.Cond) && Same(t, n.Then) && Same(f, n.Else) ? n : n with { Cond = c, Then = t, Else = f };
            }
            case SwitchExpr n:
            {
                var subject = Value(n.Subject);
                var arms = MapAll(n.Arms, arm => arm.Value, Maybe, (arm, v) => arm with { Value = v });
                return Same(subject, n.Subject) && ReferenceEquals(arms, n.Arms) ? n : n with { Subject = subject, Arms = arms };
            }
            case Index n:
            {
                var (b, i) = (Scalar(n.Base), Value(n.Idx));
                return Same(b, n.Base) && Same(i, n.Idx) ? n : n with { Base = b, Idx = i };
            }
            case Member n: { var b = n.Arrow ? Value(n.Base) : Place(n.Base); return Same(b, n.Base) ? n : n with { Base = b }; }
            case TupleIndex n: { var t = Place(n.Tuple); return Same(t, n.Tuple) ? n : n with { Tuple = t }; }
            case CommaSeq n: { var items = All(n.Items, Value); return ReferenceEquals(items, n.Items) ? n : n with { Items = items }; }
            case CommaOp n: { var items = All(n.Items, Value); return ReferenceEquals(items, n.Items) ? n : n with { Items = items }; }
            case StructInit n:
            {
                var members = MapAll(n.Members, m => m.Value, Value, (m, v) => m with { Value = v });
                return ReferenceEquals(members, n.Members) ? n : n with { Members = members };
            }
            case ArrayValue n: { var elems = All(n.Elems, Value); return ReferenceEquals(elems, n.Elems) ? n : n with { Elems = elems }; }
            case StackArray n: { var elems = All(n.Elems, Value); return ReferenceEquals(elems, n.Elems) ? n : n with { Elems = elems }; }
            case PinnedArray n:
            {
                var (elems, count) = (n.Elems is null ? null : All(n.Elems, Value), Optional(n.Count));
                return ReferenceEquals(elems, n.Elems) && Same(count, n.Count) ? n : n with { Elems = elems, Count = count };
            }
            case TupleNew n: { var elems = All(n.Elements, Value); return ReferenceEquals(elems, n.Elements) ? n : n with { Elements = elems }; }
            case ArrayByValReturn n: { var s = Value(n.Source); return Same(s, n.Source) ? n : n with { Source = s }; }
            case VaArgGet n: { var ap = Place(n.Ap); return Same(ap, n.Ap) ? n : n with { Ap = ap }; }
            case SliceNew n:
            {
                var (p, l) = (Scalar(n.Ptr), Value(n.Len));
                return Same(p, n.Ptr) && Same(l, n.Len) ? n : n with { Ptr = p, Len = l };
            }

            // A function takes an array parameter by value; whatever has no signature here takes the address.
            case Call n:
            {
                var args = Arguments(n.Args, n.ParamTypes ?? (n.CalleeSym?.Type.Unqualified as CType.Func)?.Params);
                return ReferenceEquals(args, n.Args) ? n : n with { Args = args };
            }
            case IndirectCall n:
            {
                var callee = Value(n.Callee);
                var args = Arguments(n.Args, n.ParamTypes ?? (n.Callee.Type?.Unqualified as CType.Func)?.Params);
                return Same(callee, n.Callee) && ReferenceEquals(args, n.Args) ? n : n with { Callee = callee, Args = args };
            }
            case ZigMemCall n: { var args = All(n.Args, Scalar); return ReferenceEquals(args, n.Args) ? n : n with { Args = args }; }
            case ZigListCall n:
            {
                var (list, args) = (Place(n.Recv), All(n.Args, Value));
                return Same(list, n.Recv) && ReferenceEquals(args, n.Args) ? n : n with { Recv = list, Args = args };
            }

            case NullCoalesce n:
            {
                var (l, r) = (Value(n.Left), Maybe(n.Right));
                return Same(l, n.Left) && Same(r, n.Right) ? n : n with { Left = l, Right = r };
            }
            case ErrUnionOk n: { var p = Optional(n.Payload); return Same(p, n.Payload) ? n : n with { Payload = p }; }
            case ErrUnionErr n: { var c = Value(n.Code); return Same(c, n.Code) ? n : n with { Code = c }; }
            case ZigTry n: { var e = Value(n.Inner); return Same(e, n.Inner) ? n : n with { Inner = e }; }
            case ZigCatch n:
            {
                var (u, f) = (Value(n.Union), Maybe(n.Fallback));
                return Same(u, n.Union) && Same(f, n.Fallback) ? n : n with { Union = u, Fallback = f };
            }

            case AllocCall n:
            {
                var (a, f, c) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.Count));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(c, n.Count) ? n : n with { Receiver = a, FbaCtx = f, Count = c };
            }
            case FreeCall n:
            {
                var (a, f, s) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.SliceExpr));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(s, n.SliceExpr) ? n : n with { Receiver = a, FbaCtx = f, SliceExpr = s };
            }
            case CreateCall n:
            {
                var (a, f) = (Optional(n.Receiver), Optional(n.FbaCtx));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) ? n : n with { Receiver = a, FbaCtx = f };
            }
            case DestroyCall n:
            {
                var (a, f, p) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.Ptr));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(p, n.Ptr) ? n : n with { Receiver = a, FbaCtx = f, Ptr = p };
            }
            case ReallocCall n:
            {
                var (a, f, s, c) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.OldSlice), Value(n.NewCount));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(s, n.OldSlice) && Same(c, n.NewCount)
                    ? n : n with { Receiver = a, FbaCtx = f, OldSlice = s, NewCount = c };
            }
            case ResizeCall n:
            {
                var (a, f, s, c) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.OldSlice), Value(n.NewCount));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(s, n.OldSlice) && Same(c, n.NewCount)
                    ? n : n with { Receiver = a, FbaCtx = f, OldSlice = s, NewCount = c };
            }
            case RemapCall n:
            {
                var (a, f, s, c) = (Optional(n.Receiver), Optional(n.FbaCtx), Value(n.OldSlice), Value(n.NewCount));
                return Same(a, n.Receiver) && Same(f, n.FbaCtx) && Same(s, n.OldSlice) && Same(c, n.NewCount)
                    ? n : n with { Receiver = a, FbaCtx = f, OldSlice = s, NewCount = c };
            }

            case LitInt or LitBool or LitFloat or LitStr or LitU16Str or LitU32Str or VarRef or EnumConstRef or SizeOfExpr or OffsetOf
                or StackNew or DefaultLit or NullPtr or NameRef or ErrorExpr or ComptimeFold: return node;
            default: throw new IrUnsupportedException("internal: the operands of " + node.GetType().Name);
        }

        IReadOnlyList<CExpr> Arguments(IReadOnlyList<CExpr> args, IReadOnlyList<CType>? parameters)
        {
            var at = 0;
            return All(args, arg => at++ < parameters?.Count && parameters[at - 1].Unqualified is CType.Array ? Value(arg) : Scalar(arg));
        }
    }

    /// <summary>Whether <paramref name="e"/> names storage: a variable, or a field, an element or a pointee.</summary>
    internal static bool IsPlace(CExpr e) => e switch
    {
        Paren p => IsPlace(p.Inner),
        VarRef { Sym.Kind: SymKind.Var or SymKind.Param } or Member or TupleIndex or Index or Unary { Op: UnOp.Deref } => true,
        _ => false,
    };

    /// <summary>Whether <paramref name="found"/> says so of <paramref name="e"/> or of any expression in it, evaluated for
    /// certain or not.</summary>
    internal static bool Any(CExpr e, Func<CExpr, bool> found)
    {
        if (found(e)) { return true; }
        var any = false;
        Map(e, OperandUse.Value, (operand, _) =>
        {
            any = any || Any(operand, found);
            return operand;
        });
        return any;
    }

    /// <summary>Every item mapped, or the list itself when none changes.</summary>
    private static IReadOnlyList<CExpr> All(IReadOnlyList<CExpr> items, Func<CExpr, CExpr> map) => MapAll(items, e => e, map, (_, e) => e);

    /// <summary>A list whose items each hold an expression, with that expression mapped, or the list itself when none
    /// changes.</summary>
    private static IReadOnlyList<T> MapAll<T>(IReadOnlyList<T> items, Func<T, CExpr> held, Func<CExpr, CExpr> map, Func<T, CExpr, T> holding)
    {
        List<T>? changed = null;
        for (var i = 0; i < items.Count; i++)
        {
            var (old, mapped) = (held(items[i]), map(held(items[i])));
            if (!ReferenceEquals(old, mapped)) { (changed ??= new List<T>(items))[i] = holding(items[i], mapped); }
        }
        return changed ?? items;
    }
}
