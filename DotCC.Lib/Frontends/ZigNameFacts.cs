#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using DotCC.Ir;

namespace DotCC.Frontends;

/// <summary>What <see cref="ZigNameFacts{T}"/> offers whatever its value type: handing a function's own names on.</summary>
internal interface IZigNameFacts
{
    /// <summary>The names bound inside the current function, as an action that binds them again in the scope open when it
    /// runs; null when there are none.</summary>
    Action? CaptureLocal();
}

/// <summary>What the binder knows at compile time about names that have no symbol, or besides their symbol: that <c>T</c>
/// is a type, <c>a</c> a known allocator, <c>lib</c> an import. One map per kind of fact.
/// <para>Such a fact is scoped as a symbol is (GH #404). <see cref="Bind"/> ties it to the innermost scope of the unit's
/// <see cref="SymbolTable"/>: it goes when that scope closes, it is set aside while another body lowers in the middle of
/// this one, and a symbol of the same name declared further in hides it. Before, a <c>const</c> of one function answered
/// for a parameter of the same name in the next.</para>
/// <para>The indexer and <see cref="Remove"/> change the map without tying anything: they are for a caller that puts the
/// old entry back itself, because what it binds has to outlive the scope it is met in (a type-returning function's body)
/// or because there is no scope.</para></summary>
internal sealed class ZigNameFacts<T> : IZigNameFacts where T : notnull
{
    private readonly SymbolTable _symbols;
    private readonly Func<T, bool>? _outlivesFunction;
    private readonly Dictionary<string, Fact> _facts = new(StringComparer.Ordinal);

    /// <summary>A fact and how many scopes were open when it was bound (one is file scope).</summary>
    private readonly record struct Fact(T Value, int Depth);

    /// <summary>A map over the scopes of <paramref name="symbols"/>. <paramref name="outlivesFunction"/> says which facts a
    /// struct declared in a function may use in its own methods; the default is all of them, as they are compile-time
    /// known.</summary>
    internal ZigNameFacts(SymbolTable symbols, Func<T, bool>? outlivesFunction = null)
    {
        _symbols = symbols;
        _outlivesFunction = outlivesFunction;
    }

    /// <summary>The fact about <paramref name="name"/>, unless a symbol declared further in hides it.</summary>
    internal bool TryGetValue(string name, [MaybeNullWhen(false)] out T value)
    {
        if (_facts.TryGetValue(name, out var fact) && !_symbols.IsDeclaredInside(name, fact.Depth))
        {
            value = fact.Value;
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Is there a visible fact about <paramref name="name"/>?</summary>
    internal bool ContainsKey(string name) => TryGetValue(name, out _);

    /// <summary>The fact about <paramref name="name"/>, or the type's default (null for a class).</summary>
    internal T? GetValueOrDefault(string name) => TryGetValue(name, out var value) ? value : default;

    /// <summary>Was the fact about <paramref name="name"/> bound inside a function?</summary>
    internal bool IsLocal(string name) => _facts.TryGetValue(name, out var fact) && fact.Depth > 1;

    /// <summary>A name with the fact <paramref name="value"/>, or null.</summary>
    internal string? NameOf(T value)
        => _facts.Keys.FirstOrDefault(name => TryGetValue(name, out var known) && EqualityComparer<T>.Default.Equals(known, value));

    /// <summary>Bind a fact for as long as the innermost scope is open.</summary>
    internal void Bind(string name, T value) => Tied(name, new Fact(value, _symbols.Depth));

    /// <summary>Let <paramref name="name"/> have no fact of this kind for as long as the innermost scope is open.</summary>
    internal void Hide(string name) => Tied(name, null);

    /// <summary>Bind a fact about a file-scope name, met while a function is being lowered.</summary>
    internal void BindAtFileScope(string name, T value) => _facts[name] = new Fact(value, 1);

    /// <summary>The fact about a name known to have one; set, a fact the caller takes back itself (see the class
    /// remarks).</summary>
    internal T this[string name]
    {
        get => TryGetValue(name, out var value) ? value : throw new KeyNotFoundException(name);
        set => _facts[name] = new Fact(value, _symbols.Depth);
    }

    /// <summary>Drop a fact, untied (see the class remarks).</summary>
    internal void Remove(string name) => _facts.Remove(name);

    /// <summary>Every entry as it is now, for <see cref="Restore"/>.</summary>
    internal object Save() => new Dictionary<string, Fact>(_facts, StringComparer.Ordinal);

    /// <summary>Put back what <see cref="Save"/> returned.</summary>
    internal void Restore(object saved)
    {
        _facts.Clear();
        foreach (var (name, fact) in (Dictionary<string, Fact>)saved) { _facts[name] = fact; }
    }

    /// <inheritdoc/>
    public Action? CaptureLocal()
    {
        var local = _facts
            .Where(f => f.Value.Depth > 1 && !_symbols.IsDeclaredInside(f.Key, f.Value.Depth) && _outlivesFunction?.Invoke(f.Value.Value) != false)
            .Select(f => (Name: f.Key, f.Value.Value))
            .ToList();
        return local.Count == 0 ? null : () => { foreach (var (name, value) in local) { Bind(name, value); } };
    }

    /// <summary>Exchange the entry of <paramref name="name"/> with <paramref name="fact"/> (null for none) until the
    /// innermost scope closes.</summary>
    private void Tied(string name, Fact? fact)
    {
        var other = fact;
        void Swap()
        {
            Fact? current = _facts.TryGetValue(name, out var now) ? now : null;
            if (other is { } next) { _facts[name] = next; } else { _facts.Remove(name); }
            other = current;
        }
        Swap();
        _symbols.TieToScope(Swap);
    }
}
