#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>
/// The C front-end: the lex → preprocess → (macro / dialect-keyword / typedef /
/// sizeof) rewriters → LALR parse → typed-IR bind pipeline, behind the
/// <see cref="IFrontend"/> seam. Owns no output-language knowledge; it produces the
/// neutral <see cref="Ir.IrModule"/> a backend then projects (bound by the C binder,
/// <see cref="Ir.IrBuilder"/>).
/// </summary>
internal sealed class CFrontend : IFrontend
{
    /// <summary>
    /// The target-neutral front half of the pipeline: lex, preprocess, parse and
    /// bind every translation unit to the typed IR, flushing the source-level
    /// diagnostics (IR errors/warnings and <c>-pedantic</c> dialect gating) along
    /// the way. The result is the backend-agnostic <see cref="Ir.IrModule"/> a
    /// backend then projects onto its own surface — <see cref="EmitCSharp"/> (C#)
    /// or the wat target. Splitting the pipeline here is what makes "one front-end,
    /// many targets" real rather than aspirational: every backend consumes the same
    /// IR, none re-runs the parse.
    /// </summary>
    public Ir.IrModule BuildIr(FrontendRequest req)
    {
        var inputPaths = req.InputPaths;
        var includeDirs = req.IncludeDirs;
        var defines = req.Defines;
        var dialect = req.Dialect;
        var names = req.Names;
        var warnings = req.Warnings;
        // -Wpedantic enables the dialect-conformance gate; -pedantic-errors
        // (Pedantic | AsErrors) escalates its diagnostics to collected errors.
        var pedantic = (warnings & WarningFlags.Pedantic) != 0;
        var pedanticErrors = (warnings & WarningFlags.PedanticErrors) == WarningFlags.PedanticErrors;

        // A library's units include the same headers as each other, like a program's own.
        var severalUnits = inputPaths.Count > 1 || req.Library is not null;
        // Its embed table is filled by each unit's preprocessor and read back by the
        // single IrBuilder (BuildEmbed).
        var setup = new PreprocessorSetup(includeDirs, defines, dialect, severalUnits, req.Library?.Header, req.Units);
        var lexerTable = setup.LexerTable;
        var activeDialect = setup.Dialect;

        // Build the lexer → preprocessor → rewriter → parser pipeline for one
        // translation unit and parse it with the given (visitor-bound) parser.
        // Factored out because the two-pass emit (see below) parses every unit
        // twice: once with an analysis visitor, once with the emit visitor.
        // `quiet` suppresses the preprocessor's diagnostics on the analysis
        // pass so #warning / #include messages don't print twice.
        Item ParseUnit(string unitPath, global::LALR.CC.Parser parser, bool quiet, DialectGate? gate = null)
            => ParseUnitText(unitPath, Compiler.ReadSource(unitPath), parser, activeDialect, quiet, gate);

        // `keywords`: the dialect whose keywords the unit has.
        Item ParseUnitText(string unitPath, ReadOnlyMemory<byte> source, global::LALR.CC.Parser parser, CDialect keywords, bool quiet, DialectGate? gate = null)
        {
            var pre = setup.ForUnit(unitPath, quiet, gate);
            using var lexer = Compiler.LexC(source, lexerTable);
            // Directives and #if conditions (macro-replaced by the same engine
            // as the text); ordinary text passes through to MacroExpander.
            using var preproc = pre.WrapPreprocessor(lexer);
            // MacroExpander: all macro replacement, object-like and function-like
            // (a function-like invocation needs lookahead for its `(` and
            // arguments), after the preprocessor populated the macro table.
            using var macroExp = new MacroExpander(preproc, pre);
            // PragmaPackRewriter: applies `#pragma pack` in token order, stamping the
            // cap in force on each `struct`/`union` keyword (the carrier tokens
            // OnPragma left where the directives stood are consumed here).
            using var packRewriter = new PragmaPackRewriter(macroExp);
            // StrayTokenGuard: a byte no lexer rule matched (a lone `'`, `@`) is a
            // STRAY token, harmless in a skipped #if group or an unused macro body
            // (C11 6.4p1); one that reaches here is gcc's "stray '@' in program".
            using var strayGuard = new StrayTokenGuard(packRewriter, unitPath);
            // DialectKeywordRewriter: dialect-aware keyword promotion (rule 2
            // of the gating model). Promotes identifier-spelled keywords
            // (e.g. C23 `bool`) onto their grammar terminal only when the
            // active dialect makes them first-class. Sits AFTER macro
            // expansion (so an included header's `#define bool _Bool` wins and
            // the table simply doesn't fire) and BEFORE the typedef rewriter
            // (so e.g. `typedef bool MyBool;` under c23 sees `_Bool`).
            using var dialectRewriter = new DialectKeywordRewriter(strayGuard, keywords);
            // TypeNameRewriter: the C lexer hack. Promotes ID → TYPE_NAME for
            // any name previously bound by a `typedef`. Sits AFTER macro
            // expansion (so expanded names can also trigger typedef
            // rewrites) and BEFORE the LA iterator. Seeded with the small
            // set of C#-side libc classes that user code reaches by name
            // through synthetic-header typedefs (e.g. <stdarg.h>'s
            // `typedef __builtin_va_list va_list;`).
            // (`const`/`volatile` used to be token-stripped here by a
            // QualifierStripper stage; they now parse as Type prefix/postfix
            // productions and carry a CType qualifier flag, so no stripping.)
            using var typeRewriter = new TypeNameRewriter(dialectRewriter, Compiler.PredefinedTypeNames);
            using var tokens = new SyncLATokenIterator(typeRewriter);

            Item result;
            try
            {
                result = parser.ParseInput(tokens, debugger: null, trimReductions: true);
            }
            catch (global::LALR.CC.ParseErrorException ex)
            {
                throw new CompileException($"parse failed in {Path.GetFileName(unitPath)}: {ex.Message}", ex);
            }
            catch (global::LALR.CC.LexicalGrammar.LexerException ex)
            {
                // A byte the lexer can't tokenize (e.g. a stray `\` that wasn't a
                // line continuation, an illegal control char). Surface it as the
                // same stable CompileException as a parse failure rather than
                // letting the raw LexerException escape unhandled.
                throw new CompileException($"lex failed in {Path.GetFileName(unitPath)}: {ex.Message}", ex);
            }
            if (result.IsError)
            {
                throw new CompileException($"parse failed in {Path.GetFileName(unitPath)}: {result}");
            }
            return result;
        }

        // ---- Typed-IR backend ------------------------------------------
        // dotcc compiles C → typed IR → low-level C#. The parse tree (yielded
        // raw by the identity visitor) is bound to a typed AST by IrBuilder, then
        // CSharpBackend prints it precedence-aware. The wat backend is the peer; the
        // retired bottom-up string emitter is gone — its shared identifier /
        // string-literal / export helpers live on in EmitHelpers, and the last
        // cross-cutting concern it owned (malloc→stack promotion) now runs as an
        // IR pass (MallocPromotion).
        //
        // -pedantic dialect gating: collect features that postdate -std= during
        // parse (preprocessor-era) and IR build (emit-pass), then flush as warnings
        // (-pedantic) or one collected error (-pedantic-errors). Off by default.
        var gate = (pedantic || pedanticErrors) ? new DialectGate(activeDialect) : null;
        // The binder dedupes a header's definitions re-included by several TUs on
        // their structural fingerprints, which the parser computes as it reduces, and tells
        // by those of its types which are another TU's too; an object names its anonymous
        // aggregates by their member lists'.
        var fingerprints = new ParseFingerprints(node => node is C.FuncDef or C.GlobalDeclList or C.MembersCons or C.MembersOne
            or C.TypeStructDef or C.TypeUnionDef or C.EnumSpecifier);
        var irBuilder = new Ir.IrBuilder(gate, names ?? new Backends.CSharpNameLegalizer(), setup.Embeds, warnings)
        {
            Fingerprints = fingerprints,
            ObjectKey = req.ObjectKey,
            SeveralUnits = severalUnits,
            Dialect = activeDialect,
        };
        if (req.OpaqueObjects is { } opaque) { irBuilder.Module.OpaqueObjects = opaque; }
        var irParser = fingerprints.Wrap(C.BuildParser(C.IdentityVisitor.Instance));
        foreach (var unitPath in inputPaths)
        {
            var root = ParseUnit(unitPath, irParser, quiet: false, gate);
            try { irBuilder.AddUnit(root, Path.GetFileName(unitPath)); }
            catch (Ir.IrUnsupportedException)
            {
                // It may have stopped at what an error left behind: `enum { A = 1.5 % 2 };` has no constant there.
                StopOnErrors();
                throw;
            }
            irBuilder.ReportUnloweredAttributes(fingerprints.Attributes);
            fingerprints.Clear();
        }
        // A library (the wat target's libc): each function the program calls, and each extern
        // object it uses, that no unit defines is looked up by name, and its source, if the
        // library has one, is bound as a library unit; what that unit uses is looked up in
        // turn, until nothing new is.
        // The library's own files, whose warnings are the library's business, not the program's.
        var libraryFiles = new HashSet<string>(StringComparer.Ordinal);
        if (req.Library is { } library)
        {
            var tried = new HashSet<string>(StringComparer.Ordinal);
            // A unit filed under several names is bound once (see Compiler.WatLibc).
            var bound = new HashSet<ReadOnlyMemory<byte>>();
            // Its source is C17, and `inline` a keyword in it, also where the program is C90.
            var keywords = activeDialect.Version < CDialect.Default.Version ? CDialect.Default : activeDialect;
            // The entry hands a main that takes arguments the library's argc and argv.
            IReadOnlyList<string> entry = irBuilder.Module.Functions.Any(f => f.Sym.Name == "main" && f.Params.Count > 0)
                ? library.MainArguments : [];
            while (irBuilder.UndefinedCalledFunctions().Concat(irBuilder.ExternDataReferenced).Concat(entry)
                       .Where(tried.Add).ToList() is { Count: > 0 } wanted)
            {
                foreach (var name in wanted)
                {
                    if (library.Unit(name) is not { } text || !bound.Add(text)) { continue; }
                    var root = ParseUnitText($"{Compiler.IncludeResolver.LibraryDir}/{name}.c", text, irParser, keywords, quiet: true);
                    irBuilder.AddUnit(root, $"{name}.c", library: true);
                    irBuilder.ReportUnloweredAttributes(fingerprints.Attributes);
                    libraryFiles.Add($"{name}.c");
                    fingerprints.Clear();
                }
            }
        }
        StopOnErrors();
        foreach (var w in irBuilder.Diagnostics.Where(d => d.Severity == Ir.Severity.Warning && !libraryFiles.Contains(d.File ?? "")))
        {
            Compiler.Diagnostics.WriteLine("dotcc: warning: " + w);
        }
        // Flush dialect-gate diagnostics: -pedantic-errors collects all into one
        // CompileException (collect-all, fail once); -pedantic warns and continues.
        if (gate is { HasAny: true })
        {
            if (pedanticErrors)
            {
                throw new CompileException(string.Join("\n", gate.Diagnostics.Select(d => "error: " + d)));
            }
            foreach (var d in gate.Diagnostics) { Compiler.Diagnostics.WriteLine("dotcc: warning: " + d); }
        }
        irBuilder.Finish();
        bool Included(string header) => setup.Resolver.IncludedBuiltins.Contains(header);
        irBuilder.Module.RuntimePieces = (Included("Python.h") ? RuntimePieces.Python : RuntimePieces.None)
            | (Included("pthread.h") || Included("sched.h") ? RuntimePieces.Pthreads : RuntimePieces.None);
        return irBuilder.Module;

        // All the errors that binding collected, as one failure.
        void StopOnErrors()
        {
            var errors = irBuilder.Diagnostics.Where(d => d.Severity == Ir.Severity.Error).ToList();
            if (errors.Count > 0) { throw new CompileException(string.Join("\n", errors.Select(d => "error: " + d))); }
        }
    }
}
