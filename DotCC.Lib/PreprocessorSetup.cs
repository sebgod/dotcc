#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>
/// How the C preprocessor of one compile is set up, in one place for the compile,
/// <c>-E</c> and <c>-MD</c>, so that what one of them finds the others find too.
/// It holds what the units share (the lexer table, the include resolver, the
/// dialect, the program's <c>-D</c> and <c>-I</c>, the <c>#embed</c> bytes) and
/// makes the <see cref="CPreprocessor"/> of each unit.
/// </summary>
internal sealed class PreprocessorSetup
{
    private readonly IReadOnlyList<string>? _includeDirs;
    private readonly IReadOnlyList<string>? _defines;
    private readonly IReadOnlyDictionary<string, UnitFlags>? _units;
    private readonly string[] _seededDefines;

    /// <summary>The setup of a compile with the program's <paramref name="includeDirs"/>
    /// and <paramref name="defines"/>. <paramref name="severalUnits"/> keeps a header's
    /// tokens for the next unit, <paramref name="libraryHeader"/> gives the headers of a
    /// library compiled with the program, and <paramref name="units"/> the flags of the
    /// units that have their own, by path.</summary>
    internal PreprocessorSetup(
        IReadOnlyList<string>? includeDirs,
        IReadOnlyList<string>? defines,
        CDialect? dialect,
        bool severalUnits = false,
        Func<string, ReadOnlyMemory<byte>?>? libraryHeader = null,
        IReadOnlyDictionary<string, UnitFlags>? units = null)
    {
        _includeDirs = includeDirs;
        _defines = defines;
        _units = units;
        Dialect = dialect ?? CDialect.Default;
        Resolver = Compiler.BuildIncludeResolver(includeDirs, libraryHeader, severalUnits);
        LexerTable = C.BuildLexer();
        _seededDefines = Compiler.SeedDialectDefines(Dialect, defines);
    }

    /// <summary>The dialect every unit is preprocessed in.</summary>
    internal CDialect Dialect { get; }

    /// <summary>The lexer's rules, for the units and everything they include.</summary>
    internal Dictionary<string, LexRule[]> LexerTable { get; }

    /// <summary>The include resolver of the units that add no <c>-I</c> of their own.</summary>
    internal Compiler.IncludeResolver Resolver { get; }

    /// <summary>The bytes of every <c>#embed</c>, by the hash its <c>EMBED</c> token holds.
    /// One table for all units, so identical embeds are kept once.</summary>
    internal Dictionary<string, byte[]> Embeds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The preprocessor of the unit at <paramref name="unitPath"/>, with that file active.
    /// A unit with flags of its own (a compilation database's entry) is preprocessed with
    /// its <c>-D</c> after the program's and its <c>-I</c> after the program's, as its own
    /// command line would have them; it gets a resolver of its own when it adds include
    /// directories, which shares what the others have read. <paramref name="quiet"/>
    /// drops the diagnostics, <paramref name="gate"/> collects dialect violations.
    /// </summary>
    internal CPreprocessor ForUnit(string unitPath, bool quiet = false, DialectGate? gate = null)
    {
        var flags = _units is not null && _units.TryGetValue(unitPath, out var found) ? found : null;
        var includeDirs = _includeDirs;
        var resolver = Resolver;
        if (flags is { IncludeDirs.Count: > 0 })
        {
            includeDirs = [.. _includeDirs ?? [], .. flags.IncludeDirs];
            resolver = Resolver.Over(includeDirs);
        }
        var defines = flags is { Defines.Count: > 0 }
            ? Compiler.SeedDialectDefines(Dialect, [.. _defines ?? [], .. flags.Defines])
            : _seededDefines;
        // #embed search path: the unit's own directory first, then the -I directories
        // (first wins, as #include does).
        var embedDirs = new List<string>();
        if (Path.GetDirectoryName(unitPath) is { Length: > 0 } unitDir) { embedDirs.Add(unitDir); }
        if (includeDirs is not null) { embedDirs.AddRange(includeDirs); }
        var pre = new CPreprocessor(LexerTable, resolver, defines, quiet, gate, embedDirs, Embeds);
        pre.SetActiveFile(unitPath);
        return pre;
    }
}
