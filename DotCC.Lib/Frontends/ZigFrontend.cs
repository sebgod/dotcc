#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DotCC.Ir;
using LALR.CC;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>
/// The Zig front-end behind the <see cref="IFrontend"/> seam — the N-axis peer of
/// <see cref="CFrontend"/>. Parses each <c>.zig</c> unit with the generated
/// <see cref="DotCC.Zig"/> grammar (lexer → LA iterator → LALR parser; no
/// preprocessor/rewriters — Zig has none) and lowers it to the neutral IR via
/// <see cref="ZigLowering"/>, returning the same <see cref="IrModule"/> any backend
/// consumes. So a Zig program flows through the existing C#/wat targets unchanged.
/// </summary>
internal sealed class ZigFrontend : IFrontend
{
    public IrModule BuildIr(FrontendRequest request)
    {
        var names = request.Names ?? new Backends.CSharpNameLegalizer();
        var ir = new IrModule();
        AddUnits(ir, request.InputPaths, names, request.TestMode, asObject: request.ObjectKey is not null);
        if (request.ObjectKey is { } key) { ir.QualifyTuLocals(key); }

        var errors = ir.Diagnostics.Where(d => d.Severity == Severity.Error).ToList();
        if (errors.Count > 0)
        {
            throw new CompileException(string.Join("\n", errors.Select(d => "error: " + d)));
        }
        foreach (var w in ir.Diagnostics.Where(d => d.Severity == Severity.Warning))
        {
            Compiler.Diagnostics.WriteLine("dotcc: warning: " + w);
        }
        return ir;
    }

    /// <summary>Parse every <c>.zig</c> unit and lower it INTO <paramref name="ir"/>
    /// (no builder creation, no diagnostic flush). Factored out of
    /// <see cref="BuildIr"/> so a mixed <c>.c</c> + <c>.zig</c> whole-program build can
    /// lower the Zig units into the C front-end's already-built <see cref="IrModule"/>
    /// — one shared module, one emit (the C side's structs/enums/globals preserved),
    /// cross-language calls resolving as bare-name <c>DotCcProgram</c> methods. The
    /// caller owns diagnostic flushing. <paramref name="asObject"/>: the units are compiled to an object, which other
    /// objects are linked with, so what only this file can name is marked as its own (GH #363).</summary>
    internal static void AddUnits(IrModule ir, IReadOnlyList<string> paths, INameLegalizer names, bool testMode = false, bool asObject = false)
    {
        var lexerTable = Zig.BuildLexer();
        // One error-code registry shared across the build's units — a given `error.Foo`
        // name maps to one code program-wide (the emitted program has one flat space and no sets).
        var errorCodes = new Dictionary<string, int>(StringComparer.Ordinal);
        // One module graph shared across the build — resolves a relative `@import("./x.zig")` to a
        // sibling module (parsed resiliently, lowered lazily into this same IR on first reference), so a
        // multi-file Zig program compiles from just its root(s) the way `zig build-exe root.zig` does
        // (road-to-zig-std S1). Each root unit is lowered with its own directory as the import base.
        // An optional real-std source tree (from DOTCC_ZIG_LIB_DIR — a `--zig-lib-dir` flag is the
        // eventual front door) lets a non-curated `std.<x>` navigate the real std.zig root.
        var stdRoot = ResolveStdRoot(Environment.GetEnvironmentVariable("DOTCC_ZIG_LIB_DIR"));
        var moduleGraph = new ZigModuleGraph(stdRoot);
        // The comptime engine's E2: while Zig lowers, the interpreter may ask for a callee's body now.
        ir.DemandFuncBody = moduleGraph.TryLowerBodyOnDemand;
        ir.DemandComptimeBody = moduleGraph.ComptimeBody;
        var files = new List<(string Path, string Source, Item Tree)>();
        foreach (var path in paths)
        {
            var source = File.ReadAllText(path);
            Item root;
            try
            {
                var parser = Zig.BuildParser(Zig.IdentityVisitor.Instance);
                using var lexer = BytesLexer.FromString(source, lexerTable);
                using var tokens = new SyncLATokenIterator(lexer);
                root = parser.ParseInput(tokens, debugger: null, trimReductions: true);
            }
            catch (ParseErrorException ex)
            {
                throw new CompileException($"parse failed in {Path.GetFileName(path)}: {ex.Message}", ex);
            }
            catch (LexerException ex)
            {
                throw new CompileException($"lex failed in {Path.GetFileName(path)}: {ex.Message}", ex);
            }
            if (root.IsError)
            {
                throw new CompileException($"parse failed in {Path.GetFileName(path)}: {root}");
            }
            files.Add((path, source, root));
        }
        var (functionsOfC, globalsOfC) = (ir.Functions.Count, ir.Globals.Count);
        var external = new HashSet<Symbol>();
        var privates = new List<Symbol>();
        foreach (var unit in ZigRootUnit.ForBuild(files, ir, moduleGraph))
        {
            var lowering = new ZigLowering(ir, names, errorCodes, testMode, moduleGraph, Path.GetDirectoryName(unit.Path),
                moduleGraph.Scope, fileStem: Path.GetFileNameWithoutExtension(unit.Path), root: unit);
            moduleGraph.RegisterRoot(lowering);
            lowering.Lower(unit.Tree);
            external.UnionWith(lowering.ExternalSymbols);
            privates.AddRange(lowering.QualifiedSymbols);
        }
        // Drain every lazily-imported module's referenced function bodies at top level (road-to-zig-std
        // S2). References were collected while the roots lowered; this lowers exactly those decls (and
        // their transitive references) to a fixpoint — an unreferenced std-heavy decl never lowers.
        moduleGraph.DrainAll();
        // Then every deferred `comptime` fold of every module (Milestone T pass 3): a fold may call a
        // function whose body only the drain lowered (a lazy module's generic instance).
        moduleGraph.ResolveComptimeFolds(ir);
        moduleGraph.CheckComptimeReturnsAtRuntime();
        // A function whose signature carries a comptime-only type (task #113) ran only at comptime: the check above
        // rejected any runtime call to it, so its runtime copy, which C# could not spell, goes.
        ir.Functions.RemoveAll(f => ZigLowering.HasComptimeOnlySignature(f.Sym));
        ir.DemandFuncBody = null;
        ir.DemandComptimeBody = null;
        if (asObject)
        {
            privates.AddRange(ir.Functions.Skip(functionsOfC).Select(f => f.Sym).Concat(ir.Globals.Skip(globalsOfC).Select(g => g.Sym))
                .Where(s => !external.Contains(s)));
        }
        foreach (var sym in privates)
        {
            sym.IsTuLocal = true;
            ir.NoteReference(null, sym);
        }
        // Carry the flat error set to the backend so it can emit the `@errorName` code→name
        // table (Milestone X). Merge into any existing map (a mixed build lowers C first, but C
        // contributes no Zig error names; this also stays correct if a future C path adds some).
        if (errorCodes.Count > 0)
        {
            if (ir.ZigErrorCodes is { Count: > 0 } existing)
            {
                var merged = new Dictionary<string, int>(existing, StringComparer.Ordinal);
                foreach (var kv in errorCodes) { merged[kv.Key] = kv.Value; }
                ir.ZigErrorCodes = merged;
            }
            else
            {
                ir.ZigErrorCodes = errorCodes;
            }
        }
    }

    /// <summary>Resolve the real <c>std.zig</c> root from a configured zig lib dir, or null. Accepts
    /// either <c>&lt;zig&gt;/lib</c> (→ <c>lib/std/std.zig</c>) or <c>&lt;zig&gt;/lib/std</c>
    /// (→ <c>std/std.zig</c>), matching how the parse probe locates the std tree.</summary>
    private static string? ResolveStdRoot(string? libDir)
    {
        if (string.IsNullOrEmpty(libDir))
        {
            return null;
        }
        foreach (var candidate in new[] { Path.Combine(libDir, "std", "std.zig"), Path.Combine(libDir, "std.zig") })
        {
            if (File.Exists(candidate)) { return candidate; }
        }
        return null;
    }
}
