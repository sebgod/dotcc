#nullable enable

using System.Collections.Generic;
using DotCC.Ir;

namespace DotCC.Backends;

/// <summary>
/// What goes from one C file of the program to another. Each file has its own idea of a type (<see cref="ProgramTypes"/>): one
/// defines <c>struct state</c> and returns a pointer to it, another has only heard of the tag, and a third has a private struct of
/// that name. To C the first two mean one type, and so do an enum in one file and the integer that carries it in another. C# sees
/// two, so where a file uses a function or an object that another one defines, the value is converted from the type it has there to
/// the one it has here, and an argument the other way.
/// </summary>
internal sealed partial class CSharpBackend
{
    /// <summary>The type of the function <paramref name="s"/> as the program defines it, which the file of a call can have another idea
    /// of; null for what is no function.</summary>
    private static CType.Func? DefinedSignature(Symbol? s) => s is { Kind: SymKind.Func } ? s.Type.Unqualified as CType.Func : null;

    /// <summary>The value of a call. C# can have another type for it than the file that makes the call: a function of the runtime
    /// cannot name a type that the program itself defines (<c>opendir</c>'s <c>DIR</c>), and one of another file returns what that
    /// file has for the type.</summary>
    private (string Text, int Precedence) CallValue(Call c)
    {
        if (CallsLibrary(c) && LowerAtomicCall(c) is var (_, value)) { return value; }
        var text = CallText(c);
        var type = c.Type.Unqualified;
        var differs = c.CalleeSym is { FromSystemHeader: true }
            ? type is CType.Pointer { Pointee.Unqualified: CType.Named { Name: var name } } && ProgramDefinesType(name)
            : DefinedSignature(c.CalleeSym) is { } defined && _module?.DifferByFile(defined.Return, type) == true;
        return !differs ? (text, PPostfix)
            : type is CType.Named ? (View(text, Cs(DefinedSignature(c.CalleeSym)?.Return.Unqualified ?? type), Cs(type)), PPostfix)
            : ($"({Cs(type)}){text}", PUnary);
    }

    /// <summary>The argument <paramref name="arg"/> for a parameter that is <paramref name="here"/> in the file that calls the
    /// function, and <paramref name="there"/> where it is defined. A struct has the same members in both, so its bytes are the
    /// value.</summary>
    private string ArgumentTo(CExpr arg, CType here, CType there)
    {
        if (_module?.DifferByFile(here, there) != true) { return CoercedArg(arg, here); }
        return there.Unqualified is CType.Named ? View(CoercedArg(arg, here), Cs(here.Unqualified), Cs(there.Unqualified))
            : TryCoerceCast(arg, there, out var text) ? text
            : Sub(new Cast(there, arg) { Type = there }, PAssign);
    }

    /// <summary>The spelling of a function that a file names as a value: a method group, which has the type the function is defined
    /// with, or, if it has another one here, a pointer of that type.</summary>
    private (string Text, int Precedence) FunctionValue(VarRef function)
    {
        var text = $"&{function.Sym.TargetName}";
        return DefinedOtherwise(function) is { } defined ? ($"({Cs(function.Type)})({Cs(defined)}){text}", PUnary) : (text, PUnary);
    }

    /// <summary>The type that <paramref name="function"/> is defined with, if C# has another for the one it has in this place, else null:
    /// the file declares it with types of its own, or as <c>int f();</c>, which does not say what it takes. (A calling convention of
    /// zig's is the caller's business.)</summary>
    private CType.Func? DefinedOtherwise(VarRef function) =>
        function.Sym.Type.Unqualified is CType.Func own && function.Type.Unqualified is CType.Func here
            && own.IsNativeCallConv == here.IsNativeCallConv && Cs(own) != Cs(here) ? own : null;

    /// <summary>The spelling of the object that <paramref name="s"/> declares <c>extern</c> with a type of its file's own, where the
    /// program's object is named <paramref name="name"/> and has the type <paramref name="defined"/>. (A pointer is stored so that
    /// each file reads it as the type it has there, <see cref="NintStorage"/>.)</summary>
    private string ObjectOfOtherFile(Symbol s, string name, CType defined) => (s.Type.Unqualified, defined.Unqualified) switch
    {
        (CType.Array here, CType.Array there) => $"(({Cs(new CType.Pointer(here.Element))}){name})",
        var (here, there) => $"System.Runtime.CompilerServices.Unsafe.As<{Cs(there)}, {Cs(here)}>(ref {name})",
    };
}
