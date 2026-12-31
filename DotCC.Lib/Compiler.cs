#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>
/// Native-library import options for dotcc IMPORT MODE — the clang-shaped
/// <c>-l&lt;name&gt;</c> / <c>-L&lt;dir&gt;</c> linking surface.
/// <see cref="LinkLibraries"/> are dynamic libraries bound GOT-style at startup
/// (the emitted <c>DotCcImports</c> function-pointer table); <see cref="LibraryDirs"/>
/// are the <c>-L</c> search dirs; <see cref="StaticArchives"/> are <c>.a</c>/<c>.lib</c>
/// inputs linked at NativeAOT publish. Empty by default — import mode is entirely opt-in,
/// so a compile with no <c>-l</c> is byte-identical to before.
/// </summary>
public sealed record ImportOptions(
    IReadOnlyList<string> LinkLibraries,
    IReadOnlyList<string> LibraryDirs,
    IReadOnlyList<string> StaticArchives)
{
    /// <summary>The no-imports default.</summary>
    public static readonly ImportOptions Empty =
        new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    /// <summary>True when any dynamic (<c>-l</c>) or static (<c>.a</c>/<c>.lib</c>) import was requested.</summary>
    public bool HasAny => LinkLibraries.Count > 0 || StaticArchives.Count > 0;
}

/// <summary>A translation unit's own preprocessor flags, as a compilation database
/// (<c>compile_commands.json</c>) gives each file: <paramref name="Defines"/> (<c>NAME</c> or
/// <c>NAME=VALUE</c>) after the program's, and <paramref name="IncludeDirs"/> searched after the
/// program's <c>-I</c> directories.</summary>
public sealed record UnitFlags(IReadOnlyList<string> Defines, IReadOnlyList<string> IncludeDirs);

/// <summary>
/// Public compiler API. Two top-level entry points:
/// <list type="bullet">
///   <item><see cref="EmitCSharp"/> — compile one or more <c>.c</c> translation
///     units to a single C# source string. The <see cref="EmitMode"/> selects the
///     output shape (file-based program, csproj-paired shell, shared library, or
///     object fragment).</item>
///   <item><see cref="Preprocess"/> — run the preprocessor only (-E mode) and
///     write the post-expansion token stream to a <see cref="TextWriter"/>.
///     Useful from tests to assert <c>#include</c> / <c>#define</c> behavior
///     in isolation from parsing.</item>
/// </list>
/// Both throw <see cref="CompileException"/> with a human-readable message on
/// parse error / missing <c>main</c>. Pure (no <c>Console</c>, no
/// <see cref="System.Diagnostics.Process"/>) so the frontend exe AND the
/// test project drive them the same way.
/// </summary>
public static partial class Compiler
{
    /// <summary>
    /// Dispatch the inputs to the right <see cref="Frontends.IFrontend"/> and return the
    /// neutral <see cref="Ir.IrModule"/> the backends consume (<see cref="EmitCSharp"/>
    /// / the wat path). A <c>.zig</c>-only set routes to the Zig front-end; an all-C set
    /// to the C front-end; a MIXED <c>.c</c> + <c>.zig</c> set lowers both into one
    /// shared module (see <see cref="BuildMixedIr"/>). Kept as a private shim so the
    /// existing call sites stay unchanged.
    /// </summary>
    private static Ir.IrModule BuildIr(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string>? includeDirs,
        IReadOnlyList<string>? defines,
        CDialect? dialect,
        Ir.INameLegalizer? names = null,
        WarningFlags warnings = WarningFlags.Default,
        bool testMode = false,
        string? objectKey = null,
        Frontends.SourceLibrary? library = null,
        IReadOnlyDictionary<string, UnitFlags>? units = null,
        IReadOnlyDictionary<string, (int Size, int Align)>? opaqueObjects = null)
    {
        // clang's shape (`clang: error: no such file or directory: 'x.c'`), checked before any frontend
        // opens the file, so a missing input is a diagnostic rather than an unhandled IO exception.
        foreach (var path in inputPaths)
        {
            if (!File.Exists(path))
            {
                throw new CompileException($"error: no such file or directory: '{path}'");
            }
        }
        var request = new Frontends.FrontendRequest(
            inputPaths, includeDirs, defines, dialect, names, warnings, testMode, objectKey, library, units)
        {
            OpaqueObjects = opaqueObjects,
        };
        var anyZig = inputPaths.Any(IsZigSource);
        var anyC = inputPaths.Any(p => !IsZigSource(p));
        Frontends.IFrontend frontend = anyZig ? new Frontends.ZigFrontend() : new Frontends.CFrontend();
        var ir = anyZig && anyC ? BuildMixedIr(request) : frontend.BuildIr(request);
        ir.LinkNames(objectKey);
        Ir.SetjmpRegions.Run(ir);
        new Ir.MallocPromotion(ir).Run();
        return ir;
    }

    private static bool IsZigSource(string path) => path.EndsWith(".zig", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Build ONE IR module from a mixed <c>.c</c> + <c>.zig</c> translation-unit set.
    /// The C group is built first via <see cref="Frontends.CFrontend"/> (so its
    /// preprocessor/dialect-gate machinery, struct/enum/global emission, and C
    /// diagnostics all run normally); the Zig group then lowers INTO that same
    /// <see cref="Ir.IrModule"/> through <see cref="Frontends.ZigFrontend.AddUnits"/>,
    /// sharing the one name legalizer. The whole program therefore emits once down the
    /// existing backend path — structs preserved — and a call across the language
    /// boundary resolves at the C# level (every function is a <c>DotCcProgram</c>
    /// method called by bare name), exactly as separate compilation already does. Only
    /// the Zig group's diagnostics are flushed here (the C front-end already flushed
    /// its own), so a C warning isn't printed twice.
    /// </summary>
    private static Ir.IrModule BuildMixedIr(Frontends.FrontendRequest request)
    {
        var sharedNames = request.Names ?? new Backends.CSharpNameLegalizer();
        var cPaths = request.InputPaths.Where(p => !IsZigSource(p)).ToList();
        var zigPaths = request.InputPaths.Where(IsZigSource).ToList();

        var ir = new Frontends.CFrontend().BuildIr(request with { InputPaths = cPaths, Names = sharedNames });
        var flushed = ir.Diagnostics.Count;     // C diagnostics already flushed by CFrontend
        Frontends.ZigFrontend.AddUnits(ir, zigPaths, sharedNames);

        // Flush ONLY the diagnostics the Zig lowering added (skip the already-flushed C ones).
        var zigDiags = ir.Diagnostics.Skip(flushed).ToList();
        var zigErrors = zigDiags.Where(d => d.Severity == Ir.Severity.Error).ToList();
        if (zigErrors.Count > 0)
        {
            throw new CompileException(string.Join("\n", zigErrors.Select(d => "error: " + d)));
        }
        foreach (var w in zigDiags.Where(d => d.Severity == Ir.Severity.Warning))
        {
            Diagnostics.WriteLine("dotcc: warning: " + w);
        }
        return ir;
    }

    /// <summary>
    /// Compile <paramref name="inputPaths"/> to a single C# source string.
    /// </summary>
    /// <param name="emit">The output shape (see <see cref="EmitMode"/>): a file-based
    /// program (default), a csproj-paired shell, a <c>-shared</c> shared library, or an
    /// <c>--emit=obj</c> object fragment. In <see cref="EmitMode.SharedLib"/> the emit is
    /// a NativeAOT-publishable shared library — user functions in
    /// <c>internal static class DotCcLib</c>, non-static C functions re-exported via
    /// <c>[UnmanagedCallersOnly]</c> in <c>public static class DotCcExports</c>, and no
    /// <c>main</c> required; every other shape emits the standalone-executable shell with
    /// a <c>return main(…);</c> entry.</param>
    /// <param name="posixPaths"><c>-fposix-paths</c>: the executable shell turns on the
    /// runtime's POSIX view of Windows paths before <c>main</c> (<c>/c/...</c> for
    /// <c>C:\...</c> in <c>getcwd</c>, <c>argv</c> and the like; GH #254). Off by default,
    /// so paths behave as .NET's do; a no-op on other hosts.</param>
    public static string EmitCSharp(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        EmitMode emit = EmitMode.File,
        CDialect? dialect = null,
        bool debugHeap = false,
        ImportOptions? imports = null,
        WarningFlags warnings = WarningFlags.Default,
        bool testMode = false,
        bool posixPaths = false)
    {
        if (emit == EmitMode.Assembly)
        {
            // Accessibility follows each name's linkage, which the link step reads from the objects.
            throw new CompileException("a managed library (-fassembly) is linked from objects: compile each unit with --emit=obj, then link them");
        }
        var libraryMode = emit == EmitMode.SharedLib;
        var asObject = emit == EmitMode.Object;
        var irBuilder = BuildIr(inputPaths, includeDirs, defines, dialect, warnings: warnings, testMode: testMode,
            objectKey: asObject ? ObjectKeyOf(inputPaths) : null);
        // -Wconversion: collect narrowing-conversion warnings during codegen, then
        // flush to stderr. Off by default (the bit is clear unless -Wconversion set).
        var convGate = (warnings & WarningFlags.Conversion) != 0 ? new ConversionGate() : null;
        var cg = Backends.CSharpBackend.Run(irBuilder, convGate);
        if (convGate is { HasAny: true })
        {
            foreach (var d in convGate.Diagnostics) { Diagnostics.WriteLine("dotcc: warning: " + d); }
        }
        // Import mode: bind prototypes that resolve against a native library rather
        // than the managed runtime. Dynamic (-l) → a GOT-style DotCcImports table bound
        // at startup; static (.a/.lib) → [DllImport] extern stubs resolved at NativeAOT
        // publish. Object fragments serialize markers at link time instead (separate path).
        var importsClass = "";
        var importsAreStatic = false;
        if (!asObject && imports is not null && imports.HasAny)
        {
            if (imports.LinkLibraries.Count > 0 && imports.StaticArchives.Count > 0)
            {
                // Attribution across the static/dynamic boundary is unknowable without
                // reading the archives — reject loudly rather than mis-bind (V1).
                throw new CompileException(
                    "mixing static archives (.a/.lib) and -l dynamic libraries in one compile is not yet supported");
            }
            importsAreStatic = imports.StaticArchives.Count > 0;
            var candidates = ComputeImportCandidates(irBuilder, imports);
            if (candidates.Count > 0)
            {
                importsClass = importsAreStatic
                    ? RenderStaticImportsClass(candidates, imports)
                    : RenderImportsClass(ImportFieldSpecs(candidates), imports, libraryMode);
            }
        }
        // Library mode doesn't need a `main` (the .dll is consumed through its
        // exports); object mode links later; TEST mode runs the test manifest, not
        // `main` (a test file legitimately has none). Exe mode requires an entry point.
        if (!asObject && !libraryMode && !testMode && cg.MainArity < 0)
        {
            throw new CompileException("no `main` function defined in any translation unit.");
        }
        if (asObject)
        {
            // Serialize THIS TU's import candidates (non-variadic ProtoOnlyReferenced —
            // no `-l` is known yet, so no warnings/collision filtering; the link step
            // decides) and the names it defines with external linkage (functions +
            // globals: another unit can reach only those), so the linker can resolve
            // cross-TU and bind the survivors. No -l filtering here.
            var objImports = ImportFieldSpecs(
                irBuilder.ProtoOnlyReferenced.Values
                    .Where(s => s.Type is not Ir.CType.Func { Variadic: true }).ToList());
            var objDefs = irBuilder.Functions.Select(f => f.Sym).Concat(irBuilder.Globals.Select(g => g.Sym))
                .Where(s => !s.IsTuLocal).Select(s => s.Name)
                .Distinct(StringComparer.Ordinal);
            return SerializeFragment(cg.Records ?? [], cg.MainArity,
                objImports, objDefs, cg.Exports, cg.MainReturnsVoid, cg.MainReturnsErrUnion, cg.MainErrPayloadIsVoid, irBuilder.RuntimePieces,
                cg.Constructors ?? [], irBuilder.LibraryCallsInPlace);
        }
        return BuildShell(cg.MainArity, cg.Functions, cg.Structs, cg.Aliases, cg.Globals, emit, cg.Exports, debugHeap, importsClass, importsAreStatic, cg.MainReturnsVoid, cg.MainReturnsErrUnion, cg.MainErrPayloadIsVoid, testMode, cg.Tests, testErrorNames: irBuilder.ZigErrorCodes is { Count: > 0 }, runtimePieces: irBuilder.RuntimePieces, posixPaths: posixPaths,
            constructors: cg.Constructors);
    }

    /// <summary>
    /// Compile <paramref name="inputPaths"/> to a WebAssembly-text (<c>.wat</c>)
    /// module — the second output target. Shares the whole front-end with
    /// <see cref="EmitCSharp"/> through <see cref="BuildIr"/>; only the backend
    /// projection differs (<see cref="Ir.WatBackend"/> instead of
    /// <see cref="Backends.CSharpBackend"/> + <see cref="BuildShell"/>). Milestone 1 emits the
    /// freestanding integer slice; constructs outside it raise
    /// <see cref="CompileException"/> (an <see cref="Ir.IrUnsupportedException"/>).
    /// The target predefines <c>__wasm__</c>, as clang does for WebAssembly, which is how
    /// <c>&lt;stdio.h&gt;</c> declares the wat libc's <c>stdin</c>/<c>stdout</c>/<c>stderr</c> objects.
    /// </summary>
    public static string EmitWat(
        IReadOnlyList<string> inputPaths,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        CDialect? dialect = null,
        WarningFlags warnings = WarningFlags.Default,
        IReadOnlyDictionary<string, UnitFlags>? units = null)
    {
        var irBuilder = BuildIr(inputPaths, includeDirs, WatDefines(defines), dialect,
            new Backends.WatNameLegalizer(), warnings, library: WatLibc, units: units,
            opaqueObjects: Backends.WatBackend.RuntimeObjects);
        return Backends.WatBackend.Run(irBuilder);
    }

    /// <summary>
    /// Compile one translation unit to a wat module on its own (<c>--target=wat --emit=obj</c>):
    /// what it uses and neither it nor the wat libc defines becomes an import from <c>env</c>
    /// instead of an error, so the result says whether the unit's own code lowers. The module is
    /// for measuring a code base unit by unit (<c>examples/cpython/probe-wat.sh</c>), not for running.
    /// </summary>
    public static string EmitWatUnit(
        string inputPath,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        CDialect? dialect = null,
        WarningFlags warnings = WarningFlags.Default)
    {
        var irBuilder = BuildIr([inputPath], includeDirs, WatDefines(defines), dialect,
            new Backends.WatNameLegalizer(), warnings, library: WatLibc,
            opaqueObjects: Backends.WatBackend.RuntimeObjects);
        return Backends.WatBackend.RunUnit(irBuilder);
    }

    /// <summary>The <c>-D</c> list of a <c>--target=wat</c> compile: what the target
    /// predefines, ahead of the user's <paramref name="defines"/> so that those still
    /// win.</summary>
    private static string[] WatDefines(IReadOnlyList<string>? defines) => ["__wasm__=1", .. defines ?? []];

    /// <summary>
    /// Inventory a binary <c>.wasm</c> module and render a human-readable summary —
    /// section layout, entity counts, import/export surfaces, the post-MVP features
    /// the encoding uses, and a ranked opcode histogram. This is the public face of
    /// the WF0 surface reader (<see cref="Wasm.WasmModuleProbe"/>); it is READ-ONLY —
    /// dotcc cannot yet lift wasm to IR (WF1/WF2), so this reports structure, it does
    /// not compile. Fail-soft like the probe: a malformed module yields a summary that
    /// says so rather than throwing. Used by the web sandbox to show the shape of the
    /// wasm dotcc itself assembles (fable-web.md WEB6 / fable-wasm.md).
    /// </summary>
    public static string ProbeWasm(byte[] module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var report = Wasm.WasmModuleProbe.Probe(module);
        return FormatProbeReport(report, module.Length);
    }

    /// <summary>Render a single <see cref="Wasm.WasmProbeReport"/> as the compact,
    /// per-module summary the sandbox displays — the same field shape as the WF0
    /// corpus report's per-module block (<c>WasmSurfaceProbeTests.AppendModule</c>),
    /// plus the full ranked opcode histogram (a single sandbox module is small).</summary>
    private static string FormatProbeReport(Wasm.WasmProbeReport r, int byteLength)
    {
        var sb = new StringBuilder();
        sb.Append($"dotcc wasm probe — {byteLength:N0} bytes (read-only inventory; dotcc cannot yet lift wasm)\n");
        sb.Append($"status   : {(r.Status == Wasm.WasmProbeStatus.Ok ? "ok" : "MALFORMED")}\n");
        sb.Append($"sections : {(r.Sections.Count == 0 ? "(none)" : string.Join(", ", r.Sections.Select(s => $"{s.Name}({s.Size})")))}\n");
        sb.Append(
            $"counts   : {r.FunctionCount} funcs, {r.TypeCount} types, {r.TableCount} tables, " +
            $"{r.MemoryCount} memories, {r.GlobalCount} globals, {r.ElemCount} elems, {r.DataCount} datas" +
            $"{(r.HasStart ? ", start fn" : "")}{(r.HasNameSection ? ", name section" : "")}\n");
        sb.Append($"imports  : {(r.Imports.Count == 0 ? "(none)" : string.Join(", ", r.Imports.Select(i => $"{i.Module}.{i.Name} ({i.Kind})")))}\n");
        sb.Append($"exports  : {(r.Exports.Count == 0 ? "(none)" : string.Join(", ", r.Exports.Select(e => $"{e.Name} ({e.Kind})")))}\n");
        sb.Append($"features : {(r.Features.Count == 0 ? "(none — pure MVP)" : string.Join(", ", r.Features))}\n");
        if (r.TargetFeatures.Count != 0)
        {
            sb.Append($"target_features: {string.Join(", ", r.TargetFeatures)}\n");
        }
        foreach (var note in r.Notes)
        {
            sb.Append($"note     : {note}\n");
        }
        sb.Append($"opcodes  : {r.InstructionCount} instructions, {r.Opcodes.Count} distinct mnemonics\n");
        // Ranked count desc, then mnemonic asc — the lift surface a future WF2 must cover first.
        foreach (var (mnemonic, count) in r.Opcodes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append($"  {count,5}  {mnemonic}\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Run the preprocessor over <paramref name="inputPaths"/> and write the
    /// post-expansion token stream (one line per token, prefixed with the
    /// input filename comment) to <paramref name="output"/>. A <c>#embed</c> prints as
    /// the bytes it stands for, decimal constants separated by commas. With
    /// <paramref name="wat"/> the <c>--target=wat</c> predefines apply, and
    /// <paramref name="units"/> gives the units that have flags of their own, by path.
    /// </summary>
    public static void Preprocess(
        IReadOnlyList<string> inputPaths,
        TextWriter output,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        CDialect? dialect = null,
        bool wat = false,
        IReadOnlyDictionary<string, UnitFlags>? units = null)
    {
        var setup = new PreprocessorSetup(includeDirs, wat ? WatDefines(defines) : defines, dialect,
            severalUnits: inputPaths.Count > 1, units: units);
        foreach (var unitPath in inputPaths)
        {
            output.WriteLine($"# {unitPath}");
            var source = ReadSource(unitPath);
            var pre = setup.ForUnit(unitPath);
            using var lexer = LexC(source, setup.LexerTable);
            using var preproc = pre.WrapPreprocessor(lexer);
            // -E mode also routes through MacroExpander so function-like
            // macro expansion is visible in the dumped token stream.
            using var macroExp = new MacroExpander(preproc, pre);
            try
            {
                while (macroExp.MoveNext())
                {
                    var t = macroExp.Current;
                    if (t.ID == EmbedSymbol && t.Content is string key)
                    {
                        // The token holds the key of the bytes, not the bytes.
                        WriteEmbed(output, setup.Embeds[key]);
                    }
                    else
                    {
                        // A stray byte prints as itself, as gcc -E prints it.
                        output.Write(t.ID == StraySymbol ? ((char)StrayTokenGuard.StrayByte(t)).ToString()
                            : t.Content is string s ? s : t.Content?.ToString());
                    }
                    output.Write(' ');
                }
            }
            catch (global::LALR.CC.LexicalGrammar.LexerException ex)
            {
                throw new CompileException($"lex failed in {Path.GetFileName(unitPath)}: {ex.Message}", ex);
            }
            output.WriteLine();
        }
    }

    /// <summary>Write what a <c>#embed</c> of <paramref name="bytes"/> stands for in C23,
    /// integer constants separated by commas, one at a time: a large file is never one
    /// string.</summary>
    private static void WriteEmbed(TextWriter output, byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0) { output.Write(", "); }
            output.Write((int)bytes[i]);
        }
    }

    /// <summary>
    /// Build a Make-format dependency rule for one translation unit — the
    /// <c>-MD</c> / <c>-MMD</c> depfile contents. The rule lists
    /// <paramref name="targets"/> as the rule target(s) and the source plus
    /// every <c>#include</c>d header (transitively) and <c>#embed</c>ded file as
    /// prerequisites, so CMake / Ninja / make can recompile a unit when a file it
    /// pulls in changes.
    /// </summary>
    /// <param name="includeSystemHeaders">When false (<c>-MMD</c>), drop
    /// headers included via the angle <c>&lt;...&gt;</c> form (an embedded file is
    /// no system header and stays). When true
    /// (<c>-MD</c>), keep them — though the synthetic system headers carry no
    /// disk path and so never appear regardless.</param>
    /// <remarks>
    /// Runs a focused preprocess-only pass (it drives the same lexer →
    /// preprocessor → macro-expander pipeline the compile uses, then discards
    /// the tokens) purely to collect those files. Conditional compilation
    /// is honoured — a header behind a false <c>#if</c> is not listed. Only
    /// headers that resolve to a real on-disk file become prerequisites;
    /// embedded synthetic headers (no path) are skipped, since there is
    /// nothing for the build tool to stat.
    /// </remarks>
    public static string EmitDependencyRule(
        string sourcePath,
        IReadOnlyList<string> targets,
        bool includeSystemHeaders,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? defines = null,
        CDialect? dialect = null)
    {
        var setup = new PreprocessorSetup(includeDirs, defines, dialect);

        var source = ReadSource(sourcePath);
        var pre = setup.ForUnit(sourcePath, quiet: true);
        var lexer = LexC(source, setup.LexerTable);
        var preproc = pre.WrapPreprocessor(lexer);
        using (lexer)
        using (preproc)
        using (var macroExp = new MacroExpander(preproc, pre))
        {
            // Drain — every #include and #embed the preprocessor reaches (respecting
            // #if/#ifdef conditionals) records its file in pre.Dependencies.
            try
            {
                while (macroExp.MoveNext()) { /* tokens discarded; we only want the files */ }
            }
            catch (global::LALR.CC.LexicalGrammar.LexerException ex)
            {
                throw new CompileException($"lex failed in {Path.GetFileName(sourcePath)}: {ex.Message}", ex);
            }
        }

        var prereqs = new List<string> { sourcePath };
        foreach (var (path, isSystem) in pre.Dependencies)
        {
            if (isSystem && !includeSystemHeaders) { continue; }   // -MMD: drop <...> headers
            prereqs.Add(path);
        }
        return FormatDependencyRule(targets, prereqs);
    }

    /// <summary>
    /// Render a Make dependency rule: <c>target...: prereq...</c> with one
    /// prerequisite per line, joined by <c> \</c> line continuations.
    /// Paths are normalized to forward slashes (the canonical form make /
    /// ninja / CMake all accept on Windows, and the only safe one given
    /// backslash is Make's escape character) and make-special characters
    /// (space, <c>#</c>, <c>$</c>) are escaped.
    /// </summary>
    private static string FormatDependencyRule(IReadOnlyList<string> targets, IReadOnlyList<string> prereqs)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < targets.Count; i++)
        {
            if (i > 0) { sb.Append(' '); }
            sb.Append(EscapeMakePath(targets[i]));
        }
        sb.Append(':');
        foreach (var p in prereqs)
        {
            sb.Append(" \\\n  ").Append(EscapeMakePath(p));
        }
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Normalize separators to <c>/</c> and escape the characters Make treats
    /// specially in a prerequisite list (<c>space</c>, <c>#</c>, <c>$</c>).
    /// </summary>
    private static string EscapeMakePath(string path)
    {
        var sb = new StringBuilder(path.Length + 8);
        foreach (var c in path.Replace('\\', '/'))
        {
            switch (c)
            {
                case ' ':
                case '#':
                    sb.Append('\\').Append(c);
                    break;
                case '$':
                    sb.Append("$$");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Build the predefined-macro list for the given dialect, prepended to
    /// any user <c>-D</c> defines. Names follow the C standard: always
    /// <c>__STDC__=1</c> and <c>__STDC_HOSTED__=1</c>; <c>__STDC_VERSION__</c>
    /// is set only for C95+ modes (C89/C90 leaves it undefined per the
    /// standard). User defines win on collision — they come later in the
    /// list, and <see cref="CPreprocessor"/>'s loop overwrites prior entries
    /// in the macro table.
    /// </summary>
    internal static string[] SeedDialectDefines(CDialect dialect, IReadOnlyList<string>? userDefines)
    {
        var seeded = new List<string>(4 + (userDefines?.Count ?? 0))
        {
            "__STDC__=1",
            "__STDC_HOSTED__=1",
            // Compiler identification — analogous to clang's `__clang__`
            // and gcc's `__GNUC__`. User code can `#ifdef __dotcc__` to
            // branch on the compiler identity in mixed-source projects.
            "__dotcc__=1",
            // Data-model identification. dotcc IS an LP64 compiler by
            // construction — `long` lowers to C# `long` (64-bit
            // unconditionally, the documented widening of MSVC-Windows's
            // 32-bit `long`) and pointers are 8 bytes (the <stdint.h> /
            // offsetof layout model). Portable C decides its pointer-tagging
            // and integer-width strategy from exactly these macros
            // (chibi-scheme's SEXP_64_BIT probes __LP64__ et al.); without
            // them it would mis-configure for 32-bit and miscompute at
            // runtime, not just fail to compile.
            "__LP64__=1",
            "__SIZEOF_POINTER__=8",
            "__SIZEOF_LONG__=8",
            // Plain `char` is unsigned on both targets (it lowers to C# `byte` and to
            // wat's unsigned loads), so say it as gcc -funsigned-char does.
            "__CHAR_UNSIGNED__=1",
            // dotcc's wchar_t is the MSVC shape — an unsigned 16-bit UTF-16 code
            // unit (→ C# char), NOT gcc/Linux's 32-bit wchar_t. Advertise the
            // width so portable code that branches on __SIZEOF_WCHAR_T__ (or the
            // __WCHAR_*__ range macros) configures for 2-byte wide chars.
            "__SIZEOF_WCHAR_T__=2",
            "__WCHAR_MIN__=0",
            "__WCHAR_MAX__=0xffff",
            // C23 #embed resource-status constants — the three values
            // `__has_embed(...)` evaluates to, so code can compare against the
            // named constant (`#if __has_embed("x") == __STDC_EMBED_FOUND__`).
            "__STDC_EMBED_NOT_FOUND__=0",
            "__STDC_EMBED_FOUND__=1",
            "__STDC_EMBED_EMPTY__=2",
            // The memory orders of GCC's __atomic_* builtins, which dotcc
            // implements (gcc and clang predefine these; every order lowers to
            // a full barrier, as <stdatomic.h>'s do).
            "__ATOMIC_RELAXED=0",
            "__ATOMIC_CONSUME=1",
            "__ATOMIC_ACQUIRE=2",
            "__ATOMIC_RELEASE=3",
            "__ATOMIC_ACQ_REL=4",
            "__ATOMIC_SEQ_CST=5",
        };
        var stdcVersion = dialect.StdcVersionLiteral;
        if (stdcVersion is not null)
        {
            seeded.Add($"__STDC_VERSION__={stdcVersion}");
        }
        if (userDefines is not null) { seeded.AddRange(userDefines); }
        return seeded.ToArray();
    }

    /// <summary>The grammar's <c>STRAY</c> terminal: the symbol of a byte no lexer
    /// rule matches (see <see cref="LexC"/>).</summary>
    internal static readonly int StraySymbol = C.Definition.SymbolNames.Single(s => s.Name == "STRAY").ID;

    /// <summary>The grammar's <c>EMBED</c> terminal: the one token a <c>#embed</c> leaves
    /// (<see cref="CPreprocessor.OnEmbed"/>).</summary>
    private static readonly int EmbedSymbol = C.Definition.SymbolNames.Single(s => s.Name == "EMBED").ID;

    /// <summary>
    /// A lexer over C source. A byte no rule matches becomes a <c>STRAY</c> token and
    /// scanning continues, C11 6.4p1's "each non-white-space character that cannot be
    /// one of the above": a skipped <c>#if</c> group need only hold preprocessing
    /// tokens, so an apostrophe there (<c>#error C 'size_t' …</c>) is no error, and
    /// one that survives preprocessing is reported by <see cref="StrayTokenGuard"/>
    /// with gcc's wording.
    /// </summary>
    internal static BytesLexer LexC(ReadOnlyMemory<byte> source, IReadOnlyDictionary<string, LexRule[]> lexerTable, int initialLine = 1)
        => new(source, lexerTable, LexerErrorMode.EmitAndSkip, StraySymbol, initialLine: initialLine);

    /// <summary>The text of the C file at <paramref name="path"/>, as the lexer takes it: UTF-8 without a byte order mark,
    /// line continuations spliced.</summary>
    internal static ReadOnlyMemory<byte> ReadSource(string path) => SourceText(File.ReadAllBytes(path));

    /// <summary><see cref="ReadSource"/> for a C file embedded in this assembly.</summary>
    private static ReadOnlyMemory<byte> ReadSourceResource(string name)
    {
        using var stream = typeof(Compiler).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"missing embedded resource: {name}");
        var text = new byte[stream.Length];
        stream.ReadExactly(text);
        return SourceText(text);
    }

    /// <summary>What the bytes of a C file say. UTF-8, as nearly every file is, is never decoded; a file that says it is
    /// UTF-16 or UTF-32, or that is no UTF-8, goes through .NET's decoding.</summary>
    private static ReadOnlyMemory<byte> SourceText(byte[] file)
    {
        ReadOnlyMemory<byte> text = file;
        if (file is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] or [0, 0, 0xFE, 0xFF, ..] || !System.Text.Unicode.Utf8.IsValid(file))
        {
            using var reader = new StreamReader(new MemoryStream(file), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        }
        if (text.Span is [0xEF, 0xBB, 0xBF, ..]) { text = text[3..]; }
        return SpliceLineContinuations(text);
    }

    /// <summary>
    /// C translation phase 2: splice out backslash-newline line continuations
    /// (a <c>\</c> immediately followed by a newline) so the byte lexer never
    /// sees the stray <c>\</c>. Handles both <c>\</c>+LF and <c>\</c>+CRLF.
    /// Applied to every source before it reaches the lexer: the translation
    /// unit AND every header (user + synthetic). Only the last backslash of a
    /// line goes with its newline (C11 5.1.1.2), so <c>\\</c> at end of line
    /// leaves a single <c>\</c>.
    /// </summary>
    /// <remarks>
    /// Caveat: this collapses physical lines, so <c>__LINE__</c> and error
    /// line numbers drift for lines following a continuation. Acceptable for
    /// now (diagnostics only); a faithful logical→physical line map is future
    /// work. A source without a continuation comes back as it is.
    /// </remarks>
    internal static ReadOnlyMemory<byte> SpliceLineContinuations(ReadOnlyMemory<byte> source)
    {
        var text = source.Span;
        byte[]? spliced = null;
        int length = 0, taken = 0;
        for (var at = text.IndexOf((byte)'\\'); at >= 0;)
        {
            var end = at + 1;
            if (end < text.Length && text[end] == (byte)'\r') { end++; }
            var from = at + 1;
            if (end < text.Length && text[end] == (byte)'\n')
            {
                spliced ??= new byte[text.Length];
                text[taken..at].CopyTo(spliced.AsSpan(length));
                length += at - taken;
                taken = from = end + 1;
            }
            var next = text[from..].IndexOf((byte)'\\');
            at = next < 0 ? -1 : from + next;
        }
        if (spliced is null) { return source; }
        text[taken..].CopyTo(spliced.AsSpan(length));
        return spliced.AsMemory(0, length + text.Length - taken);
    }

}

/// <summary>
/// The stable public compile-error surface of <see cref="Compiler.EmitCSharp"/>:
/// thrown on parse/lex failure, an invalid type-specifier combination, a
/// dialect-gate violation under <c>-pedantic-errors</c>, an unsupported construct
/// (<see cref="DotCC.Ir.IrUnsupportedException"/>, a subclass), or when no
/// <c>main</c> is defined. The frontend exe catches it and maps to a non-zero exit
/// code with a clang-shaped diagnostic; tests assert on the message. Not sealed so
/// the IR layer can specialize it while callers still catch the one base type.
/// </summary>
public class CompileException : Exception
{
    public CompileException(string message) : base(message) { }
    public CompileException(string message, Exception inner) : base(message, inner) { }
}
