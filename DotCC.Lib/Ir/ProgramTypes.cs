#nullable enable

using System;
using System.Collections.Generic;
using Fp = DotCC.Frontends.ParseFingerprints.Fp;

namespace DotCC.Ir;

/// <summary>
/// The structs, unions and enums of the program's C files, by the name that the IR knows each one by (<see cref="CType.Named"/>,
/// <see cref="CType.Enum"/>): its name in C, or that with a number (<c>node__1</c>) where another type has it (GH #660).
/// <para>A type declared in a block is one of its own (C11 6.7.2.3p5). At file scope each file declares its types for itself,
/// and those of two files are one type when they are compatible (6.2.7p1): a header's <c>struct point</c> is the same in all
/// that include it, while each file can have a private <c>struct node</c>. A file can use a type's name long before it defines
/// the type, so what a file declares is read before it is bound (<see cref="BeginUnit"/>).</para>
/// <para>Two files' types count as one when their definitions have the same words and each name in these means the same in both
/// files: what <c>struct s { T x; };</c> says depends on <c>T</c>. So all that a file reaches through a type is of the types it
/// has itself. Definitions in other words are two types here, also where C calls them compatible, and so are a type that a file
/// only points to and the one that another file defines, if the program has several of that name. A value that goes from file to
/// file is then converted (<see cref="IrModule.FileTypes"/>).</para>
/// </summary>
internal sealed class ProgramTypes
{
    /// <summary>A name at file scope: a tag of a kind, or with no <paramref name="Tag"/> an ordinary name (another name space, C11
    /// 6.2.3), such as a typedef's, which an untagged definition is known by, or an enumerator's.</summary>
    internal readonly record struct Key(TagKind? Tag, string Name);

    /// <summary>What a file declares at file scope: the name, the fingerprint of the words that say what it means, and whether
    /// they are in one of dotcc's own headers.</summary>
    internal readonly record struct Declared(Key Key, Fp Text, bool FromSystemHeader);

    /// <summary>What a name means at file scope, in one file and in every other where it means the same. A type that nothing has
    /// defined so far has no <see cref="Text"/>: the first file to define one of that name completes it.</summary>
    private sealed class Meaning(Key key)
    {
        internal Key Key { get; } = key;
        internal Fp? Text { get; set; }

        /// <summary>The first file that declares it so.</summary>
        internal Unit? Unit { get; set; }

        /// <summary>The type's name in the IR, once something asks for it.</summary>
        internal string? Type { get; set; }
    }

    /// <summary>A file. A name means in it what it means in the program's first file that has it, except these.</summary>
    private sealed class Unit
    {
        internal Dictionary<Key, Meaning> Own { get; } = new();
    }

    private readonly IrModule _module;

    internal ProgramTypes(IrModule module) => _module = module;

    // ---- what names mean -------------------------------------------------

    /// <summary>The first meaning of each name.</summary>
    private readonly Dictionary<Key, Meaning> _first = new();

    /// <summary>The other meanings of the names that have several.</summary>
    private readonly Dictionary<Key, List<Meaning>> _others = new();

    /// <summary>The meanings by the words of the declaration, which can declare several names.</summary>
    private readonly Dictionary<Fp, List<Meaning>> _byText = new();

    /// <summary>The declarations, by their words, that each name occurs in.</summary>
    private readonly Dictionary<Key, List<Fp>> _mentionedIn = new();

    /// <summary>The declarations whose names are in <see cref="_mentionedIn"/>.</summary>
    private readonly HashSet<Fp> _read = new();

    /// <summary>The file being bound, and what it declares.</summary>
    private Unit _unit = new();
    private readonly Dictionary<Key, Declared> _here = new();

    /// <summary>Begin another file, which declares <paramref name="declarations"/> at file scope.</summary>
    internal void BeginUnit(IEnumerable<Declared> declarations)
    {
        _unit = new Unit();
        _here.Clear();
        var elsewhere = new HashSet<Meaning>();
        foreach (var d in declarations)
        {
            if (!_here.TryAdd(d.Key, d)) { continue; }   // a typedef can be declared twice (C11 6.7p3)
            if (!_first.TryGetValue(d.Key, out var first)) { _first[d.Key] = first = new Meaning(d.Key); }
            if (first.Text is null && !IsTheRuntimes(first, d)) { Define(first, d); }
            else if (first.Text != d.Text) { elsewhere.Add(first); }
        }
        if (elsewhere.Count == 0 && _others.Count == 0) { return; }
        FindMeaningsElsewhere(elsewhere);
        foreach (var first in elsewhere)
        {
            if (_first[first.Key] != first) { continue; }
            var d = _here[first.Key];
            if (!_others.TryGetValue(d.Key, out var others)) { _others[d.Key] = others = []; }
            var own = others.Find(m => m.Text == d.Text && !elsewhere.Contains(m));
            if (own is null)
            {
                others.Add(own = new Meaning(d.Key));
                Define(own, d);
            }
            _unit.Own[d.Key] = own;
        }
    }

    /// <summary>Let <paramref name="meaning"/> be what <paramref name="d"/> says, in the file that is read now.</summary>
    private void Define(Meaning meaning, Declared d)
    {
        (meaning.Text, meaning.Unit) = (d.Text, _unit);
        if (!_byText.TryGetValue(d.Text, out var same)) { _byText[d.Text] = same = []; }
        same.Add(meaning);
    }

    /// <summary>Whether <paramref name="meaning"/>, which nothing defines so far, is a type of the runtime's, while
    /// <paramref name="d"/> declares one of the program's own.</summary>
    private static bool IsTheRuntimes(Meaning meaning, Declared d) =>
        !d.FromSystemHeader && meaning.Type is { } type && RuntimeTypeNames.IsRuntimes(type);

    /// <summary>Complete <paramref name="elsewhere"/>, the meanings from earlier files that no name has in this one. It holds the
    /// first ones that are said in other words here. A name that this file does not declare has its first meaning, so none of the
    /// others. And with a meaning goes every one that has it in its own words.</summary>
    private void FindMeaningsElsewhere(HashSet<Meaning> elsewhere)
    {
        foreach (var (key, others) in _others)
        {
            var declared = _here.TryGetValue(key, out var here);
            foreach (var m in others)
            {
                if (!declared || m.Text != here.Text) { elsewhere.Add(m); }
            }
        }
        var pending = new Stack<Meaning>(elsewhere);
        while (pending.TryPop(out var m))
        {
            foreach (var text in _mentionedIn.GetValueOrDefault(m.Key) ?? [])
            {
                foreach (var user in _byText.GetValueOrDefault(text) ?? [])
                {
                    if (user.Unit is { } unit && unit != _unit && MeaningIn(unit, m.Key) == m && _here.ContainsKey(user.Key) && elsewhere.Add(user))
                    {
                        pending.Push(user);
                    }
                }
            }
        }
    }

    /// <summary>What the name <paramref name="key"/> means in the file <paramref name="unit"/>.</summary>
    private Meaning MeaningIn(Unit unit, Key key) => unit.Own.GetValueOrDefault(key) ?? _first[key];

    /// <summary>Whether the names in the declaration with the words <paramref name="text"/> are known
    /// (<see cref="AddMentions"/>).</summary>
    internal bool HasMentions(Fp text) => _read.Contains(text);

    /// <summary>Say which names occur in the declaration with the words <paramref name="text"/>.</summary>
    internal void AddMentions(Fp text, IEnumerable<Key> names)
    {
        if (!_read.Add(text)) { return; }
        foreach (var name in names)
        {
            if (!_mentionedIn.TryGetValue(name, out var texts)) { _mentionedIn[name] = texts = []; }
            texts.Add(text);
        }
    }

    /// <summary>The name of the type that <paramref name="key"/> means at this file's file scope. One that the file does not
    /// define is the first that the program has, which is as good as any: all the file does is pass pointers to it on.
    /// <paramref name="untagged"/> names a new type that has no name in C, and is only known by what a typedef makes of
    /// it.</summary>
    internal string AtFileScope(Key key, Func<string>? untagged = null)
    {
        if (_unit.Own.GetValueOrDefault(key) is not { } meaning && !_first.TryGetValue(key, out meaning))
        {
            _first[key] = meaning = new Meaning(key);
        }
        if (meaning.Type is { } known) { return known; }
        var ofRuntime = _here.TryGetValue(key, out var here) ? here.FromSystemHeader : RuntimeTypeNames.IsRuntimeOwnedAggregate(key.Name);
        // `struct T` and a `T` that names a struct without a tag are two types. The tag's keeps the name, whichever comes first.
        var another = key.Tag is null && (HasTag(TagKind.Struct) || HasTag(TagKind.Union) || HasTag(TagKind.Enum));
        var name = untagged?.Invoke() ?? NewName(key.Name, key.Name, ofRuntime, another);
        AddFileType(key.Name, name);
        meaning.Type = name;
        return name;

        bool HasTag(TagKind kind) => _here.ContainsKey(new(kind, key.Name));
    }

    // ---- names -----------------------------------------------------------

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>The number that the next type of a name tries.</summary>
    private readonly Dictionary<string, int> _next = new(StringComparer.Ordinal);

    /// <summary>The C name of each type that has another one here.</summary>
    private readonly Dictionary<string, string> _renamed = new(StringComparer.Ordinal);

    /// <summary>The types that files declare at file scope, by their C names.</summary>
    private readonly Dictionary<string, List<string>> _fileTypes = new(StringComparer.Ordinal);

    /// <summary>A name that no type has yet, for the type that C calls <paramref name="cName"/>: <paramref name="name"/>, or that
    /// with a number if it is taken or to be left for <paramref name="another"/> type. The runtime has types that the IR knows by
    /// their C names (<see cref="RuntimeTypeNames.IsRuntimes"/>), and only the runtime's (<paramref name="ofRuntime"/>) get
    /// those.</summary>
    internal string NewName(string name, string cName, bool ofRuntime = false, bool another = false)
    {
        var reserved = RuntimeTypeNames.IsRuntimes(name);
        if (reserved && ofRuntime) { return name; }
        var given = name;
        if (reserved || another || !_names.Add(name))
        {
            var number = _next.GetValueOrDefault(name, 1);
            while (!_names.Add(given = $"{name}__{number}")) { number++; }
            _next[name] = number + 1;
        }
        if (given != cName) { _renamed[given] = cName; }
        return given;
    }

    /// <summary>What C calls the type <paramref name="name"/>.</summary>
    internal string CName(string name) => _renamed.GetValueOrDefault(name, name);

    /// <summary>Note for the back end that <paramref name="type"/> is a type at file scope that C calls <paramref name="name"/>, if
    /// another one is too.</summary>
    private void AddFileType(string name, string type)
    {
        if (!_fileTypes.TryGetValue(name, out var types)) { _fileTypes[name] = types = []; }
        types.Add(type);
        if (types.Count < 2) { return; }
        foreach (var t in types) { _module.FileTypes[t] = name; }
    }
}
