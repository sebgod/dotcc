#nullable enable

using System;
using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// Operations on atomic objects: by an operator, on an <c>_Atomic</c> lvalue (C11 6.2.6.1p9, 6.5.16.2p3, 6.5.2.4p2), and by a generic
/// function of <c>&lt;stdatomic.h&gt;</c> (7.17.7) or one of GCC's <c>__atomic_*</c> builtins, which dotcc knows by name. Each is one call
/// of the runtime's <c>Atomic</c> with a <c>ref</c> to the object. The memory orders are ignored: every operation there is a full
/// barrier, which is at least what any of them asks for. A pointer cannot be a type argument in C# (CS0306), so the operation is on the
/// <c>nint</c> that its slot holds.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The C# types, besides enums and pointers, that <c>Atomic</c> has every operation for: the scalars of 1, 2, 4 and 8
    /// bytes.</summary>
    private static readonly HashSet<string> _atomicScalars = new(StringComparer.Ordinal)
    {
        "byte", "sbyte", "short", "ushort", "char", "CBool",
        "int", "uint", "long", "ulong", "nint", "nuint", "float", "double",
    };

    /// <summary>The object that <paramref name="place"/> names, spelled <paramref name="bare"/>, as an operation takes it: the text to
    /// take a <c>ref</c> of, and the C# type of what is there.</summary>
    private (string Slot, string Type) AtomicSlot(CExpr place, string bare) => place.Type.IsPointerLowered
        ? (PointerSlot(place, bare), "nint")
        : (bare, Cs(place.Type.Unqualified));

    /// <summary>The C value of an operation on an object of <paramref name="type"/>, whose <paramref name="call"/> gives a pointer as
    /// an <c>nint</c>.</summary>
    private (string Text, int Precedence) AtomicValue(CType type, string call) =>
        type.IsPointerLowered ? ($"({Cs(type.Unqualified)}){call}", PUnary) : (call, PPrimary);

    /// <summary><paramref name="value"/> converted to the <paramref name="type"/> of the object, as an operation takes it.</summary>
    private string AtomicOperand(CExpr value, CType type)
    {
        var text = CoercedArg(value, type.Unqualified);
        return type.IsPointerLowered ? NintValue(text, value) : text;
    }

    /// <summary>The read of the atomic object <paramref name="place"/>, spelled <paramref name="bare"/>.</summary>
    private (string Text, int Precedence) AtomicLoad(CExpr place, string bare)
    {
        var (slot, type) = AtomicSlot(place, bare);
        return AtomicValue(place.Type, $"Atomic.Load<{type}>(ref {slot})");
    }

    /// <summary>The call for <paramref name="e"/>, an assignment to an atomic object or a <c>++</c> or <c>--</c> of one, or null for
    /// any other expression. See <see cref="AtomicValue"/> for its value.</summary>
    private string? AtomicStore(CExpr e) => e switch
    {
        Assign { Target.Type.IsAtomic: true, CompoundOp: { } op } a => AtomicStep(a, op, old: false),
        Assign { Target.Type.IsAtomic: true } a => AtomicCall("Store", a.Target, a.Value),
        Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec, Operand.Type.IsAtomic: true } step =>
            StepOf(step) is var (assign, op) ? AtomicStep(assign, op, old: step.Op is UnOp.PostInc or UnOp.PostDec) : null,
        _ => null,
    };

    /// <summary>The call of <paramref name="operation"/> on the object <paramref name="place"/> with <paramref name="value"/>.</summary>
    private string AtomicCall(string operation, CExpr place, CExpr value)
    {
        var (slot, type) = AtomicSlot(place, BareLValue(place));
        return $"Atomic.{operation}<{type}>(ref {slot}, {AtomicOperand(value, place.Type)})";
    }

    /// <summary>The call for the compound assignment <paramref name="step"/>, which gives the new value of the object, or its
    /// <paramref name="old"/> one. It is an operation of the runtime where that computes what C does (<see cref="IsCSharpCompound"/>).
    /// Any other step is written out, over the value read and the right operand, which is evaluated once, for the runtime's
    /// compare-and-swap loop.</summary>
    private string AtomicStep(Assign step, BinOp op, bool old)
    {
        var type = step.Target.Type.Unqualified;
        if (type is CType.Prim && IsCSharpCompound(step, op) && AtomicOperation(op, old) is { } operation)
        {
            return AtomicCall(operation, step.Target, step.Value);
        }
        var (slot, stored) = AtomicSlot(step.Target, BareLValue(step.Target));
        CExpr held = type.IsPointerLowered
            ? new Cast(type, new NameRef("__old") { Type = CType.Long }) { Type = type }
            : new NameRef("__old") { Type = type, IsLValue = true };
        var by = step.Value.Type.Unqualified;
        var next = Stepped(step with { Value = new NameRef("__arg") { Type = by } }, op, held);
        return $"Atomic.{(old ? "FetchUpdate" : "UpdateFetch")}<{stored}, {Cs(by)}>(ref {slot}, {Sub(step.Value, PAssign)}, "
            + $"static (__old, __arg) => {(type.IsPointerLowered ? NintValue(Expr(next), next) : Expr(next))})";
    }

    /// <summary>The runtime's operation for <c>x op= y</c>, giving the new value of <c>x</c> or its <paramref name="old"/> one, or
    /// null if it has none.</summary>
    private static string? AtomicOperation(BinOp op, bool old)
    {
        var name = op switch
        {
            BinOp.Add => "Add",
            BinOp.Sub => "Sub",
            BinOp.BitAnd => "And",
            BinOp.BitOr => "Or",
            BinOp.BitXor => "Xor",
            _ => null,
        };
        return name is null ? null : old ? "Fetch" + name : name + "Fetch";
    }

    /// <summary>The object that the pointer <paramref name="argument"/> of an atomic function leads to: <c>x</c> for
    /// <c>&amp;x</c>.</summary>
    private static CExpr? AtomicObject(CExpr argument)
    {
        if (Unparen(argument) is Unary { Op: UnOp.AddrOf, Operand: var named }) { return named; }
        CType? type = argument.Type.Unqualified switch
        {
            CType.Pointer p => p.Pointee,
            CType.Array a => a.Element,
            _ => null,
        };
        return type is null ? null : new Unary(UnOp.Deref, argument) { Type = type, IsLValue = true };
    }

    /// <summary>What a generic function of <c>&lt;stdatomic.h&gt;</c> or one of GCC's <c>__atomic_*</c> builtins comes to: a statement, for
    /// a call whose value is unread, and the C value that the function returns. Null for any other call, which goes the ordinary
    /// way.</summary>
    private (string Statement, (string Text, int Precedence) Value)? LowerAtomicCall(Call c)
    {
        var args = c.Args;
        var gnu = c.Callee.StartsWith("__atomic_", StringComparison.Ordinal);
        if (!gnu && !c.Callee.StartsWith("atomic_", StringComparison.Ordinal)) { return null; }
        // GCC's names differ from C11's in the underscores, and in the `_n` of those that take a value and no pointer to one.
        var name = gnu ? c.Callee[2..] : c.Callee;
        if (gnu && name.EndsWith("_n", StringComparison.Ordinal)) { name = name[..^2]; }
        if (!gnu && name.EndsWith("_explicit", StringComparison.Ordinal)) { name = name[..^"_explicit".Length]; }

        // A call of the runtime, whose value may need a conversion; one that tests a flag; and no call at all.
        (string, (string, int)) Of(CType type, string call) => (call, AtomicValue(type, call));
        static (string, (string, int)) Test(string call, string test = "") => (call, ($"((CBool)({call}{test}))", PPrimary));
        static (string, (string, int)) Plain(string text) => ($"_ = {text}", (text, PPrimary));

        switch (name)
        {
            case "atomic_thread_fence": return Of(CType.Void, "Atomic.ThreadFence()");
            case "atomic_signal_fence": return Of(CType.Void, "Atomic.SignalFence()");
            // The flag of GCC's two is one byte, whatever its pointer's type.
            case "atomic_test_and_set" when gnu: return Test($"Atomic.Exchange<byte>(ref *(byte*)({Expr(args[0])}), 1)", " != 0");
            case "atomic_clear" when gnu: return Of(CType.Void, $"Atomic.Store<byte>(ref *(byte*)({Expr(args[0])}), 0)");
            // True for the sizes that the runtime has operations for.
            case "atomic_always_lock_free" or "atomic_is_lock_free" when gnu:
                return Plain(_module?.ConstEval(args[0]) is { } size
                    ? $"((CBool){(size is 1 or 2 or 4 or 8 ? "true" : "false")})"
                    : $"((CBool)({Expr(args[0])} is 1 or 2 or 4 or 8))");
        }
        if (args.Count == 0 || AtomicObject(args[0]) is not { } place) { return null; }
        var type = place.Type.Unqualified;
        var scalar = type.IsPointerLowered || type is CType.Enum || _atomicScalars.Contains(Cs(type));
        switch (name)
        {
            case "atomic_load" when scalar:
            {
                var (slot, stored) = AtomicSlot(place, BareLValue(place));
                return Of(type, $"Atomic.Load<{stored}>(ref {slot})");
            }
            case "atomic_load": return Plain($"({BareLValue(place)})");
            case "atomic_store" when scalar: return Of(CType.Void, AtomicCall("Store", place, args[1]));
            // An initialization is a plain store (7.17.2.2), and so is that of a struct.
            case "atomic_store" or "atomic_init":
            {
                var store = RenderNode(new Assign(null, place with { Type = type }, args[1]) { Type = type });
                return (store.Text, store);
            }
            case "atomic_exchange": return Of(type, AtomicCall("Exchange", place, args[1]));
            case "atomic_compare_exchange_strong" or "atomic_compare_exchange_weak":
            case "atomic_compare_exchange" when gnu:
            {
                var (slot, stored) = AtomicSlot(place, BareLValue(place));
                var expected = AtomicObject(args[1]) is { } held && Cs(held.Type.Unqualified) == Cs(type)
                    ? AtomicSlot(held, BareLValue(held)).Slot : $"*({stored}*)({Expr(args[1])})";
                return Test($"Atomic.CompareExchange<{stored}>(ref {slot}, ref {expected}, {AtomicOperand(args[2], type)})");
            }
            // dotcc's flag is an int (see <stdatomic.h>).
            case "atomic_flag_test_and_set": return Test($"Atomic.Exchange<int>(ref {BareLValue(place)}, 1)", " != 0");
            case "atomic_flag_clear": return Of(CType.Void, $"Atomic.Store<int>(ref {BareLValue(place)}, 0)");
            case "atomic_is_lock_free": return Plain(scalar ? "1" : "0");
        }
        var (fetch, old) = name.StartsWith("atomic_fetch_", StringComparison.Ordinal) ? (name["atomic_fetch_".Length..], true)
            : gnu && name.EndsWith("_fetch", StringComparison.Ordinal) ? (name["atomic_".Length..^"_fetch".Length], false) : ("", false);
        BinOp? op = fetch switch
        {
            "add" => BinOp.Add,
            "sub" => BinOp.Sub,
            "and" => BinOp.BitAnd,
            "or" => BinOp.BitOr,
            "xor" => BinOp.BitXor,
            _ => null,
        };
        return op is { } step ? Of(type, AtomicFetch(place, step, args[1], old)) : null;
    }

    /// <summary>The call for one of the functions that compute: <c>place op= arg</c>, with the argument converted to the object's type
    /// first (7.17.1p5). They count the bytes of a pointer: the binder scales what counts its elements
    /// (<c>IrBuilder.BindAtomicFetch</c>).</summary>
    private string AtomicFetch(CExpr place, BinOp op, CExpr arg, bool old)
    {
        var type = place.Type.Unqualified;
        var operation = AtomicOperation(op, old);
        return type switch
        {
            { IsPointerLowered: true } => $"Atomic.{operation}<nint>(ref {PointerSlot(place, BareLValue(place))}, (nint)({Expr(arg)}))",
            CType.Prim when operation is not null => AtomicCall(operation, place, arg),
            _ => AtomicStep(new Assign(op, place, new Cast(type, arg) { Type = type }) { Type = type, OpType = CType.UsualArithmetic(type, type) }, op, old),
        };
    }
}
