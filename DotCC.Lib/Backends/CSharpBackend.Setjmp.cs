#nullable enable

using System.Text;

namespace DotCC.Backends;

using DotCC.Ir;

/// <summary><c>setjmp</c> and <c>longjmp</c> over C#'s exceptions.</summary>
internal sealed partial class CSharpBackend
{
    /// <summary>What a <c>longjmp</c> comes back to: a <c>try</c> under a label, which a handler for the <c>longjmp</c>s to it goes
    /// back to. The runtime's <c>longjmp</c> throws what the buffer holds, the call of the function and the number of the
    /// <c>setjmp</c>, so the handler tells its own from all others by numbers, and those go on to where they belong.</summary>
    private void Region(StringBuilder sb, SetjmpRegion r, int ind)
    {
        var pad = Pad(ind);
        var label = SetjmpRegions.Label(r.Number);
        sb.Append(pad).Append(label).Append(":\n");
        sb.Append(pad).Append("try\n");
        Stmt(sb, r.Body, ind);
        var isOurs = $"__jmp.Frame == {r.Frame.TargetName}" + (r.Point is null ? $" && __jmp.Point == {r.Number}" : "");
        sb.Append(pad).Append($"catch (Libc.LongJmpException __jmp) when ({isOurs})\n");
        sb.Append(pad).Append("{\n");
        sb.Append(Pad(ind + 1)).Append($"{r.Value.TargetName} = __jmp.Value;\n");
        if (r.Point is { } point) { sb.Append(Pad(ind + 1)).Append($"{point.TargetName} = __jmp.Point;\n"); }
        sb.Append(Pad(ind + 1)).Append($"goto {label};\n");
        sb.Append(pad).Append("}\n");
    }
}
