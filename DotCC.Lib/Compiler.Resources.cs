#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>Embedded-resource material: the synthetic system headers, the spliced
/// DotCC.Libc runtime block, and the predefined typedef seeds. One concern of
/// <see cref="Compiler"/> — entry points live in the main file.</summary>
public static partial class Compiler
{
    /// <summary>
    /// Synthetic system headers — resolved by <see cref="CPreprocessor.OnInclude"/>
    /// alongside any user <c>.h</c> files found on the include path. User
    /// headers win on name collisions (mirrors clang's local-first rule for
    /// quoted includes).
    /// </summary>
    /// <remarks>
    /// Source: real <c>.h</c> files under <c>DotCC.Lib/include/</c>, embedded
    /// into this assembly as resources at build time (manifest names of the
    /// form <c>DotCC.SystemHeaders.&lt;filename&gt;</c>) — same shape as
    /// clang's <c>lib/clang/&lt;ver&gt;/include/</c> tree, just loaded from
    /// the assembly manifest instead of disk. Edit the file, rebuild, and
    /// the new content is picked up. Lazy-initialized so the loader cost
    /// hits the first <c>EmitCSharp</c>/<c>Preprocess</c> call rather than
    /// every type-init.
    /// </remarks>
    internal static IReadOnlyDictionary<string, ReadOnlyMemory<byte>> SystemHeaders => _systemHeaders.Value;

    private static readonly Lazy<IReadOnlyDictionary<string, ReadOnlyMemory<byte>>> _systemHeaders =
        new(LoadEmbeddedSystemHeaders);

    // Declared before WatLibc, whose lookups read it.
    private static readonly Lazy<(Dictionary<string, ReadOnlyMemory<byte>> Units, Dictionary<string, ReadOnlyMemory<byte>> Headers)> _watLibc =
        new(LoadWatLibc);

    /// <summary>
    /// The wat target's libc, compiled from C with the program (<c>DotCC.Lib/WatLibc/</c>, each
    /// file embedded as <c>DotCC.WatLibc.&lt;file&gt;</c>). A unit defines one function or data
    /// object and is named after it, as musl lays its sources out: <see cref="EmitWat"/> binds the
    /// unit of each name a program uses and defines nowhere, so a program carries only the library
    /// it uses, and its own definition of a name wins. The headers are the library's own
    /// (musl's <c>libm.h</c>, and a <c>math.h</c> with musl's classification macros), seen only
    /// by library units.
    /// </summary>
    internal static Frontends.SourceLibrary WatLibc { get; } = new(
        name => Find(_watLibc.Value.Units, name),
        name => Find(_watLibc.Value.Headers, name))
    {
        // WASI's args_get, as the C main(argc, argv) takes them (WatLibc/__dotcc_argv.c).
        MainArguments = ["__dotcc_argc", "__dotcc_argv"],
    };

    private static (Dictionary<string, ReadOnlyMemory<byte>> Units, Dictionary<string, ReadOnlyMemory<byte>> Headers) LoadWatLibc()
    {
        const string prefix = "DotCC.WatLibc.";
        var units = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var headers = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var name in typeof(Compiler).Assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
            var fileName = name[prefix.Length..];
            if (fileName.EndsWith(".c", StringComparison.Ordinal))
            {
                var text = ReadSourceResource(name);
                units[fileName[..^2]] = text;
                // A unit that defines more than the name it is filed under (dlmalloc's one file
                // for malloc, free, calloc and realloc) lists the others on a line of its own:
                // "dotcc-libc: also defines free calloc realloc". The front end binds a unit once,
                // whichever of its names a program uses first.
                foreach (var alias in AlsoDefines(text.Span)) { units[alias] = text; }
            }
            else if (fileName.EndsWith(".h", StringComparison.Ordinal)) { headers[fileName] = ReadSourceResource(name); }
        }
        return (units, headers);
    }

    /// <summary>The text of <paramref name="name"/> in <paramref name="files"/>, or null. (Not a <c>? text : null</c>, whose
    /// null C# converts by way of an array to an empty text.)</summary>
    private static ReadOnlyMemory<byte>? Find(Dictionary<string, ReadOnlyMemory<byte>> files, string name)
    {
        if (files.TryGetValue(name, out var text)) { return text; }
        return null;
    }

    /// <summary>The names a library unit's <c>dotcc-libc: also defines</c> line lists.</summary>
    private static string[] AlsoDefines(ReadOnlySpan<byte> text)
    {
        var tag = "dotcc-libc: also defines"u8;
        var at = text.IndexOf(tag);
        if (at < 0) { return []; }
        var line = text[(at + tag.Length)..];
        if (line.IndexOf((byte)'\n') is var end and >= 0) { line = line[..end]; }
        return Encoding.UTF8.GetString(line).Replace("*/", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static Dictionary<string, ReadOnlyMemory<byte>> LoadEmbeddedSystemHeaders()
    {
        const string prefix = "DotCC.SystemHeaders.";
        var map = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var name in typeof(Compiler).Assembly.GetManifestResourceNames())
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal)) { map[name[prefix.Length..]] = ReadSourceResource(name); }
        }
        return map;
    }

    /// <summary>
    /// Concatenated DotCC.Libc runtime source — the embedded <c>.cs</c>
    /// files from <c>../DotCC.Libc/*.cs</c> with their file-scope
    /// artifacts (<c>#nullable enable</c>, <c>using</c> directives,
    /// <c>namespace DotCC.Libc;</c>) stripped so the contained class +
    /// struct declarations land cleanly inside the emitted file's
    /// type-declarations section. <see cref="BuildShell"/> splices this
    /// block in once per emit. Single source of truth: editing
    /// <c>../DotCC.Libc/Libc.cs</c> updates BOTH the unit-tested DLL
    /// AND every emitted program.
    /// </summary>
    /// <summary>The runtime block for each combination of <see cref="RuntimePieces"/>, built on
    /// first use.</summary>
    private static readonly Lazy<string>[] _runtimeBlocks = Enumerable.Range(0, (int)RuntimePieces.All + 1)
        .Select(i => new Lazy<string>(() => LoadRuntimeBlock((RuntimePieces)i))).ToArray();

    /// <summary>The optional runtime piece behind dotcc's synthetic <c>&lt;Python.h&gt;</c>: the
    /// abi3 shim, spliced only into a program that includes that header
    /// (<see cref="Ir.IrModule.RuntimePieces"/>), since its C API names would collide with a
    /// program defining them itself (CPython).</summary>
    private const string PythonShimPiece = "PythonLib.cs";

    /// <summary>The runtime piece behind dotcc's synthetic <c>&lt;pthread.h&gt;</c> and
    /// <c>&lt;sched.h&gt;</c>, spliced only into a program that includes one of them, since a
    /// program may define those names itself (CPython's pthread stubs).</summary>
    private const string PthreadsPiece = "PthreadLib.cs";

    /// <summary>The embedded runtime block, with the optional <paramref name="pieces"/> and
    /// without the others.</summary>
    private static string RuntimeBlock(RuntimePieces pieces) => _runtimeBlocks[(int)(pieces & RuntimePieces.All)].Value;

    /// <summary>The runtime with <paramref name="pieces"/> as a C# file of its own, for a host that runs many programs: it
    /// compiles this once, and each program as <see cref="WithoutRuntime"/> leaves it against the result.</summary>
    internal static string RuntimeSource(RuntimePieces pieces) => SystemUsings + "\n" + RuntimeBlock(pieces);

    /// <summary><paramref name="program"/>, as <see cref="EmitCSharp"/> returns it, without the runtime at its end, and which
    /// one that is. Null if it carries none: a program linked against a managed library uses the library's.</summary>
    internal static (string Program, RuntimePieces Runtime)? WithoutRuntime(string program)
    {
        for (var pieces = RuntimePieces.None; pieces <= RuntimePieces.All; pieces++)
        {
            var runtime = RuntimeBlock(pieces);
            if (program.EndsWith(runtime, StringComparison.Ordinal)) { return (program[..^runtime.Length], pieces); }
        }
        return null;
    }

    private static string LoadRuntimeBlock(RuntimePieces wanted)
    {
        const string prefix = "DotCC.Runtime.";
        var asm = typeof(Compiler).Assembly;
        var pieces = new List<(string FileName, string Content)>();
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) { continue; }
            var file = name[prefix.Length..];
            if (file == PythonShimPiece && !wanted.HasFlag(RuntimePieces.Python)) { continue; }
            if (file == PthreadsPiece && !wanted.HasFlag(RuntimePieces.Pthreads)) { continue; }
            using var stream = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"missing embedded runtime resource: {name}");
            using var reader = new StreamReader(stream);
            pieces.Add((name[prefix.Length..], reader.ReadToEnd()));
        }
        // Deterministic order — emitted code should be byte-identical
        // across runs given the same inputs.
        pieces.Sort((a, b) => StringComparer.Ordinal.Compare(a.FileName, b.FileName));

        var sb = new StringBuilder();
        sb.AppendLine("// ---- Embedded DotCC.Libc runtime — single source of truth.");
        sb.AppendLine("//      Edits to ../DotCC.Libc/*.cs land here automatically on next build.");
        foreach (var (fileName, content) in pieces)
        {
            sb.AppendLine($"// ---- {fileName} ----");
            // The DotCC.Libc sources are all `#nullable enable`, but
            // StripFileScopeArtifacts removed that file-scope directive (with
            // the usings/namespace) so the types concatenate cleanly into the
            // emitted file's type-decls region. Re-establish a per-file
            // nullable context with an explicit enable/restore pair (push/pop):
            // the original `?`-annotated signatures keep their meaning and the
            // emitted program compiles warning-free even though its project
            // sets <Nullable>disable</Nullable> (without this, every annotation
            // in the runtime trips CS8669 — "nullable annotation outside a
            // #nullable context"). `restore` (not `disable`) is the pop — it
            // returns the context to that project default.
            sb.AppendLine("#nullable enable");
            sb.AppendLine(StripFileScopeArtifacts(content));
            sb.AppendLine("#nullable restore");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Remove file-scope artifacts from a source string so the remaining
    /// type declarations can be concatenated into a different file's
    /// type-declaration region. Stripped:
    /// <list type="bullet">
    ///   <item><c>#nullable enable</c> / <c>#nullable disable</c></item>
    ///   <item>top-level <c>using</c> directives (the shell already
    ///     declares the union it needs)</item>
    ///   <item><c>namespace DotCC.Libc;</c> (so the contained classes
    ///     land at file scope in the emitted program)</item>
    /// </list>
    /// </summary>
    private static string StripFileScopeArtifacts(string src)
    {
        var sb = new StringBuilder(src.Length);
        foreach (var rawLine in src.Split('\n'))
        {
            var trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("#nullable", StringComparison.Ordinal)) { continue; }
            // Strip file-scope `using` DIRECTIVES only — these sit at column 0.
            // An indented `using ` is a statement (`using var x = …;` /
            // `using (…)`) inside a method body and must be kept, so match the
            // raw (un-trimmed) line, not the trimmed one.
            if (rawLine.StartsWith("using ", StringComparison.Ordinal)) { continue; }
            if (trimmed.StartsWith("namespace ", StringComparison.Ordinal)) { continue; }
            sb.Append(rawLine).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// C#-side type names that the parser should recognise as type
    /// identifiers from the start — without first seeing them on the
    /// LHS of a <c>typedef</c>. Used to expose opaque libc-class types
    /// (mainly through synthetic headers like <c>&lt;setjmp.h&gt;</c>
    /// which writes <c>typedef LongJmpToken jmp_buf;</c>). dotcc
    /// deliberately avoids inventing new C keywords for these — the
    /// grammar stays a pure C subset, and the seed mechanism here is
    /// what lets typedef-chain a C-side alias to a C#-side class.
    /// </summary>
    internal static readonly string[] PredefinedTypeNames =
    {
        "LongJmpToken", // <setjmp.h> — opaque jmp_buf target
        "VaList",       // <stdarg.h> — va_list cursor (Libc.VaList value type)
        "thrd_t",       // <threads.h> — opaque thread handle (Libc.thrd_t struct)
        "mtx_t",        // <threads.h> — opaque mutex handle (Libc.mtx_t struct)
        "cnd_t",        // <threads.h> — opaque condition-variable handle (Libc.cnd_t)
        "tss_t",        // <threads.h> — opaque thread-specific-storage key (Libc.tss_t)
        "FILE",         // <stdio.h> — opaque stream handle; FILE* stays a real
                        // pointer-to-struct (Libc.FILE), so NULL/==/if(fp) all
                        // work through the normal pointer machinery.
        "char16_t",     // <uchar.h> — C11 UTF-16 code unit. Unlike the names above
                        // (which resolve to a verbatim Libc type), char16_t is
                        // pre-seeded in IrBuilder._typedefs to CType.Char16 → C# char.
        "wchar_t",      // <wchar.h> — likewise pre-seeded in IrBuilder._typedefs to
                        // CType.WChar → C# char (dotcc's MSVC-shaped 16-bit wchar_t).
        "char32_t",     // <uchar.h> — C11 UTF-32 code unit. Pre-seeded in
                        // IrBuilder._typedefs to CType.Char32 → C# uint.
        "char8_t",      // <uchar.h> — C23 UTF-8 code unit. Pre-seeded in
                        // IrBuilder._typedefs to CType.Char8 → C# byte.
    };

}
