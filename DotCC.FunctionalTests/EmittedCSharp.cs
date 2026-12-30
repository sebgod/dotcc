#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotCC.FunctionalTests;

/// <summary>
/// Compiles the C# that dotcc emits, with Roslyn, in this process and in memory.
/// <para>A program ends with its own copy of the runtime: more than fifteen thousand lines, the same in every program, which took
/// 1.7 of the 1.8 seconds of CPU of a test (GH #641). So the runtime is compiled once, and a program without its copy against
/// that. Each program still loads a runtime of its own, because the runtime has state: open files, <c>errno</c>, what
/// <c>atexit</c> registered.</para>
/// <para>What a program uses of the runtime has to be <c>public</c> for that, as it has to be for a program that is linked
/// against a managed library.</para>
/// </summary>
internal static class EmittedCSharp
{
    /// <summary>Set to <c>1</c>, every program is compiled whole, as a user gets it. CI does so in two of its jobs.</summary>
    internal const string WholeProgramsEnv = "DOTCC_TEST_WHOLE_PROGRAMS";

    private static readonly bool WholePrograms = Environment.GetEnvironmentVariable(WholeProgramsEnv) == "1";

    /// <summary>The runtime for each combination of <see cref="RuntimePieces"/>, compiled when the first program needs it.</summary>
    private static readonly Lazy<SharedRuntime>[] Runtimes = Enumerable.Range(0, (int)RuntimePieces.All + 1)
        .Select(pieces => new Lazy<SharedRuntime>(() => new SharedRuntime((RuntimePieces)pieces))).ToArray();

    /// <summary>The assemblies of the shared framework, which is what a user's project references. Every compilation gets the same
    /// objects, so Roslyn reads each assembly once.</summary>
    private static readonly IReadOnlyList<MetadataReference> Framework = FrameworkAssemblies()
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();

    /// <summary>The managed assemblies among those the host resolved for this process that belong to the framework, not to the
    /// tests.</summary>
    private static IEnumerable<string> FrameworkAssemblies()
    {
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "";
        return (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator)
            .Where(path => File.Exists(Path.Combine(framework, Path.GetFileName(path))));
    }

    /// <summary>Compile the program <paramref name="source"/>, against <paramref name="libraries"/> if it is linked against managed
    /// ones, and load it into <paramref name="context"/>.</summary>
    internal static Assembly LoadProgram(string source, AssemblyLoadContext context, IReadOnlyList<MetadataReference> libraries)
    {
        var name = "DotCCEmitted_" + Guid.NewGuid().ToString("N");
        if (!WholePrograms && Compiler.WithoutRuntime(source) is var (program, pieces))
        {
            var runtime = Runtimes[(int)pieces].Value;
            var tree = Parse(program);
            if (!runtime.Mentions(tree))
            {
                var image = Compile(tree, name, OutputKind.ConsoleApplication, [.. libraries, runtime.Reference],
                    "against the public members of the runtime");
                Load(runtime.Image, context);
                return Load(image, context);
            }
        }
        return Load(Compile(Parse(source), name, OutputKind.ConsoleApplication, libraries), context);
    }

    /// <summary>Compile the library <paramref name="source"/>, whole, to an assembly called <paramref name="name"/>.</summary>
    internal static byte[] CompileLibrary(string source, string name, IReadOnlyList<MetadataReference> libraries) =>
        Compile(Parse(source), name, OutputKind.DynamicallyLinkedLibrary, libraries);

    /// <summary>Load the compiled <paramref name="image"/> into <paramref name="context"/>.</summary>
    internal static Assembly Load(byte[] image, AssemblyLoadContext context) => context.LoadFromStream(new MemoryStream(image));

    /// <summary>The syntax of <paramref name="source"/> without the <c>#:</c> lines of a file-based program, which only
    /// <c>dotnet run</c> reads.</summary>
    private static SyntaxTree Parse(string source)
    {
        while (source.StartsWith("#:", StringComparison.Ordinal)) { source = source[(source.IndexOf('\n') + 1)..]; }
        return CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
    }

    private static CSharpCompilation Compilation(SyntaxTree source, string name, OutputKind kind, IReadOnlyList<MetadataReference> references) =>
        CSharpCompilation.Create(name, [source], [.. Framework, .. references], new CSharpCompilationOptions(
            kind,
            allowUnsafe: true,
            optimizationLevel: OptimizationLevel.Debug,
            // As in the generated project. Warnings are not looked at: tests assert on what a program does.
            nullableContextOptions: NullableContextOptions.Disable));

    /// <summary>The image of the program or library <paramref name="source"/>. C# that does not compile is a bug in dotcc, not in
    /// what it compiled, so the exception shows that C# and says <paramref name="how"/> it was compiled.</summary>
    private static byte[] Compile(
        SyntaxTree source, string name, OutputKind kind, IReadOnlyList<MetadataReference> references, string how = "whole") =>
        Emit(Compilation(source, name, kind, references), out var errors)
        ?? throw new InvalidOperationException($"Roslyn rejected emitted C#, compiled {how}:\n{errors}\n\n--- source ---\n{source}");

    /// <summary>The image of <paramref name="compilation"/>, or null and its <paramref name="errors"/>, one per line.</summary>
    private static byte[]? Emit(CSharpCompilation compilation, out string errors)
    {
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        errors = string.Join('\n', result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        return result.Success ? image.ToArray() : null;
    }

    /// <summary>The runtime as an assembly.</summary>
    private sealed class SharedRuntime
    {
        /// <summary>The names in the runtime's source that mean a type of its own, or a type or a namespace of .NET.</summary>
        private readonly HashSet<string> _names;

        internal byte[] Image { get; }

        internal MetadataReference Reference { get; }

        internal SharedRuntime(RuntimePieces pieces)
        {
            var source = Parse(Compiler.RuntimeSource(pieces));
            var compilation = Compilation(source, $"DotCCRuntime_{(int)pieces}", OutputKind.DynamicallyLinkedLibrary, []);
            Image = Emit(compilation, out var errors) ?? throw new InvalidOperationException($"Roslyn rejected the runtime:\n{errors}");
            Reference = MetadataReference.CreateFromImage(Image);

            var root = source.GetCompilationUnitRoot();
            var model = compilation.GetSemanticModel(source);
            var imported = root.Usings.Select(u => u.Name is { } name ? model.GetSymbolInfo(name).Symbol : null).OfType<INamespaceSymbol>().ToList();
            _names = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText).Distinct()
                .Where(name => compilation.GlobalNamespace.GetMembers(name).Any()
                    || imported.Any(n => n.GetTypeMembers(name).Any(t => t.DeclaredAccessibility == Accessibility.Public)))
                .ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Whether <paramref name="program"/> declares one of the names that the runtime looks up outside its classes. Where
        /// the two are one file, the runtime then means the program's (GH #644), so such a program is compiled whole.</summary>
        internal bool Mentions(SyntaxTree program) => program.GetRoot()
            .DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or ClassDeclarationSyntax
                or FieldDeclarationSyntax or VariableDeclarationSyntax)
            .Any(n => n switch
            {
                BaseTypeDeclarationSyntax type => _names.Contains(type.Identifier.ValueText),
                MethodDeclarationSyntax function => _names.Contains(function.Identifier.ValueText),
                VariableDeclaratorSyntax variable => _names.Contains(variable.Identifier.ValueText),
                UsingDirectiveSyntax { Alias: { } alias } => _names.Contains(alias.Name.Identifier.ValueText),
                _ => false,
            });
    }
}
