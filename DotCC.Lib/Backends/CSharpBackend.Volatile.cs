#nullable enable

using System;
using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// Reads of and stores to <c>volatile</c> objects, each of which happens where the program has it (C11 6.7.3p7): through
/// <c>Volatile.Read</c> and <c>Volatile.Write</c>, or through the runtime's <c>Atomic</c> for a type these have no overload for. An
/// assignment has a value in C (6.5.16p3) and <c>Volatile.Write</c> returns none, so a store whose value something reads goes
/// through the runtime as well. (An <c>_Atomic</c> object has operations of its own.)
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The C# types <c>System.Threading.Volatile</c> has a Read/Write overload for.</summary>
    private static readonly HashSet<string> _volatileOverloads = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "nint", "nuint", "float", "double",
    };

    /// <summary>Whether a volatile access of <paramref name="t"/> goes through
    /// <c>System.Threading.Volatile</c>; a struct, union or enum (CPython's volatile
    /// <c>_PyOnceFlag</c>-like aggregates) has no overload (CS0452) and uses the generic
    /// <c>Atomic.VolatileLoad</c> / <c>VolatileStore</c> instead.</summary>
    private bool HasVolatileOverload(CType t) => _volatileOverloads.Contains(Cs(t.Unqualified));

    /// <summary>The slot of the pointer that the lvalue <paramref name="pointer"/> names, spelled <paramref name="bare"/>, as an
    /// <c>nint</c> to take a <c>ref</c> of: neither a pointer nor a function pointer can be a type argument (CS0306).</summary>
    private string PointerSlot(CExpr pointer, string bare) =>
        StoredAsNint(pointer) ? bare
        : RootsAtGlobal(pointer) ? $"*(nint*){Sub(new Unary(UnOp.AddrOf, pointer) { Type = new CType.Pointer(pointer.Type) }, PUnary)}"
        : $"*(nint*)&{bare}";

    // ---- bit-fields ------------------------------------------------------

    /// <summary>Whether an access of the lvalue <paramref name="lvalue"/> is fenced where it is made. A bit-field is a
    /// property, which has no <c>ref</c>: its volatile access is inside the accessor (<see cref="BitFieldAccessor"/>), so it
    /// is read and stored as a plain one is.</summary>
    private bool FencedWhereAccessed(CExpr lvalue) =>
        lvalue.Type.IsVolatile && !(Unparen(lvalue) is Member m && _module?.FieldOf(m) is { IsBitField: true });

    /// <summary>The name of the accessor with the volatile access of the plain bit-field <paramref name="field"/>, which C
    /// reserves.</summary>
    private static string VolatileAccessorName(string field) => "__volatile_" + field;

    // ---- reads -----------------------------------------------------------

    /// <summary>Render a READ of an lvalue, fencing it when the lvalue's type is
    /// qualified: atomic → seq-cst <c>Atomic.Load</c>, volatile →
    /// <c>Volatile.Read</c>, neither → the bare text at its natural precedence.</summary>
    private (string, int) QualifiedRead(CExpr lv, string bare, int barePrec) =>
        lv.Type.IsAtomic ? AtomicLoad(lv, bare)
        : !FencedWhereAccessed(lv) ? (bare, barePrec)
        : lv.Type.IsPointerLowered ? ($"({Cs(lv.Type.Unqualified)}){VolatileRead(PointerSlot(lv, bare))}", PUnary)
        : HasVolatileOverload(lv.Type) ? (VolatileRead(bare), PPrimary)
        : ($"Atomic.VolatileLoad(ref {bare})", PPrimary);

    /// <summary>The fenced read of a volatile lvalue text: C's volatile read.</summary>
    private static string VolatileRead(string lv) => $"global::System.Threading.Volatile.Read(ref {lv})";

    /// <summary>The text of a member access's base. A <c>.</c> member of a volatile struct or union
    /// is reached through the aggregate's own storage: the member itself is the volatile access (it
    /// carries the qualifier, C11 6.5.2.3p3), and a whole-value Atomic.VolatileLoad would be a copy
    /// a store cannot assign (CS1612; signalmodule.c's <c>wakeup.fd = fd</c>).</summary>
    private string MemberBaseText(Member m)
    {
        if (m.Arrow || !m.Base.IsLValue || !m.Base.Type.IsVolatile || HasVolatileOverload(m.Base.Type))
        {
            return Sub(m.Base, PPostfix);
        }
        var storage = BareLValue(m.Base);
        return Unparen(m.Base) is Unary { Op: UnOp.Deref } ? $"({storage})" : storage;
    }

    // ---- stores ----------------------------------------------------------

    /// <summary>The plain assignment <paramref name="a"/> to a volatile object. <paramref name="valueRead"/> says whether something
    /// reads its value, which is the stored one.</summary>
    private (string Text, int Precedence) VolatileStore(Assign a, bool valueRead)
    {
        var type = a.Target.Type.Unqualified;
        var (place, stored) = (BareLValue(a.Target), Coerced(a.Value, a.Target.Type));
        if (type.IsPointerLowered) { (place, stored) = (PointerSlot(a.Target, place), NintValue(stored, a.Value)); }
        if (!valueRead && (type.IsPointerLowered || HasVolatileOverload(type)))
        {
            return ($"global::System.Threading.Volatile.Write(ref {place}, {stored})", PPrimary);
        }
        return type.IsPointerLowered
            ? ($"({Cs(type)})Atomic.VolatileStore<nint>(ref {place}, {stored})", PUnary)
            : ($"Atomic.VolatileStore<{Cs(type)}>(ref {place}, {stored})", PPrimary);
    }

    /// <summary>The value of <c>++</c>/<c>--</c> of a volatile object: the new one of a prefix operator, the old one of a postfix
    /// one.</summary>
    private (string Text, int Precedence) VolatileStep(Unary step)
    {
        if (step.Op is UnOp.PreInc or UnOp.PreDec) { return VolatileStore(SteppingAssign(step), valueRead: true); }
        var type = step.Operand.Type.Unqualified;
        if (type.IsPointerLowered) { return SteppedValue(step); }
        // The old value cannot be told from the new one in every type (`_Bool`, `float`), so the runtime keeps it.
        var old = new NameRef("__old") { Type = type, IsLValue = true };
        var next = Expr(SteppingAssign(step with { Operand = old }).Value);
        return ($"Atomic.VolatileFetchUpdate<{Cs(type)}>(ref {BareLValue(step.Operand)}, static __old => {next})", PPrimary);
    }

    /// <summary>The store to a volatile object that <paramref name="e"/> is, where nothing reads its value, or null if it is none.
    /// A place that is stored to in another way than by its address keeps that.</summary>
    private string? VolatileEffect(CExpr e)
    {
        var store = e switch
        {
            Assign { Target.Type.IsAtomic: false } a when FencedWhereAccessed(a.Target) => a with { Target = Placed(a.Target) },
            Unary { Op: UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec, Operand.Type.IsAtomic: false } step
                when FencedWhereAccessed(step.Operand) => SteppingAssign(step with { Operand = Placed(step.Operand) }),
            _ => null,
        };
        if (store is null || IsZeroSizeAccess(store.Target) || StoreThroughProperty(store.Target) is not null) { return null; }
        return VolatileStore(store.CompoundOp is { } op ? WrittenOut(store, op) : store, valueRead: false).Text;
    }
}
