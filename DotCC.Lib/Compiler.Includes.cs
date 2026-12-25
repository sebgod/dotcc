#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using LALR.CC;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>Header-include resolution: the <c>#include</c> search order over the
/// user's <c>-I</c> directories and the embedded system headers. One concern of
/// <see cref="Compiler"/>; entry points live in the main file.</summary>
public static partial class Compiler
{
    /// <summary>
    /// Build the <c>#include</c> resolver for one compile over
    /// <paramref name="includeDirs"/> (the <c>-I</c> directories, in command-line
    /// order) and the embedded system headers. One resolver serves every
    /// translation unit of the compile, so a header read once is cached, and with
    /// <paramref name="severalUnits"/> its tokens are too.
    /// </summary>
    internal static IncludeResolver BuildIncludeResolver(
        IReadOnlyList<string>? includeDirs, Func<string, ReadOnlyMemory<byte>?>? libraryHeader = null, bool severalUnits = false)
        => new(includeDirs ?? Array.Empty<string>(), SystemHeaders, libraryHeader, severalUnits);

    /// <summary>One file an <c>#include</c> resolved to.</summary>
    /// <param name="Key">Identity for <c>#pragma once</c> and the header-guard
    /// cache: the full path of a disk file, a <c>&lt;builtin&gt;/</c> name for an
    /// embedded header.</param>
    /// <param name="Path">The full disk path, or null for an embedded header
    /// (which has nothing for a dependency file to list).</param>
    /// <param name="Directory">Where a quoted <c>#include</c> inside this file
    /// looks first, or null for an embedded header; <see cref="IncludeResolver.LibraryDir"/>
    /// for any file a library unit includes.</param>
    /// <param name="IsSynthetic">One of dotcc's embedded system headers, whose
    /// declarations are runtime-provided.</param>
    internal sealed record IncludeFile(string Key, string? Path, string? Directory, bool IsSynthetic);

    /// <summary>
    /// Resolves an <c>#include</c> name the way gcc and clang do. A quoted
    /// <c>"name"</c> is looked up first in the directory of the file that contains
    /// the directive (so <c>"../lexer/state.h"</c> and a header next to its
    /// includer work), then like an angle <c>&lt;name&gt;</c>: in each <c>-I</c>
    /// directory in command-line order (the first match wins), then among dotcc's
    /// embedded system headers. A user <c>-I</c> header therefore shadows an
    /// embedded one of the same name. Any file name is includable
    /// (<c>typeslots.inc</c>, <c>clinic/transmogrify.h.h</c>, a <c>.c</c> file).
    /// </summary>
    /// <remarks>
    /// Resolution probes the file system per directive and caches both the probes
    /// and the file contents; nothing is scanned or read up front. The input
    /// file's own directory is NOT a search directory for <c>&lt;name&gt;</c>, as
    /// in gcc and clang (a quoted include from it finds its neighbours through the
    /// includer rule).
    /// <para>A unit of a library compiled with the program (<see cref="Frontends.SourceLibrary"/>)
    /// sits in <see cref="LibraryDir"/>, and so does everything it includes. Its includes, quoted
    /// or angle, find the library's own headers first and then the embedded system headers, and
    /// never the user's <c>-I</c> directories, so the library builds the same in every program.</para>
    /// </remarks>
    internal sealed class IncludeResolver
    {
        /// <summary>The directory a library unit and its headers live in: not a disk path.</summary>
        internal const string LibraryDir = "<libc>";

        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private readonly string[] _dirs;
        private readonly IReadOnlyDictionary<string, ReadOnlyMemory<byte>> _builtins;
        private readonly Func<string, ReadOnlyMemory<byte>?>? _libraryHeader;

        // What is known about the files, by full path (the embedded ones by IncludeFile.Key). None of it depends on the
        // directories searched, so the resolvers of a compile share it (Over).
        private readonly Dictionary<string, bool> _exists = new(PathComparer);
        private readonly Dictionary<string, ReadOnlyMemory<byte>> _content = new(PathComparer);
        private readonly Dictionary<string, string?> _guards = new(PathComparer);
        private readonly Dictionary<string, Item[]>? _tokens;

        /// <summary>The embedded headers this compile has included, by name: the runtime
        /// splices a header's optional C# piece (the <c>&lt;Python.h&gt;</c> shim) only
        /// when some unit includes it.</summary>
        internal HashSet<string> IncludedBuiltins { get; } = new(StringComparer.Ordinal);

        /// <summary>Resolve against <paramref name="includeDirs"/> (command-line
        /// order, duplicates dropped) and then <paramref name="builtins"/> (embedded
        /// header name to content); a library unit's includes against
        /// <paramref name="libraryHeader"/> and then <paramref name="builtins"/>.
        /// <paramref name="keepTokens"/>: units that include the same headers follow
        /// each other, so what a header lexes to is worth its memory.</summary>
        internal IncludeResolver(
            IReadOnlyList<string> includeDirs, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> builtins,
            Func<string, ReadOnlyMemory<byte>?>? libraryHeader = null, bool keepTokens = false)
        {
            _libraryHeader = libraryHeader;
            _tokens = keepTokens ? new Dictionary<string, Item[]>(PathComparer) : null;
            var dirs = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            foreach (var dir in includeDirs)
            {
                var full = Path.GetFullPath(dir);
                if (seen.Add(full)) { dirs.Add(full); }
            }
            _dirs = dirs.ToArray();
            _builtins = builtins;
        }

        /// <summary>The resolver for a unit of the same compile that searches <paramref name="includeDirs"/> instead. It
        /// shares what is known about the files, so a header is read once whichever unit includes it.</summary>
        internal IncludeResolver Over(IReadOnlyList<string> includeDirs) => new(includeDirs, this);

        private IncludeResolver(IReadOnlyList<string> includeDirs, IncludeResolver other)
            : this(includeDirs, other._builtins, other._libraryHeader)
        {
            (_exists, _content, _guards, _tokens) = (other._exists, other._content, other._guards, other._tokens);
            IncludedBuiltins = other.IncludedBuiltins;
        }

        /// <summary>Find <paramref name="name"/> as <c>#include</c> spells it:
        /// <paramref name="isAngle"/> for the <c>&lt;…&gt;</c> form;
        /// <paramref name="includerDir"/> is the directory of the file holding the
        /// directive (null for an embedded header). Null when nothing matches.</summary>
        public IncludeFile? Resolve(string name, bool isAngle, string? includerDir)
        {
            if (name.Length == 0) { return null; }
            if (includerDir == LibraryDir)
            {
                if (_libraryHeader?.Invoke(name) is not null)
                {
                    return new IncludeFile(LibraryDir + "/" + name, Path: null, LibraryDir, IsSynthetic: true);
                }
                return _builtins.ContainsKey(name)
                    ? new IncludeFile("<builtin>/" + name, Path: null, LibraryDir, IsSynthetic: true)
                    : null;
            }
            if (Path.IsPathRooted(name)) { return FileAt(name); }
            if (!isAngle && includerDir is not null && FileAt(Path.Combine(includerDir, name)) is { } local)
            {
                return local;
            }
            foreach (var dir in _dirs)
            {
                if (FileAt(Path.Combine(dir, name)) is { } found) { return found; }
            }
            return _builtins.ContainsKey(name)
                ? new IncludeFile("<builtin>/" + name, Path: null, Directory: null, IsSynthetic: true)
                : null;
        }

        /// <summary>The text of <paramref name="file"/> (<paramref name="name"/> is
        /// the spelling that found it) as UTF-8, with line continuations spliced. False
        /// when a disk file cannot be read after all; <paramref name="error"/> says why.</summary>
        public bool TryRead(IncludeFile file, string name, out ReadOnlyMemory<byte> content, out string? error)
        {
            error = null;
            if (file.Path is not { } path)
            {
                if (!file.Key.StartsWith(LibraryDir + "/", StringComparison.Ordinal)) { return _builtins.TryGetValue(name, out content); }
                var header = _libraryHeader?.Invoke(name);
                content = header.GetValueOrDefault();
                return header is not null;
            }
            if (_content.TryGetValue(path, out content)) { return true; }
            try { content = ReadSource(path); }
            catch (IOException ex) { error = ex.Message; return false; }
            catch (UnauthorizedAccessException ex) { error = ex.Message; return false; }
            _content[path] = content;
            return true;
        }

        /// <summary>The macro that guards <paramref name="file"/>, whose text is <paramref name="content"/>, against a second
        /// inclusion (<see cref="CPreprocessor.DetectControllingMacro"/>), or null. The text is scanned once.</summary>
        public string? GuardOf(IncludeFile file, ReadOnlyMemory<byte> content)
        {
            if (!_guards.TryGetValue(file.Key, out var guard))
            {
                guard = CPreprocessor.DetectControllingMacro(content.Span);
                _guards[file.Key] = guard;
            }
            return guard;
        }

        /// <summary>Whether <see cref="Lex"/> gives a file's tokens out more than once.</summary>
        public bool SharesTokens => _tokens is not null;

        /// <summary>The preprocessing tokens of <paramref name="file"/>, whose text is <paramref name="content"/>. What a file
        /// lexes to depends on nothing but the file, so a compile of several units lexes each header once. Its units share
        /// the tokens and must not change them: the parser, which writes its state on its tokens, gets copies
        /// (<see cref="MacroExpander"/>).</summary>
        public ISyncIterator<Item> Lex(IncludeFile file, ReadOnlyMemory<byte> content, Dictionary<string, LexRule[]> lexerTable)
        {
            // A system header is lexed in a reserved line band, so every prototype it declares lands at a line from
            // SyntheticLineBase on, which marks it as provided by the runtime (never an `-l` import candidate). A user's
            // -I header of the same name is found first and starts at line 1, as every user header does.
            var initialLine = file.IsSynthetic ? Ir.SrcPos.SyntheticLineBase : 1;
            if (_tokens is null) { return LexC(content, lexerTable, initialLine); }
            if (!_tokens.TryGetValue(file.Key, out var tokens))
            {
                using var lexer = LexC(content, lexerTable, initialLine);
                var all = new List<Item>();
                while (lexer.MoveNext()) { all.Add(lexer.Current); }
                tokens = all.ToArray();
                _tokens[file.Key] = tokens;
            }
            return new TokenArray(tokens);
        }

        /// <summary>Tokens at hand, as the stream a lexer gives.</summary>
        private sealed class TokenArray(Item[] tokens) : ISyncIterator<Item>
        {
            private int _taken;

            public Item Current => tokens[_taken - 1];

            public bool MoveNext()
            {
                if (_taken == tokens.Length) { return false; }
                _taken++;
                return true;
            }

            public void Reset() => _taken = 0;

            public bool SupportsResetting => true;

            public void Dispose() { }
        }

        /// <summary>The file at <paramref name="candidate"/>, when one exists
        /// there (a directory does not count).</summary>
        private IncludeFile? FileAt(string candidate)
        {
            string full;
            try { full = Path.GetFullPath(candidate); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
            if (!_exists.TryGetValue(full, out var exists))
            {
                exists = File.Exists(full);
                _exists[full] = exists;
            }
            return exists
                ? new IncludeFile(full, full, Path.GetDirectoryName(full), IsSynthetic: false)
                : null;
        }
    }
}
