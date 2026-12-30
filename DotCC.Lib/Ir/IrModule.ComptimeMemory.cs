#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace DotCC.Ir;

/// <summary>The memory of comptime variables while the operand of a <c>comptime</c> is lowered (GH #164). Some of the
/// operand is asked for its value before all of it is lowered (which side of an <c>orelse</c> is taken), and its calls may
/// write to a <c>comptime var</c>. So each part runs once, at its turn, and keeps its value for the whole; a question about a
/// value leaves the memory as it was; and behind a part that could not run at its turn the memory answers nothing.</summary>
internal sealed partial class IrModule
{
    /// <summary>What an operand can reach of the memory of comptime variables.</summary>
    internal sealed class ComptimeMemory
    {
        /// <summary>The variables, and the pointers to such.</summary>
        internal required IReadOnlyList<Symbol> Variables { get; init; }

        /// <summary>Something that is written ahead has not run yet, so the memory is not what it will be: it is not
        /// read.</summary>
        internal bool Hidden { get; set; }

        /// <summary>A part of the operand is running, not only asked for its value.</summary>
        internal bool Running { get; set; }

        /// <summary>The evaluation at hand has used the memory.</summary>
        internal bool Touched { get; set; }

        /// <summary>The structs and arrays that were read as values and that nothing has taken yet, each with what it held
        /// then. They are read in place, so what is written to them meanwhile would show.</summary>
        internal List<(ComptimeValue Held, ComptimeValue Then)> Reads { get; private init; } = [];

        /// <summary>The same memory, not to be read: for a lowering that is only looked at.</summary>
        internal ComptimeMemory ButHidden() => new() { Variables = Variables, Hidden = true, Reads = [.. Reads] };
    }

    /// <summary>The memory of the operand that is being lowered. Null outside one, and when it can reach none.</summary>
    internal ComptimeMemory? OperandMemory { get; set; }

    /// <summary>The value of each part of an operand that has run, by the node (not by what it says: two calls that read
    /// alike are two calls).</summary>
    private readonly Dictionary<CExpr, ComptimeValue> _ran = new(ReferenceEqualityComparer.Instance);

    /// <summary>What comptime variables hold at one moment, to go back to.</summary>
    internal sealed class SavedMemory
    {
        private readonly Dictionary<Symbol, ComptimeValue> _globals;
        private readonly List<(Symbol Variable, ComptimeValue Value)> _variables = [];
        private readonly Dictionary<ComptimeValue, (KeyValuePair<string, ComptimeValue>[]? Fields, string? Active, ComptimeValue[]? Elems)> _parts
            = new(ReferenceEqualityComparer.Instance);

        internal SavedMemory(IrModule module, IReadOnlyList<Symbol> variables)
        {
            _globals = module.ComptimeGlobals;
            foreach (var variable in variables)
            {
                if (!_globals.TryGetValue(variable, out var value)) { continue; }
                _variables.Add((variable, value));
                Save(value);
            }
        }

        /// <summary>Whether <paramref name="value"/> is a struct or an array of this memory.</summary>
        internal bool Holds(ComptimeValue value) => _parts.ContainsKey(value);

        /// <summary>Whether <paramref name="value"/> is, holds or points at a struct or an array of this memory.</summary>
        internal bool IsReachedFrom(ComptimeValue value) => IsReachedFrom(value, new HashSet<ComptimeValue>(ReferenceEqualityComparer.Instance));

        private bool IsReachedFrom(ComptimeValue value, HashSet<ComptimeValue> seen)
        {
            if (Holds(value)) { return true; }
            return value switch
            {
                CtStruct s => seen.Add(s) && s.Fields.Values.Any(field => IsReachedFrom(field, seen)),
                CtArray { IsLiteral: false } a => seen.Add(a) && a.Elems.Any(elem => IsReachedFrom(elem, seen)),
                CtSlice slice => IsReachedFrom(slice.Backing, seen),
                CtElemPtr pointer => IsReachedFrom(pointer.Backing, seen),
                _ => false,
            };
        }

        /// <summary>Whether anything was written since.</summary>
        internal bool IsChanged => _variables.Any(v => !ReferenceEquals(_globals.GetValueOrDefault(v.Variable), v.Value))
            || _parts.Any(part => part.Key switch
            {
                CtStruct s => s.Active != part.Value.Active || s.Fields.Count != part.Value.Fields?.Length
                    || part.Value.Fields.Any(f => !s.Fields.TryGetValue(f.Key, out var now) || !IsSame(now, f.Value)),
                CtArray a => part.Value.Elems is { } elems && !a.Elems.Zip(elems).All(p => IsSame(p.First, p.Second)),
                _ => false,
            });

        /// <summary>Undo what was written since.</summary>
        internal void Restore()
        {
            foreach (var (variable, value) in _variables) { _globals[variable] = value; }
            foreach (var (part, then) in _parts)
            {
                if (part is CtArray a && then.Elems is { } elems) { elems.CopyTo(a.Elems, 0); }
                if (part is not CtStruct s || then.Fields is not { } fields) { continue; }
                s.Fields.Clear();
                foreach (var (name, value) in fields) { s.Fields[name] = value; }
                s.Active = then.Active;
            }
        }

        private void Save(ComptimeValue value)
        {
            switch (value)
            {
                case CtStruct s when !_parts.ContainsKey(s):
                    var fields = s.Fields.ToArray();
                    _parts[s] = (fields, s.Active, null);
                    foreach (var (_, field) in fields) { Save(field); }
                    break;
                case CtArray { IsLiteral: false } a when !_parts.ContainsKey(a):
                    var elems = a.Elems.ToArray();
                    _parts[a] = (null, null, elems);
                    foreach (var elem in elems) { Save(elem); }
                    break;
                case CtSlice slice: Save(slice.Backing); break;
                case CtElemPtr pointer: Save(pointer.Backing); break;
            }
        }

        /// <summary>A struct or an array is itself alone; anything else is what it says.</summary>
        private static bool IsSame(ComptimeValue a, ComptimeValue b) => ReferenceEquals(a, b)
            || a is not (CtStruct or CtArray or CtSlice or CtElemPtr) && a.Equals(b);
    }

    /// <summary>What <paramref name="variables"/> hold now.</summary>
    internal SavedMemory SaveMemory(IReadOnlyList<Symbol> variables) => new(this, variables);

    /// <summary>Run <paramref name="part"/> of the operand at its turn: it does what it does to <paramref name="memory"/>, and
    /// what it gives is kept for the whole, which does not run it again. False, with nothing done, when it has to wait for the
    /// whole: it does something and does not evaluate yet, or it writes to what was read ahead of it as a value.</summary>
    /// <param name="ahead">How many of <see cref="ComptimeMemory.Reads"/> are of what is written ahead of the part; the others
    /// are its own.</param>
    /// <param name="mayStore">Whether a node, apart from its operands, may do anything besides giving a value.</param>
    internal bool RunAtItsTurn(ComptimeMemory memory, CExpr part, int ahead, Func<CExpr, bool> mayStore)
    {
        if (part is LitInt or LitBool or LitFloat or LitStr or DefaultLit || _ran.ContainsKey(part)) { return true; }
        var before = SaveMemory(memory.Variables);
        ComptimeValue? value;
        memory.Touched = false;
        memory.Running = true;
        try { value = TryEvalTop(part, allowCalls: true); }
        finally { memory.Running = false; }
        if (value is null)
        {
            before.Restore();
            return !IsLeftToRun(part);
        }
        if (before.IsChanged && memory.Reads.Take(ahead).Any(read => !SameContents(read.Held, read.Then)))
        {
            before.Restore();
            return false;
        }
        if (!memory.Touched) { return true; }
        if (memory.Reads.Count > ahead) { memory.Reads.RemoveRange(ahead, memory.Reads.Count - ahead); }
        if (value is CtStruct or CtArray && HeldType(part.Type) is not CType.Pointer && before.Holds(value))
        {
            memory.Reads.Add((value, CloneComptime(value, part.Type)));
        }
        else
        {
            _ran[part] = CloneComptime(value, part.Type);
        }
        return true;

        bool IsLeftToRun(CExpr node)
        {
            if (_ran.ContainsKey(node)) { return false; }
            if (mayStore(node)) { return true; }
            var left = false;
            ExprOperands.Map(node, OperandUse.Value, (operand, _) =>
            {
                left = left || IsLeftToRun(operand);
                return operand;
            });
            return left;
        }
    }

    /// <summary>Note that the evaluation at hand reads <paramref name="value"/>, from <paramref name="variable"/> or, when that is
    /// null, from a part that has run. False when that is memory, or leads to memory, that is not to be read now
    /// (<see cref="ComptimeMemory.Hidden"/>).</summary>
    private bool MayRead(Symbol? variable, ComptimeValue value)
    {
        if (OperandMemory is not { } memory || value is not (CtStruct or CtArray or CtSlice or CtElemPtr)) { return true; }
        if (!(variable is not null && memory.Variables.Contains(variable)) && !SaveMemory(memory.Variables).IsReachedFrom(value)) { return true; }
        memory.Touched = true;
        if (!memory.Hidden) { return true; }
        ComptimeMiss ??= (variable is null ? "a comptime variable" : $"'{variable.Name}'") + ", which something written ahead of this may change";
        return false;
    }
}
