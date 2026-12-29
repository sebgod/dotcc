#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

/// <summary>Zig's error sets on the type spine. The set rides on <see cref="CType.ErrorSetType"/> and
/// <see cref="CType.ErrorUnion"/>, as the width of an integer and the sentinel of a slice ride on theirs. The emitted
/// program does not carry it: every error is one code of a flat <c>ushort</c> space.</summary>
public abstract partial record CType
{
    /// <summary>What dotcc knows about which errors a set holds, in one of three states: these members
    /// (<see cref="Names"/>), <c>anyerror</c> (<see cref="Any"/>), or not known (<see cref="Unknown"/>). Nothing is
    /// refused on account of a set that is not known.</summary>
    public sealed record ErrorMembers
    {
        private ErrorMembers(bool isAny, IReadOnlyList<string>? names)
        {
            IsAny = isAny;
            Names = names;
        }

        /// <summary>A set that dotcc cannot tell the members of: an inferred <c>!T</c>, or one it does not resolve.</summary>
        public static readonly ErrorMembers Unknown = new(false, null);

        /// <summary>zig's <c>anyerror</c>, which holds every error.</summary>
        public static readonly ErrorMembers Any = new(true, null);

        /// <summary>The set with exactly <paramref name="names"/>, each once, in the order they are first given.</summary>
        public static ErrorMembers Of(IEnumerable<string> names) => new(false, names.Distinct(StringComparer.Ordinal).ToList());

        /// <summary>Whether this is <c>anyerror</c>.</summary>
        public bool IsAny { get; }

        /// <summary>The members, or null when this is <c>anyerror</c> or not known.</summary>
        public IReadOnlyList<string>? Names { get; }

        /// <summary>Whether zig takes a value of this set at a place of <paramref name="place"/>: each of its errors has to be
        /// one of the place's. <c>anyerror</c> takes all and goes only into <c>anyerror</c>. A set that is not known goes
        /// both ways.</summary>
        public bool GoesInto(ErrorMembers place)
        {
            if (place.IsAny || (!IsAny && Names is null) || (!place.IsAny && place.Names is null)) { return true; }
            return Names is { } own && place.Names is { } taken && !own.Except(taken, StringComparer.Ordinal).Any();
        }

        /// <summary>The set that zig's <c>||</c> makes of this one and <paramref name="other"/>: <c>anyerror</c> when
        /// either is, else not known when either is, else the members of both.</summary>
        public ErrorMembers Union(ErrorMembers other)
        {
            if (IsAny || other.IsAny) { return Any; }
            return Names is { } own && other.Names is { } theirs ? Of(own.Concat(theirs)) : Unknown;
        }

        /// <summary>Two sets are one when they hold the same members, in whatever order.</summary>
        public bool Equals(ErrorMembers? other) => other is not null && IsAny == other.IsAny
            && (Names is null ? other.Names is null
                : other.Names is not null && Names.Count == other.Names.Count && !Names.Except(other.Names, StringComparer.Ordinal).Any());

        /// <inheritdoc/>
        public override int GetHashCode()
            => Names is null ? IsAny.GetHashCode() : Names.Aggregate(Names.Count, (hash, name) => hash ^ StringComparer.Ordinal.GetHashCode(name));
    }

    /// <summary>The error sets inside this type, from left to right.</summary>
    public IEnumerable<ErrorMembers> ErrorSetsIn() => this switch
    {
        ErrorSetType e => [e.Set],
        ErrorUnion u => u.Payload.ErrorSetsIn().Prepend(u.Set),
        Optional o => o.Inner.ErrorSetsIn(),
        Pointer p => p.Pointee.ErrorSetsIn(),
        Slice s => s.Element.ErrorSetsIn(),
        Array a => a.Element.ErrorSetsIn(),
        ZigList l => l.Element.ErrorSetsIn(),
        Tuple t => t.Elements.SelectMany(e => e.ErrorSetsIn()),
        Func f => f.Params.Prepend(f.Return).SelectMany(p => p.ErrorSetsIn()),
        _ => [],
    };

    /// <summary>This type with every error set in it taken as not known: what two types are compared by where the sets
    /// make no difference, as they make none to the emitted program.</summary>
    public CType WithoutErrorSets()
    {
        CType bare = this switch
        {
            ErrorSetType e => e with { Set = ErrorMembers.Unknown },
            ErrorUnion u => u with { Set = ErrorMembers.Unknown, Payload = u.Payload.WithoutErrorSets() },
            Optional o => o with { Inner = o.Inner.WithoutErrorSets() },
            Pointer p => p with { Pointee = p.Pointee.WithoutErrorSets() },
            Slice s => s with { Element = s.Element.WithoutErrorSets() },
            Array a => a with { Element = a.Element.WithoutErrorSets() },
            ZigList l => l with { Element = l.Element.WithoutErrorSets() },
            Tuple t => new Tuple(t.Elements.Select(e => e.WithoutErrorSets()).ToList()) { Quals = t.Quals },
            _ => this,
        };
        // The same instance where nothing changed, so that a type told apart by its identity stays itself.
        return bare.Equals(this) ? this : bare;
    }
}
