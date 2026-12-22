#nullable enable

using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Frontends;

/// <summary>Scope guards for the lowering context that is saved, replaced and restored around a nested
/// lowering — the current container (<see cref="_currentContainer"/>), the container whose consts are being
/// read (<see cref="_currentConstContainer"/>), the ANF hoist buffer (<see cref="_hoist"/> +
/// <see cref="_hoistImpureSeen"/>), a symbol scope, and the comptime depth (<see cref="_comptimeDepth"/>).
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

    /// <summary>Leaves the compile-time region <see cref="EnterComptime"/> entered, on dispose.</summary>
    private readonly ref struct ComptimeScope
    {
        private readonly ZigLowering _owner;

        internal ComptimeScope(ZigLowering owner) => _owner = owner;

        public void Dispose() => _owner._comptimeDepth--;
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
        _comptimeDepth++;
        return new ComptimeScope(this);
    }

    /// <summary>Restores the ANF hoist buffer and its impurity watermark on dispose. See
    /// <see cref="EnterThrowawayHoist"/> / <see cref="EnterFreshHoist"/>.</summary>
    private readonly ref struct HoistScope
    {
        private readonly ZigLowering _owner;
        private readonly List<CStmt>? _savedBuffer;
        private readonly bool _savedImpure;

        internal HoistScope(ZigLowering owner, List<CStmt>? savedBuffer, bool savedImpure)
        {
            _owner = owner;
            _savedBuffer = savedBuffer;
            _savedImpure = savedImpure;
        }

        public void Dispose()
        {
            _owner._hoist = _savedBuffer;
            _owner._hoistImpureSeen = _savedImpure;
        }
    }

    /// <summary>Lower into a THROWAWAY hoist buffer until the guard is disposed — for a lowering whose
    /// statements must never reach an emitted body: an operand read only for its TYPE (<c>@TypeOf</c>,
    /// <c>anytype</c> inference) or only for its comptime VALUE (a type body's condition or const). The
    /// impurity watermark is left as it is, and restored with the buffer.</summary>
    private HoistScope EnterThrowawayHoist()
    {
        var scope = new HoistScope(this, _hoist, _hoistImpureSeen);
        _hoist = new List<CStmt>();
        return scope;
    }

    /// <summary>Install a FRESH hoist buffer at an eval-safe statement point until the guard is disposed —
    /// a new, empty buffer and a cleared impurity watermark (nothing has been evaluated yet in this
    /// statement). The caller reads <see cref="_hoist"/> before disposing to prepend what was hoisted.</summary>
    private HoistScope EnterFreshHoist()
    {
        var scope = new HoistScope(this, _hoist, _hoistImpureSeen);
        _hoist = new List<CStmt>();
        _hoistImpureSeen = false;
        return scope;
    }
}
