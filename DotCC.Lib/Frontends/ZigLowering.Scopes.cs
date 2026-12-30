#nullable enable

using System.Collections.Generic;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Scope guards for the lowering context that is saved, replaced and restored around a nested
/// lowering — the current container (<see cref="_currentContainer"/>), the container whose consts are being
/// read (<see cref="_currentConstContainer"/>), the ANF hoist buffer (<see cref="_hoist"/>), a symbol scope, and the
/// comptime depth (<see cref="_comptimeDepth"/>).
/// A symbol scope matters most: several <c>Try…</c> helpers catch <see cref="IrUnsupportedException"/> and
/// carry on, so a scope opened by a lowering that threw would otherwise stay open and bind every later name
/// in the wrong place. Each used to be a hand-written
/// save / <c>try</c> / <c>finally</c> restore at every site; a site that forgot the <c>finally</c> would
/// have leaked a nested context into the rest of the compile on the first exception, silently. A guard
/// makes the restore part of the construct: <c>using var _ = EnterContainer(name);</c>.
/// <para>The guards are <c>ref struct</c>s so one can never be boxed, stored in a field, or captured by a
/// lambda — it lives exactly as long as the lexical scope that declared it, which is the whole contract.</para></summary>
internal sealed partial class ZigLowering
{
    /// <summary>Restores <see cref="_currentContainer"/> on dispose. See <see cref="EnterContainer"/>.</summary>
    private readonly ref struct ContainerScope
    {
        private readonly ZigLowering _owner;
        private readonly string? _saved;

        internal ContainerScope(ZigLowering owner, string? saved)
        {
            _owner = owner;
            _saved = saved;
        }

        public void Dispose() => _owner._currentContainer = _saved;
    }

    /// <summary>Restores <see cref="_currentConstContainer"/> on dispose. See <see cref="EnterConstContainer"/>.</summary>
    private readonly ref struct ConstContainerScope
    {
        private readonly ZigLowering _owner;
        private readonly string? _saved;

        internal ConstContainerScope(ZigLowering owner, string? saved)
        {
            _owner = owner;
            _saved = saved;
        }

        public void Dispose() => _owner._currentConstContainer = _saved;
    }

    /// <summary>Closes the symbol scope <see cref="EnterSymbolScope"/> opened, on dispose, by returning the table to the
    /// depth it had before: so disposing twice is harmless (a site whose locals outlive the scope closes it early with
    /// <c>scope.Dispose()</c> and lets the <c>using</c> dispose again), and a scope a nested lowering left open is closed
    /// with it.</summary>
    private readonly ref struct SymbolScope
    {
        private readonly ZigLowering _owner;
        private readonly int _depth;

        internal SymbolScope(ZigLowering owner, int depth)
        {
            _owner = owner;
            _depth = depth;
        }

        public void Dispose() => _owner._symbols.TruncateScopes(_depth);
    }

    /// <summary>Leaves the compile-time region <see cref="EnterComptime"/> or <see cref="EnterImpliedComptime"/> entered, on
    /// dispose.</summary>
    private readonly ref struct ComptimeScope
    {
        private readonly ZigLowering _owner;
        private readonly int _outerImplied;

        internal ComptimeScope(ZigLowering owner)
        {
            _owner = owner;
            _outerImplied = owner._impliedComptimeDepth;
        }

        public void Dispose()
        {
            _owner._comptimeDepth--;
            _owner._impliedComptimeDepth = _outerImplied;
        }
    }

    /// <summary>Re-install the comptime seeds a REIFIED container was instantiated with (road-to-zig-std
    /// G4/G5), around lowering one of its members lazily: a field default materialized in a struct
    /// literal, or a <c>Type.NAME</c> const. Both are stored raw and lowered at the USE site, where the
    /// instantiation's <c>T</c> / <c>cap</c> / <c>n</c> are otherwise out of scope (the method-body drain
    /// re-applies them the same way). A container nested in an instance (std.crypto.sha3's `pub const Options = struct
    /// { delim: u8 = default_delim };` in Keccak, task #161) sees its nearest reified ancestor's seeds, as zig's lexical
    /// scoping gives them. A no-op for any other container.</summary>
    private SymbolScope EnterReifiedSeeds(string container)
    {
        if (ReifiedAncestor(container) is not { } seedsKey || !_reifiedSeeds.TryGetValue(seedsKey, out var seeds))
        {
            return new SymbolScope(this, _symbols.Depth);
        }
        var scope = EnterSymbolScope();
        foreach (var seed in seeds.Types) { BindTypeAlias(seed); }
        foreach (var seed in seeds.Values) { DeclareValueSeed(seed); }
        foreach (var (name, hasValue, value, inner) in seeds.Optionals)
        {
            var sym = _symbols.Declare(new Symbol { Name = name, Kind = SymKind.Var, Type = new CType.Optional(inner) });
            _comptimeOptionalVars[sym] = (hasValue, value, inner);
        }
        if (_reifiedAggregateSeeds.TryGetValue(seedsKey, out var aggregates)) { DeclareAggregateSeeds(aggregates); }
        return scope;
    }

    /// <summary>Open what a member of <paramref name="container"/> lowered at its USE site sees: the comptime seeds of the
    /// instance it is in (<see cref="EnterReifiedSeeds"/>), and the compile-time names of the function it was declared in
    /// (<see cref="BindEnclosingNames"/>).</summary>
    private SymbolScope EnterMemberScope(string container)
    {
        if (!_enclosingNames.ContainsKey(container)) { return EnterReifiedSeeds(container); }
        var scope = EnterSymbolScope();
        BindEnclosingNames(container);
        _ = EnterReifiedSeeds(container);   // inside, so the seeds win; closed with the outer scope
        return scope;
    }

    /// <summary>Make <paramref name="container"/> the current container until the returned guard is
    /// disposed — the scope <c>@This()</c>, a <c>Self</c> alias, a nested type name and a sibling method
    /// resolve in.</summary>
    private ContainerScope EnterContainer(string? container)
    {
        var scope = new ContainerScope(this, _currentContainer);
        _currentContainer = container;
        return scope;
    }

    /// <summary>Make <paramref name="container"/> the container whose consts a bare name resolves to (a sibling
    /// const, Milestone R part 6) until the returned guard is disposed; null clears it.</summary>
    private ConstContainerScope EnterConstContainer(string? container)
    {
        var scope = new ConstContainerScope(this, _currentConstContainer);
        _currentConstContainer = container;
        return scope;
    }

    /// <summary>Open a symbol scope until the returned guard is disposed: names declared meanwhile (captures, loop
    /// indices, seeds) go out of scope with it, also when the lowering inside throws.</summary>
    private SymbolScope EnterSymbolScope()
    {
        var scope = new SymbolScope(this, _symbols.Depth);
        _symbols.EnterScope();
        return scope;
    }

    /// <summary>Lower at compile time until the returned guard is disposed: a call made meanwhile runs in the
    /// interpreter rather than counting as a runtime call (task #92). Nests.</summary>
    private ComptimeScope EnterComptime()
    {
        var scope = new ComptimeScope(this);
        _comptimeDepth++;
        return scope;
    }

    /// <summary><see cref="EnterComptime"/> for what runs at compile time without a <c>comptime</c> around it that the program
    /// spells: the body of a type-returning function, or one lowered for a <c>comptime</c> call (<see cref="ComptimeBody"/>).
    /// Only there does zig take the question <c>@inComptime()</c> and answer it with yes (<see cref="InComptime"/>).</summary>
    private ComptimeScope EnterImpliedComptime()
    {
        var scope = new ComptimeScope(this);
        _impliedComptimeDepth = ++_comptimeDepth;
        return scope;
    }

    /// <summary><see cref="EnterImpliedComptime"/> for the argument of a <c>comptime</c> parameter, unless there is a
    /// <c>comptime</c> around the call.</summary>
    private ComptimeScope EnterComptimeArgument() => _comptimeDepth > _impliedComptimeDepth ? EnterComptime() : EnterImpliedComptime();

    /// <summary>The value of something that zig does not evaluate at compile time, when it can be told ahead of the run: of a
    /// call that the program makes, not of one that <c>comptime</c> makes. Null when it cannot. What a function settles by the
    /// answer of one that asks <c>@inComptime()</c> is another thing at compile time, as if it asked itself.</summary>
    private IrModule.ComptimeValue? Foresee(CExpr value)
    {
        if (_comptimeDepth > 0 || _loweringForComptimeEval > 0) { return _ir.EvalComptimeValue(value); }
        var foreseen = _ir.ForeseeValue(value, out var asked);
        if (asked && _currentFnSym is { } settled) { _ir.AsksInComptime.Add(settled); }
        return foreseen;
    }

    /// <summary>zig's <c>@inComptime()</c> where it stands. A function that asks it has two bodies: no is the answer in the
    /// one the program runs, which notes that there is the other (<see cref="ComptimeBody"/>), and yes in that one.</summary>
    private bool InComptime()
    {
        if (_comptimeDepth > _impliedComptimeDepth || _loweringForComptimeEval > 0)
        {
            throw new CompileException("zig: redundant '@inComptime' in comptime scope");
        }
        if (_comptimeDepth > 0) { return true; }
        if (_currentFnSym is { } asking) { _ir.AsksInComptime.Add(asking); }
        return false;
    }

    /// <summary>Restores the ANF hoist buffer on dispose. See <see cref="EnterThrowawayHoist"/> / <see cref="EnterFreshHoist"/> /
    /// <see cref="EnterNoHoist"/>.</summary>
    private readonly ref struct HoistScope
    {
        private readonly ZigLowering _owner;
        private readonly HoistBuffer? _savedBuffer;
        private readonly IrModule.ComptimeMemory? _savedMemory;

        /// <summary><paramref name="isThrowaway"/>: what is lowered here is only looked at, so no part of it runs.</summary>
        internal HoistScope(ZigLowering owner, HoistBuffer? buffer, bool isThrowaway = false)
        {
            _owner = owner;
            _savedBuffer = owner._hoist;
            _savedMemory = owner._ir.OperandMemory;
            owner._hoist = buffer;
            if (isThrowaway) { owner._ir.OperandMemory = _savedMemory?.ButHidden(); }
        }

        public void Dispose()
        {
            _owner._hoist = _savedBuffer;
            _owner._ir.OperandMemory = _savedMemory;
        }
    }

    /// <summary>Lower into a THROWAWAY hoist buffer until the guard is disposed — for a lowering whose
    /// statements must never reach an emitted body: an operand read only for its TYPE (<c>@TypeOf</c>,
    /// <c>anytype</c> inference) or only for its comptime VALUE (a type body's condition or const).</summary>
    private HoistScope EnterThrowawayHoist() => new(this, new HoistBuffer(), isThrowaway: true);

    /// <summary>What <paramref name="expr"/> lowers to, for a question about its value that is asked instead of evaluating it. Null
    /// when it needs statements ahead of itself: those are to run, whatever value is left behind them
    /// (<c>if (c) 4 else return</c> is a 4).</summary>
    private CExpr? LoweredAlone(Item expr)
    {
        using var hoist = EnterThrowawayHoist();
        var value = LowerExpr(expr);
        return _hoist is { Count: > 0 } ? null : value;
    }

    /// <summary>Install a FRESH hoist buffer at an eval-safe statement point until the guard is disposed: nothing has been
    /// evaluated yet in this statement. The caller reads <see cref="_hoist"/> before disposing to prepend what was
    /// hoisted.</summary>
    private HoistScope EnterFreshHoist() => EnterHoist(new HoistBuffer());

    /// <summary><see cref="EnterFreshHoist"/> for a caller that adds to <paramref name="buffer"/> itself.</summary>
    private HoistScope EnterHoist(HoistBuffer buffer) => new(this, buffer);

    /// <summary>Nothing hoists until the guard is disposed: a statement inside a block that is a value starts for itself, and
    /// what it needs first is not to run ahead of the statement that the block is in.</summary>
    private HoistScope EnterNoHoist() => new(this, null);
}
