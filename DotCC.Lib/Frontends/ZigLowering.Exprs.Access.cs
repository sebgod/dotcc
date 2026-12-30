#nullable enable

using DotCC.Ir;
using LALR.CC.LexicalGrammar;

namespace DotCC.Frontends;

/// <summary>Expressions, access: dereference, subscript, slicing and optional unwrap.
/// One concern of the <see cref="ZigLowering"/> binder; class doc + shared state live
/// in the main file.</summary>
internal sealed partial class ZigLowering
{
    /// <summary>The operands of <c>&amp;</c> (<c>&amp;s[1]</c>). A set, since lowering the const at the root of a place can lower
    /// another <c>&amp;</c> first.</summary>
    private readonly HashSet<Item> _addressedElements = new(ReferenceEqualityComparer.Instance);

    /// <summary>A slice with both bounds, <c>a[lo..hi]</c>.</summary>
    private CExpr LowerClosedSlice(Item baseItem, Item loItem, Item hiItem)
    {
        var baseExpr = LowerConstPlace(baseItem) ?? LowerExpr(baseItem);
        var lo = LowerUsizeOperand(loItem);
        CExpr? hi = LowerUsizeOperand(hiItem);
        baseExpr = ReadAfter(baseExpr, ref lo, ref hi);
        return BuildSlice(baseExpr, lo, hi);
    }

    /// <summary>Lowers a postfix access: dereference <c>p.*</c>, subscript, the four slicing forms and the optional unwrap <c>.?</c>.</summary>
    private CExpr LowerAccessExpr(Item expr)
    {
        switch (expr.Content)
        {
            // Postfix deref `p.*` and subscript `a[i]` → the C Unary(Deref)/Index IR.
            case Zig.Deref d:
            {
                var operand = LowerExpr(d.Arg0);
                // `s[a..b].*` (std.fmt's `specifier_arg[0..specifier_arg.len].*`): zig allows it only for a
                // comptime-known length and yields an array COPY. Bound to a `const`, the copy is never
                // written, so the slice itself stands for it; `&copy` coerces back (CoerceToSlice).
                if (operand.Type.Unqualified is CType.Slice) { return operand; }
                // `"ABC…".*` (std.base64's `standard_alphabet_chars`): a string literal is `*const [N:0]u8`, so `.*` is the
                // array VALUE (task #75), a `[N:0]u8` whose count leaves out the NUL. The node stays a dereference, since the
                // value is copied where it is bound and the pointer `s` is not (GH #480).
                if (StringArrayType(operand) is { } text) { return new Unary(UnOp.Deref, operand) { Type = text, IsLValue = true }; }
                // What a function pointer points at is the function, so `fp.*` is the same value typed as the function:
                // C# has no dereference of a function pointer, and `&fp.*` gives the pointer back (GH #488).
                if (operand.Type.Unqualified is CType.Func pointed)
                {
                    if (IsFunctionItself(operand)) { throw new CompileException($"zig: cannot dereference non-pointer type '{ZigName(pointed)}'"); }
                    return Unparen(operand) is Unary { Op: UnOp.AddrOf, Operand: VarRef { Sym.Kind: SymKind.Func } named }
                        ? named
                        : operand with { Type = pointed with { IsFunctionType = true } };
                }
                var pointee = operand.Type.Unqualified switch
                {
                    CType.Pointer p => p.Pointee,
                    CType.Array a => a.Element,
                    _ => operand.Type,
                };
                return new Unary(UnOp.Deref, operand) { Type = pointee, IsLValue = true };
            }
            case Zig.Index ix:
            {
                // A comptime member-list index (`field_names[0]`) folds to a literal — the base is a
                // comptime list with no runtime storage, so it must be caught before LowerExpr sees it.
                if (TryFoldTypeInfoListValue(expr, out var tiIdx)) { return tiIdx; }
                // `fmt[i]` over a comptime STRING with a comptime index (std.Io.Writer.print's format scan)
                // is that byte, a comptime value, so a `switch (fmt[i])` over it folds.
                // Not under `&`, which wants the element's place in the string's data: the address of a folded value
                // would be that of a copy on the current frame.
                if (!_addressedElements.Contains(expr) && AsLitStr(TryEvalComptime(ix.Arg0)) is LitStr cstr)
                {
                    CExpr ciExpr;
                    using (EnterThrowawayHoist()) { ciExpr = LowerUsizeOperand(ix.Arg2); }
                    if (_ir.ConstEval(ciExpr) is { } ci)
                    {
                        var bytes = DotCC.EmitHelpers.StringByteValues(cstr.Segments);
                        if (ci >= 0 && ci < bytes.Count)
                        {
                            // A u8 literal (GH #434): a `99u` would not narrow to a byte.
                            return IntegerLiteral(bytes[(int)ci], CType.UChar);
                        }
                    }
                }
                var baseExpr = LowerExpr(ix.Arg0);
                // An index is a `usize` result location, so a cast builtin there infers it (std.base64's
                // `encoder.alphabet_chars[@truncate(bits >> 18 & 0x3f)]`).
                var idx = LowerUsizeOperand(ix.Arg2);
                CExpr? none = null;
                baseExpr = ReadAfter(baseExpr, ref idx, ref none);
                // `v[i]` of a SIMD vector: a lane read (T5).
                if (baseExpr.Type.Unqualified is CType.Vector laneVector) { return VectorLane(baseExpr, idx, laneVector); }
                // `p[i]` through a single-item pointer to a vector (std.hash.XxHash3's `*align(1) const Block`, task #175) reads
                // a lane of the pointee, as indexing a `*[N]T` reads an element; a `[*]` pointer to vectors indexes vectors.
                if (baseExpr.Type.Unqualified is CType.Pointer { Pointee.Unqualified: CType.Vector pointeeVector }
                    && PointerSizeOfValue(ix.Arg0) is not ("many" or "c"))
                {
                    return VectorLane(new Unary(UnOp.Deref, baseExpr) { Type = pointeeVector, IsLValue = true }, idx, pointeeVector);
                }
                // A tuple subscript `t[N]` (N a literal) reads the Nth element → `.ItemN+1`
                // (Milestone G). A tuple has no runtime indexing (the field is statically named),
                // so a non-literal index is rejected. A pointer to one tuple is indexed as the tuple.
                if (TupleOf(baseExpr) is { Type.Unqualified: CType.Tuple tup } tuple
                    && (ReferenceEquals(tuple, baseExpr) || PointerSizeOfValue(ix.Arg0) is not ("many" or "c")))
                {
                    if (idx is not LitInt { Value: { } n })
                    {
                        throw new IrUnsupportedException(
                            "zig tuple index must be an integer literal (a tuple has no runtime indexing)");
                    }
                    if (n < 0 || n >= tup.Elements.Count)
                    {
                        throw new IrUnsupportedException(
                            $"zig tuple index {n} is out of range (the tuple has {tup.Elements.Count} element(s))");
                    }
                    return ElementOfTuple(tuple, tup, (int)n);
                }
                // A slice subscript indexes through its data pointer: `s[i]` → `s.Ptr[i]`.
                if (baseExpr.Type.Unqualified is CType.Slice slc)
                {
                    var ptr = new Member(baseExpr, "Ptr", false) { Type = new CType.Pointer(slc.Element) };
                    return new DotCC.Ir.Index(ptr, idx) { Type = slc.Element, IsLValue = true };
                }
                // `buf[i]` through a `*[N]T` indexes the pointed-at ARRAY's elements (zig auto-derefs), not an
                // array of arrays: it used to lower to `(buf + i * N)`, a non-lvalue at the wrong stride.
                if (PointedArray(baseExpr) is ({ } pointed, { Element: var pointedElem }))
                {
                    return new DotCC.Ir.Index(pointed, idx) { Type = pointedElem, IsLValue = true };
                }
                // A string literal's own C type has `char` elements; zig's element is a u8 (GH #434).
                var elem = StringArrayType(baseExpr)?.Element ?? baseExpr.Type switch
                {
                    CType.Pointer p => p.Pointee,
                    CType.Array a => a.Element,
                    _ => CType.Int,
                };
                return new DotCC.Ir.Index(baseExpr, idx) { Type = elem, IsLValue = true };
            }

            // Slicing `a[lo..hi]` → a sub-slice fat pointer `{ a.ptr + lo, hi - lo }`. The base
            // may be a slice (re-slice through `.Ptr`), a pointer, or an array (decays); the
            // element type + const-ness ride into the resulting `[]T` / `[]const T`.
            case Zig.SliceRange sr:
                return LowerClosedSlice(sr.Arg0, sr.Arg2, sr.Arg4);

            // Open-ended slicing `a[lo..]` → the high bound is the source length, so the
            // result is `{ a.ptr + lo, sourceLen - lo }`. Only a known-length source (slice
            // or array) has a length; a bare pointer is rejected (as Zig does).
            case Zig.SliceOpen so:
                return LowerOpenSlice(so.Arg0, so.Arg2);

            // Sentinel-terminated slicing `a[lo .. hi :s]` / `a[lo .. :s]`: the same slice as a `[:s]T`. zig asserts
            // `a[hi] == s` only in a SAFE build mode, and dotcc reports `.ReleaseFast`, so the check is not emitted.
            case Zig.SliceRangeSentinel srs:
                return Terminated(LowerClosedSlice(srs.Arg0, srs.Arg2, srs.Arg4), srs.Arg6);
            case Zig.SliceOpenSentinel sos:
                return Terminated(LowerOpenSlice(sos.Arg0, sos.Arg2), sos.Arg5);

            // `.?` optional unwrap. A value optional (CType.Optional → C# `T?`) unwraps via
            // `.Value` (panics on none, matching Zig's `.?`-on-null), and is a place where the
            // optional is one: `o.? = 5`, `&o.?` (GH #560). An optional POINTER is
            // a bare `T*`, so unwrapping is the identity (the non-null pointer is the same
            // value). [V1: the pointer form does not runtime-check for null.]
            case Zig.Unwrap u:
            {
                var operand = LowerExpr(u.Arg0);
                if (operand.Type.Unqualified is CType.Optional opt)
                {
                    return new Member(operand, "Value", false) { Type = opt.Inner, IsLValue = operand.IsLValue };
                }
                return operand;
            }

            default: throw new IrUnsupportedException("zig expression: " + (expr.Content?.GetType().Name ?? "null"));
        }
    }
}
