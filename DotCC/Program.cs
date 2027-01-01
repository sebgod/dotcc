#nullable enable

using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text;

namespace DotCC;

/// <summary>
/// dotcc frontend — clang-shaped CLI over <see cref="Compiler"/>. Owns only
/// argument parsing, file I/O, and process exit codes; all parsing /
/// preprocessing / emitting happens in <c>DotCC.Lib</c>.
/// </summary>
internal static class Program
{
    /// <summary>The stack the compile runs on. The binder, backend and parse-tree
    /// printing recurse as deep as the program nests, and a C initializer list or
    /// <c>else if</c> chain nests as deep as it is long (CPython's unicodetype_db.h
    /// tables run to thousands of elements), far past the default 1 MB. Reserved,
    /// not committed: only the depth a compile reaches costs memory.</summary>
    private const int CompileStackBytes = 512 * 1024 * 1024;

    /// <summary>Run <see cref="MainOnLargeStack"/> on a thread with
    /// <see cref="CompileStackBytes"/> of stack.</summary>
    public static int Main(string[] args)
    {
        var exit = 0;
        var worker = new System.Threading.Thread(() => exit = MainOnLargeStack(args), CompileStackBytes);
        worker.Start();
        worker.Join();
        return exit;
    }

    /// <summary>The CLI proper: parse the arguments and run the compile.</summary>
    private static int MainOnLargeStack(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var inputArg = new Argument<string[]>("inputs")
        {
            Description = "C source files (.c) to compile. .h files are pulled in via #include only.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        var outOpt = new Option<string?>("-o", "--output")
        {
            Description = "Output path. Default: ./a.out-cs/ for csproj/build mode, stdout for --emit=csharp.",
        };
        var emitOpt = new Option<EmitKind>("--emit")
        {
            Description = "csproj: write Program.cs + .csproj. file: emit a single .NET 10 file-based program to stdout. build: like csproj, then `dotnet build`. obj: compile one .c to a .cs object fragment (link .cs objects to a program).",
            DefaultValueFactory = _ => EmitKind.Csproj,
        };
        var targetOpt = new Option<string?>("--target")
        {
            Description = "Output target (the M in N×M): cs (C#, default) or wat (WebAssembly text). wat emits a .wat module to -o, else stdout.",
        };
        var preprocessOpt = new Option<bool>("-E")
        {
            Description = "Run the preprocessor only; emit the post-#include/#define token stream to stdout.",
        };
        var includeOpt = new Option<string[]>("-I")
        {
            Description = "Add directory to header search path. Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var defineOpt = new Option<string[]>("-D")
        {
            Description = "Predefine macro (NAME or NAME=VALUE). Repeatable.",
            AllowMultipleArgumentsPerToken = false,
        };
        var compileOpt = new Option<bool>("-c")
        {
            Description = "Compile to a .NET assembly (no native publish). Clang-shaped alias for --emit=build.",
        };
        var sharedOpt = new Option<bool>("-shared")
        {
            Description = "Produce a shared library (NativeAOT-publishable, with [UnmanagedCallersOnly] exports for non-static C functions).",
        };
        var assemblyOpt = new Option<bool>("-fassembly")
        {
            Description = "With -shared: link the objects into a managed library, a .NET assembly other dotcc programs and extension modules link against and load (JIT and ReadyToRun builds), instead of a NativeAOT native library. Functions and objects with external linkage, the types and the runtime are public; <name>.dotcc-lib, written beside the project, records what the library defines.",
        };
        var stdOpt = new Option<string?>("-std")
        {
            Description = "C dialect: c90/c99/c11/c17/c18/c23. Default: c17.",
        };
        var pedanticOpt = new Option<bool>("-pedantic")
        {
            Description = "Warn on language features newer than the selected -std (e.g. // comments are not gated, but designated initializers under c90 warn).",
        };
        var pedanticErrorsOpt = new Option<bool>("-pedantic-errors")
        {
            Description = "Like -pedantic, but treat the dialect violations as errors (non-zero exit).",
        };
        var wconversionOpt = new Option<bool>("-Wconversion")
        {
            Description = "Warn on implicit integer conversions that narrow (a wider value stored into a narrower type, e.g. int -> unsigned char). Off by default, like gcc/clang -Wconversion.",
        };
        var wnoDiscardedQualifiersOpt = new Option<bool>("-Wno-discarded-qualifiers")
        {
            Description = "Suppress the warning for an implicit conversion that discards a const qualifier from a pointer's pointee (passing/assigning/returning a const T* where a T* is expected). On by default, like gcc -Wdiscarded-qualifiers. Does NOT affect the write-to-const error.",
        };
        var wimplicitFallthroughOpt = new Option<bool>("-Wimplicit-fallthrough")
        {
            Description = "Warn on a non-empty switch case that falls through to the next label without a [[fallthrough]]; marker (C23). Off by default, like gcc/clang (needs -Wextra or an explicit opt-in). A comment such as /* fall through */ does NOT suppress it — dotcc strips comments in the preprocessor, so only the attribute does.",
        };
        var permissiveOpt = new Option<bool>("-fpermissive")
        {
            Description = "Warn instead of stopping at what C90 compilers took and C99 took out: a pointer from an integer and the reverse, a pointer to another type, a return that does not fit its function, and a call of an undeclared function. As gcc's -fpermissive; -std=c90 does the same.",
        };
        var sanitizeOpt = new Option<string?>("-fsanitize")
        {
            Description = "Enable a sanitizer. Only 'address' is modeled: routes the emitted program's malloc/calloc/realloc/free through a checked debug heap (redzone overflow + bad/double-free detection, a heap-only subset of clang's -fsanitize=address). DOTCC_DEBUG_HEAP=1 is the runtime-override equivalent.",
        };
        var posixPathsOpt = new Option<bool>("-fposix-paths")
        {
            Description = "On Windows, show the program a POSIX view of paths, as MSYS2 does: getcwd, realpath, readlink, tmpnam, argv entries that are absolute Windows paths, and path-valued environment variables come out as /c/Users/... (//server/share for UNC), and every function taking a path accepts both forms. For POSIX-shaped C code that does its own path arithmetic (CPython's posixpath). Off by default, so paths behave as .NET's do; no effect on other hosts. Given when linking (the program's shell turns it on before main).",
        };
        var mdOpt = new Option<bool>("-MD")
        {
            Description = "Write a Make-format dependency file (.d) listing the TU + every #included header, alongside compilation.",
        };
        var mmdOpt = new Option<bool>("-MMD")
        {
            Description = "Like -MD, but omit system (<...>) headers from the dependency file.",
        };
        var mfOpt = new Option<string?>("-MF")
        {
            Description = "Dependency-file output path (with -MD/-MMD). Defaults to the object/source name with a .d extension.",
        };
        var mtOpt = new Option<string[]>("-MT")
        {
            Description = "Set the target name(s) of the emitted dependency rule. Repeatable. Defaults to the output object.",
            AllowMultipleArgumentsPerToken = false,
        };
        var linkOpt = new Option<string[]>("-l")
        {
            Description = "Link against a native library (import mode): an undefined, called prototype is bound to this library's export at startup. Repeatable; the glued -lfoo form is accepted too.",
            AllowMultipleArgumentsPerToken = false,
        };
        var libDirOpt = new Option<string[]>("-L")
        {
            Description = "Add a directory to the native-library (-l) search path. Repeatable; the glued -L/dir form is accepted too.",
            AllowMultipleArgumentsPerToken = false,
        };
        var compileCommandsOpt = new Option<string?>("--compile-commands")
        {
            Description = "Compile the units a compilation database (compile_commands.json) lists, each with its own -D and -I, into one program. --target=wat only.",
        };
        var root = new RootCommand("dotcc — a C compiler frontend that transpiles to .NET 10 / C# 14.")
        {
            inputArg, outOpt, emitOpt, targetOpt, preprocessOpt, includeOpt, defineOpt, compileOpt, sharedOpt, assemblyOpt, stdOpt,
            pedanticOpt, pedanticErrorsOpt, wconversionOpt, wnoDiscardedQualifiersOpt, wimplicitFallthroughOpt, permissiveOpt, sanitizeOpt, posixPathsOpt, mdOpt, mmdOpt, mfOpt, mtOpt, linkOpt, libDirOpt, compileCommandsOpt,
        };
        // Accept-and-ignore unknown flags (-Wall, -O2, -g, -f*, -m*, …) instead
        // of erroring out, so dotcc survives being driven by ./configure / make,
        // which pass a grab-bag of gcc/clang flags dotcc doesn't model. Unknown
        // tokens land in parse.UnmatchedTokens; we warn once and carry on.
        root.TreatUnmatchedTokensAsErrors = false;

        // `dotcc zig <subcommand>` — a zig-CLI-shaped surface over the same pipeline. Today only
        // `zig test` is modeled (compile a .zig file's `test "…" {}` blocks and run them, like
        // `zig test`); `zig build`/`cc`/`build-exe`/`run` are future scope (see docs/cli.md).
        root.Subcommands.Add(BuildZigCommand());

        root.SetAction(parse =>
        {
            var rawInputs = parse.GetValue(inputArg) ?? Array.Empty<string>();
            var linkLibs = (parse.GetValue(linkOpt) ?? Array.Empty<string>()).ToList();
            var libDirs = (parse.GetValue(libDirOpt) ?? Array.Empty<string>()).ToList();
            // A string[] argument greedily swallows unknown `-`-prefixed flags
            // (gcc/clang noise like -Wall/-O2/-g), so partition them out of the
            // input-file list and warn rather than trying to open them as files.
            // (Unmatched value-less options also land here via UnmatchedTokens.)
            // FIRST harvest glued import flags (`-lfoo` / `-L/dir`): the spaced
            // forms are consumed by the options above, but a glued one can land
            // here as an unmatched token, and it must NOT be mistaken for noise.
            foreach (var tok in rawInputs.Where(t => t.StartsWith('-')).Concat(parse.UnmatchedTokens))
            {
                if (tok.Length > 2 && tok.StartsWith("-l", StringComparison.Ordinal)) { linkLibs.Add(tok[2..]); }
                else if (tok.Length > 2 && tok.StartsWith("-L", StringComparison.Ordinal)) { libDirs.Add(tok[2..]); }
                else { Console.Error.WriteLine($"dotcc: warning: ignoring unsupported option '{tok}'"); }
            }
            var allInputs = rawInputs.Where(t => !t.StartsWith('-')).ToArray();
            // Static archives (.a/.lib) are link inputs, not translation units — partition
            // them into the import options (absolute-pathed) rather than the source list.
            static bool IsArchive(string p) =>
                p.EndsWith(".a", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".lib", StringComparison.OrdinalIgnoreCase);
            var staticArchives = allInputs.Where(IsArchive).Select(Path.GetFullPath).ToArray();
            var inputs = allInputs.Where(p => !IsArchive(p)).ToArray();
            var imports = new ImportOptions(linkLibs, libDirs, staticArchives);
            var output = parse.GetValue(outOpt);
            var emit = parse.GetValue(emitOpt);
            var target = parse.GetValue(targetOpt);
            var preprocessOnly = parse.GetValue(preprocessOpt);
            var includes = parse.GetValue(includeOpt) ?? Array.Empty<string>();
            var defines = parse.GetValue(defineOpt) ?? Array.Empty<string>();
            var compileFlag = parse.GetValue(compileOpt);
            var sharedFlag = parse.GetValue(sharedOpt);
            var assemblyFlag = parse.GetValue(assemblyOpt);
            var stdValue = parse.GetValue(stdOpt);
            // Fold the individual -W / -pedantic flags into one WarningFlags value
            // threaded through the pipeline (see DotCC.WarningFlags).
            var warnings = WarningFlags.None;
            if (!parse.GetValue(wnoDiscardedQualifiersOpt)) { warnings |= WarningFlags.DiscardedQualifiers; }
            if (parse.GetValue(wconversionOpt)) { warnings |= WarningFlags.Conversion; }
            if (parse.GetValue(wimplicitFallthroughOpt)) { warnings |= WarningFlags.ImplicitFallthrough; }
            if (parse.GetValue(permissiveOpt)) { warnings |= WarningFlags.Permissive; }
            if (parse.GetValue(pedanticErrorsOpt)) { warnings |= WarningFlags.PedanticErrors; }
            else if (parse.GetValue(pedanticOpt)) { warnings |= WarningFlags.Pedantic; }
            // -fsanitize=address[,...]: enable the checked debug heap. Other
            // sanitizers aren't modeled — warn and carry on rather than error
            // (./configure probes sanitizers and shouldn't fail the build).
            var sanitizeValue = parse.GetValue(sanitizeOpt);
            var debugHeapFlag = false;
            if (sanitizeValue is not null)
            {
                var kinds = sanitizeValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                debugHeapFlag = kinds.Contains("address");
                foreach (var k in kinds.Where(k => k != "address"))
                {
                    Console.Error.WriteLine($"dotcc: warning: ignoring unsupported -fsanitize={k}");
                }
            }
            var posixPathsFlag = parse.GetValue(posixPathsOpt);
            var mdFlag = parse.GetValue(mdOpt);
            var mmdFlag = parse.GetValue(mmdOpt);
            var depFile = parse.GetValue(mfOpt);
            var depTargets = parse.GetValue(mtOpt) ?? Array.Empty<string>();

            if (inputs.Length == 0 && parse.GetValue(compileCommandsOpt) is null)
            {
                Console.Error.WriteLine("dotcc: error: no input files");
                return 1;
            }
            if (assemblyFlag && !sharedFlag)
            {
                Console.Error.WriteLine("dotcc: error: -fassembly makes the -shared library a .NET assembly; give -shared too");
                return 1;
            }

            CDialect dialect;
            try
            {
                dialect = stdValue is null ? CDialect.Default : CDialect.Parse(stdValue);
            }
            catch (FormatException ex)
            {
                Console.Error.WriteLine($"dotcc: error: {ex.Message}");
                return 1;
            }

            // -c is a clang-shaped alias for --emit=build (compile to assembly).
            // It overrides --emit only when the user didn't explicitly pick
            // something else.
            if (compileFlag && emit == EmitKind.Csproj)
            {
                emit = EmitKind.Build;
            }

            // Infer the emit kind from the -o shape when none was chosen
            // (symmetric with the -o inference below): `-o foo.cs` means a single
            // file-based program; a directory-ish path stays csproj. `obj` is
            // never inferred — you ask for it with --emit=obj (or -c).
            if (emit == EmitKind.Csproj && output is not null
                && output.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                emit = EmitKind.File;
            }

            Dictionary<string, UnitFlags>? units = null;
            if (parse.GetValue(compileCommandsOpt) is { } database)
            {
                if (!string.Equals(target, "wat", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("dotcc: error: --compile-commands needs --target=wat");
                    return 1;
                }
                try { units = ReadCompileCommands(database); }
                catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
                {
                    Console.Error.WriteLine($"dotcc: error: cannot read the compilation database '{database}': {ex.Message}");
                    return 1;
                }
                inputs = [.. inputs, .. units.Keys];
            }

            return Run(inputs, output, emit, target, preprocessOnly, includes, defines, sharedFlag, dialect,
                       mdFlag, mmdFlag, depFile, depTargets, debugHeapFlag, imports, warnings, posixPathsFlag, assemblyFlag, units);
        });

        return root.Parse(args).Invoke();
    }

    private enum EmitKind { Csproj, File, Build, Obj }

    /// <summary>
    /// The units a compilation database (<c>compile_commands.json</c>, as CMake and Bear write
    /// it) lists, by full path, each with the <c>-D</c> and <c>-I</c> of its own command line
    /// (an entry's <c>arguments</c>, or its <c>command</c> split as a shell would), relative
    /// paths taken against its <c>directory</c>. Other flags are the build's business, not the
    /// preprocessor's, and are ignored.
    /// </summary>
    private static Dictionary<string, UnitFlags> ReadCompileCommands(string path)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            throw new InvalidDataException("expected a JSON array of entries");
        }
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var units = new Dictionary<string, UnitFlags>(StringComparer.Ordinal);
        foreach (var entry in doc.RootElement.EnumerateArray())
        {
            var dir = entry.TryGetProperty("directory", out var d) && d.GetString() is { } ds
                ? Path.GetFullPath(ds, baseDir) : baseDir;
            var file = entry.TryGetProperty("file", out var f) && f.GetString() is { } fs
                ? fs : throw new InvalidDataException("an entry has no \"file\"");
            List<string> args;
            if (entry.TryGetProperty("arguments", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                args = [.. a.EnumerateArray().Select(x => x.GetString() ?? "")];
            }
            else if (entry.TryGetProperty("command", out var c) && c.GetString() is { } cs)
            {
                args = SplitCommandLine(cs);
            }
            else
            {
                throw new InvalidDataException($"the entry for '{file}' has neither \"arguments\" nor \"command\"");
            }
            var defines = new List<string>();
            var includes = new List<string>();
            for (var i = 1; i < args.Count; i++)
            {
                var arg = args[i];
                if (arg is "-D" or "-I" && i + 1 < args.Count)
                {
                    (arg == "-D" ? defines : includes).Add(arg == "-D" ? args[++i] : Path.GetFullPath(args[++i], dir));
                }
                else if (arg.StartsWith("-D", StringComparison.Ordinal)) { defines.Add(arg[2..]); }
                else if (arg.StartsWith("-I", StringComparison.Ordinal)) { includes.Add(Path.GetFullPath(arg[2..], dir)); }
            }
            units[Path.GetFullPath(file, dir)] = new UnitFlags(defines, includes);
        }
        return units;
    }

    /// <summary>A command line split into its words as a POSIX shell splits it: blanks separate
    /// words, single quotes keep everything, double quotes keep all but a backslash before
    /// <c>"</c>, <c>\</c>, <c>$</c> or <c>`</c>, and a backslash outside quotes keeps the next
    /// character.</summary>
    private static List<string> SplitCommandLine(string command)
    {
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        var inWord = false;
        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (char.IsWhiteSpace(ch))
            {
                if (inWord) { words.Add(word.ToString()); word.Clear(); inWord = false; }
                continue;
            }
            inWord = true;
            if (ch == '\'')
            {
                var end = command.IndexOf('\'', i + 1);
                if (end < 0) { end = command.Length; }
                word.Append(command, i + 1, end - i - 1);
                i = end;
            }
            else if (ch == '"')
            {
                for (i++; i < command.Length && command[i] != '"'; i++)
                {
                    if (command[i] == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\' or '$' or '`') { i++; }
                    word.Append(command[i]);
                }
            }
            else if (ch == '\\' && i + 1 < command.Length) { word.Append(command[++i]); }
            else { word.Append(ch); }
        }
        if (inWord) { words.Add(word.ToString()); }
        return words;
    }

    /// <summary>
    /// <c>EmitKind</c> → <see cref="EmitMode"/> flattening, as a C# 14 extension member so the
    /// one call site reads as <c>emit.ToEmitMode(libraryMode)</c>. Declared inside
    /// <see cref="Program"/> (a top-level static class, as extension blocks require) so the
    /// private <see cref="EmitKind"/> receiver stays private.
    /// </summary>
    extension(EmitKind emit)
    {
        /// <summary>
        /// Flatten the CLI's <c>(EmitKind, -shared)</c> pair into the library's single
        /// <see cref="EmitMode"/> output-shape knob. <c>-shared</c> always wins (a shared
        /// library is csproj-shaped, never file-based), so only a non-library
        /// <c>--emit=file</c> stays file-based — exactly the old
        /// <c>fileBased: emit == File &amp;&amp; !libraryMode</c>. <see cref="EmitKind.Obj"/> is
        /// handled earlier (via <see cref="Compiler.EmitObject"/>) and never reaches here;
        /// <see cref="EmitKind.Build"/> emits the same csproj shell as
        /// <see cref="EmitKind.Csproj"/> (the build step is a separate CLI action).
        /// </summary>
        private EmitMode ToEmitMode(bool libraryMode) => emit switch
        {
            _ when libraryMode => EmitMode.SharedLib,
            EmitKind.File      => EmitMode.File,
            _                  => EmitMode.Csproj,
        };
    }

    private static int Run(
        string[] inputPaths,
        string? outputPath,
        EmitKind emit,
        string? target,
        bool preprocessOnly,
        string[] includeDirs,
        string[] defines,
        bool libraryMode,
        CDialect dialect,
        bool genDeps,
        bool genDepsNoSystem,
        string? depFile,
        string[] depTargets,
        bool debugHeap = false,
        ImportOptions? imports = null,
        WarningFlags warnings = WarningFlags.Default,
        bool posixPaths = false,
        bool managedLibrary = false,
        IReadOnlyDictionary<string, UnitFlags>? units = null)
    {
        imports ??= ImportOptions.Empty;
        if (target is not null
            && !target.Equals("cs", StringComparison.OrdinalIgnoreCase)
            && !target.Equals("wat", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"dotcc: error: unknown --target '{target}' (expected cs or wat)");
            return 1;
        }
        var wat = string.Equals(target, "wat", StringComparison.OrdinalIgnoreCase);
        if (preprocessOnly)
        {
            try
            {
                // Not Console.Out, which flushes after every write: two per token took longer than the preprocessing.
                using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 64 * 1024);
                Compiler.Preprocess(inputPaths, stdout, includeDirs, defines, dialect, wat, units);
            }
            catch (CompileException ex)
            {
                // `#error`, a missing include: a diagnostic, not a crash.
                Console.Error.WriteLine($"dotcc: {ex.Message}");
                return 2;
            }
            return 0;
        }

        if (wat)
        {
            if (imports is { HasAny: true })
            {
                Console.Error.WriteLine("dotcc: warning: -l/-L native library imports are ignored for --target=wat");
            }
            return RunWat(inputPaths, outputPath, includeDirs, defines, dialect, warnings, unit: emit == EmitKind.Obj, units);
        }

        // Separate compilation: `--emit=obj a.c -o a.cs` compiles ONE translation
        // unit to a `.cs` object fragment (no shell/runtime); a later link step
        // merges objects. This is what a CMake/make toolchain calls per file.
        if (emit == EmitKind.Obj)
        {
            if (inputPaths.Length != 1)
            {
                Console.Error.WriteLine("dotcc: --emit=obj compiles one .c at a time");
                return 2;
            }
            // Infer -o from the source when omitted: `foo.c` → `foo.cs` in the
            // current dir (clang's `cc -c foo.c` → `foo.o` convention).
            var objOut = outputPath ?? Path.ChangeExtension(Path.GetFileName(inputPaths[0]), ".cs");
            try
            {
                var frag = Compiler.EmitObject(inputPaths[0], includeDirs, defines, dialect, warnings);
                File.WriteAllText(objOut, frag);
            }
            catch (CompileException ex)
            {
                Console.Error.WriteLine($"dotcc: {ex.Message}");
                return 2;
            }
            // -MD/-MMD: write the header-dependency rule for this TU. The
            // object IS the rule target by default (gcc's `foo.o → foo.d`
            // convention, here `foo.cs → foo.d`); -MT / -MF override both.
            if (genDeps || genDepsNoSystem)
            {
                return WriteDependencyFiles(
                    new[] { inputPaths[0] }, includeSystem: !genDepsNoSystem, depFile, depTargets,
                    defaultTargetFor: _ => objOut,
                    defaultDepPathFor: _ => Path.ChangeExtension(objOut, ".d"),
                    includeDirs, defines, dialect);
            }
            return 0;
        }

        // A `.c` (C) or `.zig` (Zig) input is a source (→ whole-program compile, the
        // default); anything else is a dotcc object fragment (→ link). The object
        // suffix is the build system's choice — CMake's `Generic` platform names them
        // `.obj`, gcc-style `.o`, dotcc-by-hand `.cs` — so we key off "not a source"
        // rather than a fixed object extension. (Compiler.EmitCSharp then dispatches
        // by extension to the C or Zig front-end behind the IFrontend seam.)
        var linking = inputPaths.Length > 0
            && System.Array.TrueForAll(inputPaths, p =>
                !p.EndsWith(".c", System.StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".zig", System.StringComparison.OrdinalIgnoreCase));
        var outDir = outputPath ?? "a.out-cs";
        // Assembly name: last component of -o path (clang convention: -o foo → foo.exe)
        var asmName = Path.GetFileName(outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (asmName.Length == 0) asmName = "a.out";
        // -shared -fassembly: a managed library, linked from objects into a project with its
        // manifest beside it (a program links against both).
        string? libraryManifest = null;
        // The managed libraries among -l (a manifest in a -L dir): the link reads them, and the
        // program's project references theirs, which sit beside the manifests.
        var linkedLibraries = Compiler.ManagedLibraryManifests(imports);
        if (linkedLibraries.Count > 0 && !linking)
        {
            Console.Error.WriteLine("dotcc: error: linking against a managed library (-l with a .dotcc-lib manifest) links objects: compile each unit with --emit=obj first");
            return 1;
        }
        if (managedLibrary)
        {
            if (!linking)
            {
                Console.Error.WriteLine("dotcc: error: -fassembly links objects: compile each unit with --emit=obj, then link the objects");
                return 1;
            }
            if (emit == EmitKind.File)
            {
                Console.Error.WriteLine("dotcc: error: -fassembly writes a project and its manifest: give -o a directory");
                return 1;
            }
            if (imports.StaticArchives.Count > 0 || imports.LinkLibraries.Count > linkedLibraries.Count)
            {
                Console.Error.WriteLine("dotcc: error: -fassembly links only managed libraries (-l with a .dotcc-lib manifest), not native ones (-l, .a/.lib) yet");
                return 1;
            }
        }
        string program;
        var emitMode = emit.ToEmitMode(libraryMode);
        try
        {
            if (managedLibrary)
            {
                (program, libraryManifest) = Compiler.LinkAssembly(inputPaths, asmName, imports);
            }
            else program = linking
                ? Compiler.LinkObjects(inputPaths, emit: emitMode, debugHeap: debugHeap, imports: imports, posixPaths: posixPaths)
                : Compiler.EmitCSharp(
                    inputPaths,
                    includeDirs,
                    defines,
                    emit: emitMode,
                    dialect: dialect,
                    debugHeap: debugHeap,
                    imports: imports,
                    warnings: warnings,
                    posixPaths: posixPaths);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }

        // -MD/-MMD outside obj mode: write one dependency rule per `.c` source
        // (a pure link has no source to scan, so it's skipped). Default target
        // and depfile follow gcc's source-basename `.cs`/`.d` convention; a
        // single -MF names the file when there's one source.
        if (!linking && (genDeps || genDepsNoSystem))
        {
            var sources = inputPaths.Where(p => p.EndsWith(".c", StringComparison.OrdinalIgnoreCase)).ToArray();
            var rc = WriteDependencyFiles(
                sources, includeSystem: !genDepsNoSystem, depFile, depTargets,
                defaultTargetFor: s => Path.ChangeExtension(Path.GetFileName(s), ".cs"),
                defaultDepPathFor: s => Path.ChangeExtension(Path.GetFileName(s), ".d"),
                includeDirs, defines, dialect);
            if (rc != 0) { return rc; }
        }

        switch (emit)
        {
            case EmitKind.File:
                // A single file-based program: write to -o when given (the
                // `-o foo.cs` inference), else to stdout (pipe-to-a-.cs).
                if (outputPath is not null)
                {
                    File.WriteAllText(outputPath, program);
                    Console.Error.WriteLine($"dotcc: wrote {outputPath}");
                }
                else
                {
                    Console.WriteLine(program);
                }
                return 0;

            case EmitKind.Csproj:
            case EmitKind.Build:
            {
                Directory.CreateDirectory(outDir);
                var csprojFile = $"{asmName}.csproj";
                File.WriteAllText(Path.Combine(outDir, "Program.cs"), program);
                var libraryProjects = linkedLibraries
                    .Select(m => Path.GetRelativePath(outDir, Path.ChangeExtension(m, ".csproj")))
                    .ToList();
                File.WriteAllText(Path.Combine(outDir, csprojFile),
                    Compiler.BuildGeneratedCsproj(libraryMode, asmName, imports.StaticArchives, managedLibrary, libraryProjects));
                if (libraryManifest is not null)
                {
                    File.WriteAllText(Path.Combine(outDir, Compiler.LibraryManifestFile(asmName)), libraryManifest);
                }
                if (!libraryMode)
                {
                    // An executable's manifest (long paths on Windows); a library runs in its host's process.
                    File.WriteAllText(Path.Combine(outDir, Compiler.GeneratedAppManifestFile), Compiler.GeneratedAppManifest);
                }
                Console.Error.WriteLine($"dotcc: wrote {outDir}/Program.cs + {csprojFile}");
                if (imports.StaticArchives.Count > 0)
                {
                    // Static archives link only at NativeAOT publish — even `--emit=build`
                    // (dotnet build) leaves the [DllImport] stubs unresolved at runtime.
                    Console.Error.WriteLine(
                        $"dotcc: note: static native archives ({string.Join(", ", imports.StaticArchives)}) " +
                        $"link at NativeAOT publish — run `dotnet publish -c Release -r <RID>` in {outDir}/");
                }
                if (emit == EmitKind.Build)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "dotnet",
                        WorkingDirectory = outDir,
                    };
                    psi.ArgumentList.Add("build");
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add("Release");
                    using var proc = System.Diagnostics.Process.Start(psi);
                    proc!.WaitForExit();
                    if (proc.ExitCode != 0) { return proc.ExitCode; }
                    var artifactNote = managedLibrary
                        ? $"managed library at {outDir}/bin/Release/net10.0/{asmName}.dll; link a program against it with -L{outDir} -l{asmName}."
                        : libraryMode
                        ? $"managed .dll at {outDir}/bin/Release/net10.0/{asmName}.dll. Run `dotnet publish -c Release` in {outDir}/ for the native shared library."
                        : $"dotnet {outDir}/bin/Release/net10.0/{asmName}.dll [args]";
                    Console.Error.WriteLine($"dotcc: OK. {artifactNote}");
                }
                return 0;
            }

            default:
                return 1;
        }
    }

    /// <summary>
    /// Compile the <c>.c</c> inputs to a WebAssembly-text module and write it to
    /// <c>-o</c> (else stdout). Whole-program, like the default C# path; linking of
    /// pre-compiled wasm objects isn't a thing yet. With <paramref name="unit"/>
    /// (<c>--emit=obj</c>) one unit is compiled on its own, what it does not define
    /// imported from <c>env</c>, for measuring a code base unit by unit.
    /// </summary>
    private static int RunWat(
        string[] inputPaths,
        string? outputPath,
        string[] includeDirs,
        string[] defines,
        CDialect dialect,
        WarningFlags warnings,
        bool unit,
        IReadOnlyDictionary<string, UnitFlags>? units = null)
    {
        var sources = inputPaths.Where(p =>
            p.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ||
            p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sources.Length == 0)
        {
            Console.Error.WriteLine("dotcc: error: --target=wat needs .c or .zig source input");
            return 1;
        }
        if (unit && sources.Length != 1)
        {
            Console.Error.WriteLine("dotcc: --target=wat --emit=obj compiles one .c at a time");
            return 2;
        }
        string wat;
        try
        {
            wat = unit
                ? Compiler.EmitWatUnit(sources[0], includeDirs, defines, dialect, warnings)
                : Compiler.EmitWat(sources, includeDirs, defines, dialect, warnings, units);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }
        if (outputPath is not null)
        {
            File.WriteAllText(outputPath, wat);
            Console.Error.WriteLine($"dotcc: wrote {outputPath}");
        }
        else
        {
            Console.WriteLine(wat);
        }
        return 0;
    }

    /// <summary>
    /// Build the <c>zig</c> subcommand tree. Today it carries one leaf, <c>zig test</c> — the
    /// zig-CLI-shaped entry that compiles a <c>.zig</c> file's <c>test "…" {}</c> blocks and runs
    /// them (dotcc's own test runner). The rest of zig's CLI (<c>build</c>, <c>cc</c>,
    /// <c>build-exe</c>, <c>run</c>) is deliberate future scope.
    /// </summary>
    private static Command BuildZigCommand()
    {
        var testInputs = new Argument<string[]>("inputs")
        {
            Description = ".zig source files whose `test \"…\" {}` blocks to compile and run.",
            Arity = ArgumentArity.OneOrMore,
        };
        var testCmd = new Command("test", "Compile a .zig file's tests and run them (like `zig test`).")
        {
            testInputs,
        };
        testCmd.SetAction(parse => RunZigTest(parse.GetValue(testInputs) ?? Array.Empty<string>()));
        return new Command("zig", "Zig-specific subcommands (a zig-CLI-shaped surface over dotcc).")
        {
            testCmd,
        };
    }

    /// <summary>
    /// <c>dotcc zig test &lt;files&gt;</c> — emit the inputs' <c>test</c> blocks as a self-contained
    /// file-based test-runner program (<see cref="Compiler.EmitCSharp"/> in test mode), then compile
    /// and run it via <c>dotnet run</c>, forwarding its exit code (0 = all tests passed). Running from
    /// the CLI is deliberate CLI-tool territory (like <c>--emit=build</c>'s <c>dotnet build</c>) — the
    /// library never spawns a process.
    /// </summary>
    private static int RunZigTest(string[] inputPaths)
    {
        var zig = inputPaths
            .Where(p => p.EndsWith(".zig", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (zig.Length == 0)
        {
            Console.Error.WriteLine("dotcc: error: `zig test` needs at least one .zig input file");
            return 1;
        }
        string program;
        try
        {
            program = Compiler.EmitCSharp(zig, emit: EmitMode.File, testMode: true);
        }
        catch (CompileException ex)
        {
            Console.Error.WriteLine($"dotcc: {ex.Message}");
            return 2;
        }
        // The emitted File program is self-contained (`#:property AllowUnsafeBlocks=true` + the
        // spliced runtime), so a loose `.cs` runs directly via .NET 10 file-based-app support.
        var tmp = Path.Combine(Path.GetTempPath(), $"dotcc-zigtest-{Guid.NewGuid():N}.cs");
        File.WriteAllText(tmp, program);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = "dotnet" };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add(tmp);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                Console.Error.WriteLine("dotcc: error: could not start `dotnet run` for the test runner");
                return 2;
            }
            proc.WaitForExit();
            return proc.ExitCode;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>
    /// Write a Make-format dependency file (<c>-MD</c>/<c>-MMD</c>) for each
    /// source. The rule target(s) come from <c>-MT</c> (or
    /// <paramref name="defaultTargetFor"/>); the output path from a single
    /// <c>-MF</c> (or <paramref name="defaultDepPathFor"/>). With multiple
    /// sources and no <c>-MF</c>, each gets its own default <c>.d</c> so the
    /// rules don't clobber one another.
    /// </summary>
    private static int WriteDependencyFiles(
        string[] sourcePaths,
        bool includeSystem,
        string? depFile,
        string[] depTargets,
        Func<string, string> defaultTargetFor,
        Func<string, string> defaultDepPathFor,
        string[] includeDirs,
        string[] defines,
        CDialect dialect)
    {
        foreach (var src in sourcePaths)
        {
            var targets = depTargets.Length > 0 ? depTargets : new[] { defaultTargetFor(src) };
            var path = depFile is not null && sourcePaths.Length == 1
                ? depFile
                : defaultDepPathFor(src);
            try
            {
                var rule = Compiler.EmitDependencyRule(src, targets, includeSystem, includeDirs, defines, dialect);
                File.WriteAllText(path, rule);
            }
            catch (CompileException ex)
            {
                Console.Error.WriteLine($"dotcc: {ex.Message}");
                return 2;
            }
        }
        return 0;
    }
}
