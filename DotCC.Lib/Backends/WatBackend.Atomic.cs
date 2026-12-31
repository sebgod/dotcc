#nullable enable

using System;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// The operators on <c>_Atomic</c> objects in memory (C11 6.2.6.1p9, 6.5.16.2p3, 6.5.2.4p2). In a threaded module each is an atomic
/// instruction, or a compare-and-swap loop, over the object's bytes (<see cref="AtomicBits"/>), as the generic functions are
/// (<see cref="EmitAtomicInstruction"/>). A module without threads has nobody to see a step half done, and takes the plain
/// instructions.
/// </summary>
internal sealed partial class WatBackend
{
    /// <summary>A value that a scratch local holds, where an expression is asked for.</summary>
    private sealed record ScratchRead(string Local) : CExpr;

    /// <summary>Whether another thread may use an object of <paramref name="type"/> while an operator does.</summary>
    private bool IsAtomicAccess(CType type) => _threaded && type.IsAtomic;

    /// <summary>Read the object of <paramref name="type"/> whose address is on the stack.</summary>
    private void EmitLoad(CType type)
    {
        if (!IsAtomicAccess(type)) { Line(LoadInstr(type)); return; }
        Line(AtomicInstr(AtomicBits(type), "load"));
        FromAtomicBits(type);
    }

    /// <summary>Store the value on the stack in the object of <paramref name="type"/> whose address is below it.</summary>
    private void EmitStore(CType type)
    {
        if (!IsAtomicAccess(type)) { Line(StoreInstr(type)); return; }
        ToAtomicBits(type);
        Line(AtomicInstr(AtomicBits(type), "store"));
    }

    /// <summary>Replace the atomic object at the address that <paramref name="addr"/> holds by what <paramref name="step"/> makes of
    /// its value on the stack, and leave the new value there, or the <paramref name="old"/> one. The step runs again when another
    /// thread stored in between, so it must have no effect of its own.</summary>
    private void EmitAtomicUpdate(string addr, CType type, Action step, bool old)
    {
        var bits = AtomicBits(type);
        var seen = AcquireScratch(bits);
        var next = AcquireScratch(type);
        Line("loop $__cas");
        _indent++;
        Line($"local.get {addr}");
        Line(AtomicInstr(bits, "load"));
        Line($"local.tee {seen}");
        FromAtomicBits(type);
        step();
        Line($"local.set {next}");
        Line($"local.get {addr}");
        Line($"local.get {seen}");
        Line($"local.get {next}");
        ToAtomicBits(type);
        Line(AtomicInstr(bits, "rmw.cmpxchg"));
        Line($"local.get {seen}");
        Line($"{ValType(bits)}.ne");
        Line("br_if $__cas");
        _indent--;
        Line("end");
        Line($"local.get {(old ? seen : next)}");
        if (old) { FromAtomicBits(type); }
        ReleaseScratch(type);
        ReleaseScratch(bits);
    }

    /// <summary>The compound assignment <paramref name="a"/> to an atomic object. The right operand is evaluated once.</summary>
    private void EmitAtomicCompound(Assign a, BinOp op)
    {
        var addr = AcquireScratch("addr");
        var by = AcquireScratch(a.Value.Type);
        EmitAddress(a.Target);
        Line($"local.set {addr}");
        EmitExpr(a.Value);
        Line($"local.set {by}");
        EmitAtomicUpdate(addr, a.StoreType, () => EmitCompoundStep(op, a.StoreType, new ScratchRead(by) { Type = a.Value.Type }), old: false);
        ReleaseScratch(a.Value.Type);
        ReleaseScratch("addr");
    }
}
