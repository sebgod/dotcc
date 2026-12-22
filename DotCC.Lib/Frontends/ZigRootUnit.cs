#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>
/// One root <c>.zig</c> file of the build and the names its declarations get in the emitted program (GH #363). In zig
/// a declaration is its own file's: only an <c>export</c> has a name another object can link to. The emitted C# has one
/// class for every unit, so two roots' private <c>helper</c>, and one root's private <c>abs</c> beside the
/// <c>abs</c> another declares <c>extern</c>, would be one name there.
/// </summary>
/// <remarks>
/// <para>The first root keeps its names as spelled, except one another unit owns. A later root's are qualified by its
/// file (<c>e__helper</c>), as an imported module's are. An <c>export</c> and an <c>extern</c> declaration are always
/// as spelled, and so is a later root's <c>pub</c> function no other unit names, which C code may call by that name.</para>
/// <para>A container of a later root is a type of its own too (<c>e__Point</c>), unless an earlier root declares the
/// same plain data under the same name: that is how two files spell the struct an <c>extern fn</c> passes between
/// them, and one C# type serves both.</para>
/// <para>The names are settled before anything is lowered, since a type is known by its name from then on.</para>
/// </remarks>
internal sealed class ZigRootUnit
{
    /// <summary>What a top-level declaration of a root file says about its name.</summary>
    private enum Linkage
    {
        /// <summary>Only this file can name it.</summary>
        Private,

        /// <summary><c>pub</c>: zig lets an importer name it, and dotcc also C code of the same build.</summary>
        Public,

        /// <summary><c>export</c>: the name is the program's.</summary>
        Export,

        /// <summary><c>extern</c>: the name of a definition elsewhere.</summary>
        Extern,
    }

    private readonly Dictionary<string, Linkage> _names = new(StringComparer.Ordinal);
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sharedTypes = new(StringComparer.Ordinal);
    private readonly bool _first;
    private readonly Lazy<string> _prefix;

    /// <summary>The unit's parse tree.</summary>
    public Item Tree { get; }

    /// <summary>The file the unit was read from.</summary>
    public string Path { get; }

    private readonly string _source;

    private ZigRootUnit(string path, string source, Item tree, bool first, ZigModuleGraph graph)
    {
        (Path, _source, Tree, _first) = (path, source, tree, first);
        // The first root seldom needs one, and then no module it imports has to give up the name.
        _prefix = new Lazy<string>(() => graph.PrefixForRoot(path));
        if (!first) { _ = _prefix.Value; }
        foreach (var decl in ZigLowering.Flatten(tree))
        {
            if (TopLevelName(decl) is { } named) { _names.TryAdd(ZigLowering.NameOf(named.Token), named.Linkage); }
        }
    }

    /// <summary>The build's root units over their parsed files, in command-line order, each knowing the names the others
    /// own. <paramref name="ir"/> holds the C units of a mixed build, lowered already.</summary>
    public static List<ZigRootUnit> ForBuild(IEnumerable<(string Path, string Source, Item Tree)> files, IrModule ir, ZigModuleGraph graph)
    {
        var units = new List<ZigRootUnit>();
        foreach (var (path, source, tree) in files) { units.Add(new ZigRootUnit(path, source, tree, first: units.Count == 0, graph)); }

        var fromC = ir.Functions.Select(f => f.Sym.TargetName).Concat(ir.Globals.Select(g => g.Sym.TargetName)).ToList();
        for (var i = 0; i < units.Count; i++)
        {
            var unit = units[i];
            unit._claimed.UnionWith(fromC);
            for (var j = 0; j < units.Count; j++)
            {
                if (j == i) { continue; }
                // An earlier root's names are taken as they stand; a later root gives way with its private ones.
                unit._claimed.UnionWith(units[j]._names.Where(n => j < i || n.Value is Linkage.Export or Linkage.Extern).Select(n => n.Key));
            }
            if (i == 0) { continue; }
            // A C unit's struct of the same tag is the one the zig file describes, as it is for the first root.
            unit._sharedTypes.UnionWith(unit._names.Keys.Where(n => ir.StructFields.ContainsKey(n) || ir.Enums.Any(e => e.Name == n)));
            for (var j = 0; j < i; j++) { unit._sharedTypes.UnionWith(SamePlainTypes(units[j], unit, graph)); }
        }
        return units;
    }

    /// <summary>The name the program knows the file-scope function or object <paramref name="name"/> by: one this file
    /// declares, or one dotcc derived from such a name (an instance <c>max__u8</c>, a method <c>e__P__get</c>).</summary>
    public string EmittedName(string name)
    {
        var declared = _names.TryGetValue(name, out var linkage);
        if (declared && IsFixed(linkage)) { return name; }
        return _claimed.Contains(name) ? Qualified(name)
            : _first || declared && (linkage == Linkage.Public || name == "main") ? name
            : Qualified(name);
    }

    /// <summary>The name the program knows the container <paramref name="name"/> of this file by.</summary>
    public string TypeName(string name) => _first || _sharedTypes.Contains(name) ? name : Qualified(name);

    /// <summary>The file-scope names another unit may link to.</summary>
    public IEnumerable<string> ExternalNames => _names.Where(n => n.Value is Linkage.Export or Linkage.Public || n.Key == "main").Select(n => n.Key);

    /// <summary><paramref name="name"/> under this file's prefix, which a name derived from a qualified one has already.</summary>
    private string Qualified(string name) => name.StartsWith(_prefix.Value + "__", StringComparison.Ordinal) ? name : $"{_prefix.Value}__{name}";

    /// <summary>True for a name that is the same in every unit, so it is never qualified.</summary>
    private static bool IsFixed(Linkage linkage) => linkage is Linkage.Export or Linkage.Extern;

    /// <summary>The name token of a top-level declaration and its linkage; null for one that names nothing.</summary>
    private static (Item Token, Linkage Linkage)? TopLevelName(Item decl)
    {
        var linkage = decl.Content switch
        {
            Zig.ExportFn or Zig.ExportVar => Linkage.Export,
            Zig.ExternFnProto or Zig.ExternVar or Zig.ExternConst => Linkage.Extern,
            Zig.PubFn or Zig.PubVar or Zig.PubContainer or Zig.InlineFn { Arg0: not null } or Zig.NoinlineFn { Arg0: not null } => Linkage.Public,
            _ => Linkage.Private,
        };
        return ZigLowering.DeclNameToken(decl) is { } token ? (token, linkage) : null;
    }

    /// <summary>The names of the plain containers (fields only, so no function or constant of their own) that
    /// <paramref name="a"/> and <paramref name="b"/> declare alike: the same tokens, every file-scope name among them
    /// standing for a declaration that is alike too.</summary>
    private static IEnumerable<string> SamePlainTypes(ZigRootUnit a, ZigRootUnit b, ZigModuleGraph graph)
    {
        var common = b._names.Keys.Where(a._names.ContainsKey).ToHashSet(StringComparer.Ordinal);
        if (common.Count == 0) { return []; }
        var inA = graph.ConstDeclTokens(a._source, NameTokens(ZigLowering.Flatten(a.Tree)));
        var inB = graph.ConstDeclTokens(b._source, NameTokens(ZigLowering.Flatten(b.Tree)));
        var sameFolder = string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(a.Path)),
            System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(b.Path)), StringComparison.OrdinalIgnoreCase);
        // An `@import` of a file names it by where the unit is; one of a module (`"std"`) means the same everywhere.
        var alike = common.Where(n => inA.TryGetValue(n, out var x) && inB.TryGetValue(n, out var y) && x.Texts.SequenceEqual(y.Texts)
            && (sameFolder || !x.Texts.Any(t => t.EndsWith(".zig\"", StringComparison.Ordinal)))).ToHashSet(StringComparer.Ordinal);
        while (alike.RemoveWhere(n => inA[n].Names.Any(r => (a._names.ContainsKey(r) || b._names.ContainsKey(r)) && !alike.Contains(r))) > 0) { }
        return NameTokens(ZigLowering.Flatten(b.Tree).Where(ZigLowering.IsPlainContainer)).Select(ZigLowering.NameOf).Where(alike.Contains);
    }

    /// <summary>The name token of each of the top-level declarations <paramref name="decls"/> that has one.</summary>
    private static IEnumerable<Item> NameTokens(IEnumerable<Item> decls) => decls.Select(ZigLowering.DeclNameToken).OfType<Item>();
}
