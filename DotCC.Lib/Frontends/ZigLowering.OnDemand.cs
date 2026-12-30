#nullable enable

using System.Collections.Generic;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>The comptime engine's E2 (road-to-zig-std, the comptime-engine segment): a function BODY lowered
/// on demand, in the middle of lowering another one, because the interpreter needs it NOW. A comptime
/// value in a lowering-time position (an array extent <c>[lenFor(u8)]u8</c>, a <c>comptime</c> call whose
/// value a type or a folded branch needs) cannot wait for the post-drain fold queue, and its callee is
/// usually not lowered yet: a generic instance drains after pass 2, and a plain function may come later in
/// the file or live in a lazy module.
/// <para>Bodies used to lower only at top level (the W3a re-entrancy rule), because the per-function lowering
/// state is a set of fields. An on-demand body therefore runs inside a <see cref="FnStateScope"/>, which
/// saves every per-function field and the symbol table's function scopes, starts the callee on a clean
/// slate, and puts the caller's state back afterwards. Each body lowers once: every drain skips a body
/// that has already started (<see cref="BeginBody"/>), and a body that is in progress (a recursive
/// demand) is not demanded again, so its comptime call falls back to the deferred fold.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>Every function body whose lowering has started, by a drain or on demand.</summary>
    private readonly HashSet<Symbol> _bodiesStarted = new();

    /// <summary>The root module's pass-2 work list, kept so a body can be demanded before pass 2 reaches
    /// it (a comptime call to a function declared later in the file).</summary>
    private readonly List<(Symbol sym, List<(string name, CType type)> ps, Item body, string? container)> _rootBodies = new();

    /// <summary>Mark <paramref name="sym"/>'s body as started. False when it already was (lowered on demand
    /// earlier, so the drain skips it).</summary>
    private bool BeginBody(Symbol sym) => _bodiesStarted.Add(sym);

    /// <summary>Lower <paramref name="sym"/>'s body now, if this module owns a pending one: a pass-2 body, a
    /// lazily referenced body, a generic instance or a reified method. False when this module has no such
    /// body, or it has already started.</summary>
    internal bool TryLowerBodyOnDemand(Symbol sym)
    {
        if (_bodiesStarted.Contains(sym) || LoweringOf(sym) is not { } lower) { return false; }
        // A body whose on-demand lowering fails is un-marked, so the top-level drain lowers it again and its
        // error surfaces there: a speculative evaluation (TryEvalComptimeIntBody) that demanded it may swallow
        // the exception, and a body left "started" would otherwise never be lowered at all.
        try
        {
            using var _ = new FnStateScope(this);
            BeginBody(sym);
            Attempt(lower);
        }
        catch (IrUnsupportedException)
        {
            _bodiesStarted.Remove(sym);
            throw;
        }
        return true;
    }

    /// <summary>The bodies that functions have at compile time (<see cref="ComptimeBody"/>), null for one that is being
    /// lowered.</summary>
    private readonly Dictionary<Symbol, FuncDef?> _comptimeBodies = new();

    /// <summary>The body of a function that asks <c>@inComptime()</c>, lowered for a <c>comptime</c> call of it, where the
    /// answer is yes. zig analyses a function for each of its calls at compile time, so what the answer settles is settled
    /// in each of the two bodies: an arm, a constant, the size of an array. No program runs this one; only the interpreter
    /// has it (<see cref="IrModule.DemandComptimeBody"/>). Null when this module does not own the function, or is at it.</summary>
    internal FuncDef? ComptimeBody(Symbol sym)
    {
        if (_comptimeBodies.TryGetValue(sym, out var known)) { return known; }
        if (LoweringOf(sym) is not { } lower) { return null; }
        _comptimeBodies[sym] = null;
        try
        {
            using var _ = new FnStateScope(this);
            using var comptime = EnterImpliedComptime();
            Attempt(lower);
        }
        catch (IrUnsupportedException)
        {
            _comptimeBodies.Remove(sym);
            throw;
        }
        return _comptimeBodies[sym];
    }

    /// <summary>Lower a body. When that fails its in-function containers are forgotten with it, so the retry registers them
    /// afresh (it had reported them as duplicates of its own failed attempt).</summary>
    private void Attempt(System.Action lower)
    {
        var localsBefore = new HashSet<string>(_localContainers, System.StringComparer.Ordinal);
        try { lower(); }
        catch (IrUnsupportedException)
        {
            _localContainers.RemoveWhere(name => !localsBefore.Contains(name));
            throw;
        }
    }

    /// <summary>What lowers <paramref name="sym"/>'s body: a pass-2 body, a lazily referenced body, a generic instance or a
    /// reified method, or null when this module has no such body.</summary>
    private System.Action? LoweringOf(Symbol sym)
    {
        // A held reified method body (task #190) moves to its owner's queue first, where the owner's call below finds it.
        ActivateMethod(sym);
        if (_rootBodies.FirstOrDefault(e => ReferenceEquals(e.sym, sym)) is { body: not null } root) { return () => LowerIn(root); }
        if (_pendingModuleBodies.FirstOrDefault(e => ReferenceEquals(e.sym, sym)) is { body: not null } module) { return () => LowerIn(module); }
        if (_pendingInstantiations.FirstOrDefault(p => ReferenceEquals(p.Instance, sym)) is { } inst) { return () => LowerInstantiationBody(inst); }
        if (_pendingReifiedMethods.FirstOrDefault(p => ReferenceEquals(p.Method, sym)) is { } method) { return () => LowerReifiedMethodBody(method); }
        return null;

        void LowerIn((Symbol sym, List<(string name, CType type)> ps, Item body, string? container) entry)
        {
            using var container = EnterContainer(entry.container);
            LowerFnBody(entry.sym, entry.ps, entry.body);
        }
    }

    /// <summary>Saves the per-function lowering state on construction, clears it for a nested body, and
    /// restores it on dispose (<see cref="TryLowerBodyOnDemand"/>). Covers the current function's
    /// identity and return / error set, the container, the ANF hoist buffer, the labeled-block and loop
    /// target stacks, the body-scoped shadow lists, and the symbol table's function scopes and used
    /// names, with the compile-time facts tied to those scopes (<see cref="ZigNameFacts{T}"/>): the nested body
    /// sees neither the locals nor the comptime names of the one it interrupts.</summary>
    private sealed class FnStateScope : System.IDisposable
    {
        private readonly ZigLowering _o;
        private readonly bool _inGenericInstance;
        private readonly CType? _currentFnRet;
        private readonly string _currentFnName;
        private readonly bool _currentFnHasErrdefer;
        private readonly string? _currentContainer;
        private readonly string? _currentConstContainer;
        private readonly HoistBuffer? _hoist;
        private readonly Item? _loopBeingWrapped;
        private readonly int _comptimeBoolCallDepth;
        private readonly int _inlineUnrollDepth;
        private readonly (string Name, CType? Prev)[] _localContainerShadows;
        private readonly string[] _bodyTypeAliases;
        private readonly LabeledBlockTarget[] _labeledBlocks;
        private readonly LabeledLoopTarget[] _labeledLoops;
        private readonly LoopBreakTarget[] _loopBreakTargets;
        private readonly LoopValueTarget[] _loopValues;
        private readonly SymbolTable.SuspendedFunction _symbols;
        private readonly Symbol? _currentFnSym;
        private readonly int _comptimeDepth;
        private readonly int _impliedComptimeDepth;
        private readonly bool _writtenComptime;
        private readonly IrModule.ComptimeMemory? _operandMemory;

        internal FnStateScope(ZigLowering o)
        {
            _o = o;
            _inGenericInstance = o._inGenericInstance;
            _currentFnRet = o._currentFnRet;
            _currentFnName = o._currentFnName;
            _currentFnSym = o._currentFnSym;
            _comptimeDepth = o._comptimeDepth;
            _impliedComptimeDepth = o._impliedComptimeDepth;
            _writtenComptime = o.WrittenComptime;
            _operandMemory = o._ir.OperandMemory;
            _currentFnHasErrdefer = o._currentFnHasErrdefer;
            _currentContainer = o._currentContainer;
            _currentConstContainer = o._currentConstContainer;
            _hoist = o._hoist;
            _loopBeingWrapped = o._loopBeingWrapped;
            _comptimeBoolCallDepth = o._comptimeBoolCallDepth;
            _inlineUnrollDepth = o._inlineUnrollDepth;
            _localContainerShadows = o._localContainerShadows.ToArray();
            _bodyTypeAliases = o._bodyTypeAliases.ToArray();
            _labeledBlocks = o._labeledBlocks.ToArray();
            _labeledLoops = o._labeledLoops.ToArray();
            _loopBreakTargets = o._loopBreakTargets.ToArray();
            _loopValues = o._loopValues.ToArray();
            _symbols = o._symbols.SuspendFunction();

            o._currentFnSym = null;
            o._comptimeDepth = 0;
            o._impliedComptimeDepth = 0;
            o.WrittenComptime = false;
            o._ir.OperandMemory = null;
            o._currentContainer = null;
            o._currentConstContainer = null;
            o._hoist = null;
            o._loopBeingWrapped = null;
            o._comptimeBoolCallDepth = 0;
            o._inlineUnrollDepth = 0;
            o._localContainerShadows.Clear();
            o._bodyTypeAliases.Clear();
            o._labeledBlocks.Clear();
            o._labeledLoops.Clear();
            o._loopBreakTargets.Clear();
            o._loopValues.Clear();
        }

        public void Dispose()
        {
            var o = _o;
            o._inGenericInstance = _inGenericInstance;
            o._currentFnRet = _currentFnRet;
            o._currentFnName = _currentFnName;
            o._currentFnSym = _currentFnSym;
            o._comptimeDepth = _comptimeDepth;
            o._impliedComptimeDepth = _impliedComptimeDepth;
            o.WrittenComptime = _writtenComptime;
            o._ir.OperandMemory = _operandMemory;
            o._currentFnHasErrdefer = _currentFnHasErrdefer;
            o._currentContainer = _currentContainer;
            o._currentConstContainer = _currentConstContainer;
            o._hoist = _hoist;
            o._loopBeingWrapped = _loopBeingWrapped;
            o._comptimeBoolCallDepth = _comptimeBoolCallDepth;
            o._inlineUnrollDepth = _inlineUnrollDepth;
            o._localContainerShadows.Clear();
            o._localContainerShadows.AddRange(_localContainerShadows);
            o._bodyTypeAliases.Clear();
            o._bodyTypeAliases.AddRange(_bodyTypeAliases);
            Restore(o._labeledBlocks, _labeledBlocks);
            Restore(o._labeledLoops, _labeledLoops);
            Restore(o._loopBreakTargets, _loopBreakTargets);
            Restore(o._loopValues, _loopValues);
            o._symbols.ResumeFunction(_symbols);
        }

        /// <summary>Refill <paramref name="stack"/> from a <see cref="Stack{T}.ToArray"/> snapshot (top
        /// first), so the order is what it was.</summary>
        private static void Restore<T>(Stack<T> stack, T[] snapshot)
        {
            stack.Clear();
            for (var i = snapshot.Length - 1; i >= 0; i--) { stack.Push(snapshot[i]); }
        }
    }
}
