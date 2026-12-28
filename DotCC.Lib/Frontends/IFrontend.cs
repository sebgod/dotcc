#nullable enable

using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Frontends;

/// <summary>
/// A source language's front half of the pipeline — the N-axis seam mirroring
/// <see cref="ITarget"/> on the M (backend) axis. A frontend lexes/parses its own
/// source language and binds it to the neutral typed IR, returning the
/// backend-agnostic <see cref="IrModule"/> that any <see cref="ITarget"/> backend
/// then projects onto its surface language. So a second source language (Zig, …) is
/// "implement <see cref="IFrontend"/> again", exactly as a second target is
/// "implement <see cref="ITarget"/> again" — neither has to untangle the other.
/// <para>Implementations live in <c>DotCC.Frontends</c>: <c>CFrontend</c> and
/// <c>ZigFrontend</c> (whose binder is <c>ZigLowering</c>).</para>
/// </summary>
internal interface IFrontend
{
    /// <summary>Lex, parse and bind every input translation unit to the typed IR,
    /// flushing source-level diagnostics, and return the resulting
    /// <see cref="IrModule"/>.</summary>
    IrModule BuildIr(FrontendRequest request);
}

/// <summary>
/// A language-neutral compilation request handed to an <see cref="IFrontend"/>. The
/// knobs are general enough that any larger source language carries some form of
/// them: a set of input units, header/include search dirs, predefined symbols, a
/// dialect/standard version, strictness flags, the target's identifier policy, and
/// the enabled diagnostic warnings. A frontend that has no analogue for a field
/// simply ignores it (Zig has no preprocessor <c>Defines</c>, for instance;
/// <c>TestMode</c> is honored only by the Zig front-end — <c>dotcc zig test</c> —
/// and ignored by C). <c>ObjectKey</c> is set when the one input unit compiles to an
/// object (<c>--emit=obj</c>): it names the unit, for its internal-linkage names.
/// </summary>
internal sealed record FrontendRequest(
    IReadOnlyList<string> InputPaths,
    IReadOnlyList<string>? IncludeDirs = null,
    IReadOnlyList<string>? Defines = null,
    CDialect? Dialect = null,
    INameLegalizer? Names = null,
    WarningFlags Warnings = WarningFlags.Default,
    bool TestMode = false,
    string? ObjectKey = null,
    SourceLibrary? Library = null,
    IReadOnlyDictionary<string, UnitFlags>? Units = null)
{
    /// <summary>The target runtime's own objects, where they are not the C# runtime's
    /// (<see cref="IrModule.OpaqueObjects"/>).</summary>
    public IReadOnlyDictionary<string, (int Size, int Align)>? OpaqueObjects { get; init; }
}

/// <summary>
/// A library compiled from C together with the program, the way the wat target carries its
/// libc. <see cref="Unit"/> gives the source of the unit that defines a name (a function or a
/// data object; one per file, named after it, as musl lays its sources out), or null when the
/// library has none. <see cref="Header"/> gives a header private to the library (musl's
/// <c>libm.h</c>), which a library unit's <c>#include</c> finds before any other.
/// <see cref="MainArguments"/> names the functions the program's entry calls for the arguments
/// of a <c>main</c> that takes them (argc, then argv), which the front end binds with the rest.
/// </summary>
internal sealed record SourceLibrary(Func<string, ReadOnlyMemory<byte>?> Unit, Func<string, ReadOnlyMemory<byte>?> Header)
{
    /// <summary>The library's functions that give <c>main</c> its argc and argv, or none.</summary>
    public IReadOnlyList<string> MainArguments { get; init; } = [];
}
