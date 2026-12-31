#nullable enable

using System;

namespace DotCC.Libc;

// A `T` here is any blittable type, a value optional (`Nullable<T>`) included. C#'s `unmanaged` constraint refuses that
// one, although C# has pointers to it and its layout is blittable, so there is no constraint (GH #130); CS8500 is the
// warning that a pointer to an unconstrained `T` might be one to a managed type, which the lowering never makes.
#pragma warning disable CS8500

/// <summary>
/// The runtime backing for the Zig front-end's curated <c>std.mem</c> helpers and the
/// <c>@memcpy</c>/<c>@memset</c> mem-builtins. Auto-spliced into every emitted program (the
/// <c>DotCC.Libc/*.cs</c> <c>&lt;EmbeddedResource&gt;</c> glob) and compiled into
/// <c>DotCC.Libc.dll</c> for the unit tests, exactly like <see cref="Slice{T}"/> /
/// <see cref="ZigAlloc"/>.
/// </summary>
/// <remarks>
/// dotcc does not model <c>std</c> in general; it lowers a curated set of the most common slice
/// utilities onto these faithful primitives. Each is generic over the (unmanaged) element type —
/// the Zig-lowering emits <c>ZigMem.{Method}&lt;T&gt;(…)</c> with the element type baked in by the
/// C# backend (see <c>DotCC.Ir.ZigMemCall</c>).
/// </remarks>
public static class ZigMem
{
    /// <summary>The write of elements of size zero, which moves no bytes (the arguments are evaluated before it).</summary>
    public static void Nothing() { }

    /// <summary><c>std.mem.eql(T, a, b)</c> — element-wise equality of two slices: equal length
    /// AND identical contents. Compared BYTE-wise, which equals element equality for the scalar
    /// element types Zig <c>eql</c> is used with (a packed slice of a primitive has no padding); an
    /// optional has padding, so those compare one by one (see <see cref="SameElem{T}"/>).</summary>
    public static unsafe bool Eql<T>(ConstSlice<T> a, ConstSlice<T> b)
    {
        if (a.Len != b.Len) { return false; }
        if (default(T) is null)
        {
            for (ulong i = 0; i < a.Len; i++) { if (!SameElem(a.Ptr + i, b.Ptr + i)) { return false; } }
            return true;
        }
        var bytes = checked((int)(a.Len * ZigAlloc.SizeOf<T>()));
        return new System.ReadOnlySpan<byte>(a.Ptr, bytes).SequenceEqual(new System.ReadOnlySpan<byte>(b.Ptr, bytes));
    }

    /// <summary><c>std.mem.copyForwards(T, dest, source)</c> — and <c>@memcpy(dest, source)</c> —
    /// copy <c>source.len</c> elements into <c>dest</c> from front to back. The ascending order is
    /// exactly Zig's <c>copyForwards</c>, and is equally correct for the non-overlapping
    /// <c>@memcpy</c>. <c>dest.len &gt;= source.len</c> is the caller's contract, as in Zig.</summary>
    public static unsafe void CopyForwards<T>(Slice<T> dest, ConstSlice<T> source)
    {
        T* d = dest.Ptr;
        T* s = source.Ptr;
        for (ulong i = 0; i < source.Len; i++) { d[i] = s[i]; }
    }

    /// <summary><c>@memcpy(dest, source)</c> with a many-item pointer SOURCE (<c>items.ptr</c>, std.Deque, task #194):
    /// <c>dest.len</c> elements are copied, as zig takes the length from the operand that has one.</summary>
    public static unsafe void CopyForwards<T>(Slice<T> dest, T* source)
    {
        T* d = dest.Ptr;
        for (ulong i = 0; i < dest.Len; i++) { d[i] = source[i]; }
    }

    /// <summary><c>@memcpy(dest, source)</c> with a many-item pointer DEST: <c>source.len</c> elements are copied.</summary>
    public static unsafe void CopyForwards<T>(T* dest, ConstSlice<T> source)
    {
        T* s = source.Ptr;
        for (ulong i = 0; i < source.Len; i++) { dest[i] = s[i]; }
    }

    /// <summary><see cref="CopyForwards{T}(Slice{T}, ConstSlice{T})"/> over a slice of POINTERS (a <c>[N]?*T</c> array
    /// copy, std.Treap's <c>new.children = old.children</c>): C# takes no pointer type argument, so the type argument is
    /// the pointee.</summary>
    public static unsafe void CopyForwards<T>(PtrSlice<T> dest, ConstPtrSlice<T> source)
    {
        T** d = dest.Ptr;
        T** s = source.Ptr;
        for (ulong i = 0; i < source.Len; i++) { d[i] = s[i]; }
    }

    /// <summary>zig <c>@constCast</c> of a <c>[]const T</c> slice: the <c>[]T</c> over the same pointer and length.</summary>
    public static unsafe Slice<T> ConstCast<T>(ConstSlice<T> slice) => new(slice.Ptr, slice.Len);

    /// <summary><c>@memmove(dest, source)</c> — copy <c>source.len</c> elements into <c>dest</c> where the two
    /// may OVERLAP (array_list's in-place shifts): the direction is chosen so every element is read before it
    /// is overwritten, as C's <c>memmove</c>.</summary>
    public static unsafe void Move<T>(Slice<T> dest, ConstSlice<T> source)
    {
        T* d = dest.Ptr;
        T* s = source.Ptr;
        if (d <= s)
        {
            for (ulong i = 0; i < source.Len; i++) { d[i] = s[i]; }
        }
        else
        {
            for (ulong i = source.Len; i > 0; i--) { d[i - 1] = s[i - 1]; }
        }
    }

    /// <summary><c>@memmove(dest, source)</c> with a many-item pointer SOURCE: <c>dest.len</c> elements, overlap-safe.</summary>
    public static unsafe void Move<T>(Slice<T> dest, T* source)
        => Move(dest, new ConstSlice<T>(source, dest.Len));

    /// <summary><c>@memmove(dest, source)</c> with a many-item pointer DEST: <c>source.len</c> elements, overlap-safe.</summary>
    public static unsafe void Move<T>(T* dest, ConstSlice<T> source)
        => Move(new Slice<T>(dest, source.Len), source);

    /// <summary><see cref="Move{T}(Slice{T}, ConstSlice{T})"/> over a slice of POINTERS; the type argument is the
    /// pointee.</summary>
    public static unsafe void Move<T>(PtrSlice<T> dest, ConstPtrSlice<T> source)
    {
        T** d = dest.Ptr;
        T** s = source.Ptr;
        if (d <= s)
        {
            for (ulong i = 0; i < source.Len; i++) { d[i] = s[i]; }
        }
        else
        {
            for (ulong i = source.Len; i > 0; i--) { d[i - 1] = s[i - 1]; }
        }
    }

    /// <summary><c>@memset(dest, value)</c> — set every element of <c>dest</c> to
    /// <paramref name="value"/>.</summary>
    public static unsafe void Set<T>(Slice<T> dest, T value)
    {
        T* d = dest.Ptr;
        for (ulong i = 0; i < dest.Len; i++) { d[i] = value; }
    }

    /// <summary><see cref="Set{T}(Slice{T}, T)"/> over a slice of POINTERS (<c>@memset(&amp;ptrs, null)</c>); the type
    /// argument is the pointee.</summary>
    public static unsafe void Set<T>(PtrSlice<T> dest, T* value)
    {
        T** d = dest.Ptr;
        for (ulong i = 0; i < dest.Len; i++) { d[i] = value; }
    }

    /// <summary><c>std.mem.span(ptr)</c> for a NUL-sentinel pointer (<c>[*:0]T</c>, dotcc's V1
    /// sentinel = 0) — scan to the first all-zero element and return the <c>[]const T</c> slice
    /// BEFORE it (the length excludes the sentinel, exactly as Zig). The scan is byte-wise so it
    /// covers any unmanaged element type with a zero sentinel; the common case is the <c>char*</c>
    /// C-string <c>[*:0]const u8</c>. Returns a const slice (dotcc erases the sentinel, so a mutable
    /// <c>[:0]T</c> result is a documented cut).</summary>
    public static unsafe ConstSlice<T> SpanZ<T>(T* p)
    {
        ulong n = 0;
        while (!IsZeroElem(p + n)) { n++; }
        return new ConstSlice<T>(p, n);
    }

    /// <summary><c>std.mem.sliceTo(s, end)</c> over a const slice (or an array / string literal viewed as one): the
    /// elements before the first one equal to <paramref name="end"/>, or all of them when none is (task #127).</summary>
    public static unsafe ConstSlice<T> SliceTo<T>(ConstSlice<T> s, T end)
    {
        ulong n = 0;
        while (n < s.Len && !SameElem(s.Ptr + n, &end)) { n++; }
        return new ConstSlice<T>(s.Ptr, n);
    }

    /// <summary><c>std.mem.sliceTo(s, end)</c> over a mutable slice: the same prefix, still mutable, as zig preserves
    /// the pointer's constness.</summary>
    public static unsafe Slice<T> SliceTo<T>(Slice<T> s, T end)
    {
        ulong n = 0;
        while (n < s.Len && !SameElem(s.Ptr + n, &end)) { n++; }
        return new Slice<T>(s.Ptr, n);
    }

    /// <summary><c>std.mem.sliceTo(p, end)</c> over a many-item pointer (<c>[*:end]T</c> / <c>[*c]T</c>): unbounded, the
    /// elements before the first one equal to <paramref name="end"/>, which zig takes as the pointer's sentinel.</summary>
    public static unsafe ConstSlice<T> SliceToSentinel<T>(T* p, T end)
    {
        ulong n = 0;
        while (!SameElem(p + n, &end)) { n++; }
        return new ConstSlice<T>(p, n);
    }

    /// <summary>Byte-wise equality of two elements, AOT-clean for any blittable type (no equality constraint), as
    /// <see cref="IsZeroElem{T}"/> is for the zero sentinel. An optional (the one <c>T</c> whose default is null) may have
    /// padding between its flag and its payload, so it compares by value: both null, or equal payloads.</summary>
    private static unsafe bool SameElem<T>(T* a, T* b)
    {
        if (default(T) is null) { return System.Collections.Generic.EqualityComparer<T>.Default.Equals(*a, *b); }
        byte* x = (byte*)a;
        byte* y = (byte*)b;
        for (var k = 0; k < (int)ZigAlloc.SizeOf<T>(); k++) { if (x[k] != y[k]) { return false; } }
        return true;
    }

    /// <summary>True when the element at <paramref name="p"/> is all-zero bytes — the sentinel test
    /// for <see cref="SpanZ{T}"/>. Byte-wise so it is AOT-clean and works for any unmanaged
    /// element type without an equality constraint.</summary>
    private static unsafe bool IsZeroElem<T>(T* p)
    {
        byte* b = (byte*)p;
        for (var k = 0; k < (int)ZigAlloc.SizeOf<T>(); k++) { if (b[k] != 0) { return false; } }
        return true;
    }

    /// <summary>The payload of a value optional, IN PLACE: zig's by-ref capture <c>if (opt) |*v|</c> (std.enums.EnumMap)
    /// points <c>v</c> at the optional's own payload, so a write through <c>v</c> changes the optional and a later write to
    /// the optional is seen through <c>v</c>. <see cref="System.Nullable.GetValueRefOrDefaultRef{T}"/> is the BCL's ref to
    /// that field (no layout assumption); the caller has already tested <c>HasValue</c>.</summary>
    public static unsafe T* OptionalPayload<T>(T?* optional) where T : unmanaged
        => (T*)System.Runtime.CompilerServices.Unsafe.AsPointer(
            ref System.Runtime.CompilerServices.Unsafe.AsRef(in System.Nullable.GetValueRefOrDefaultRef(in *optional)));

    /// <summary>The payload of an optional over a type of size zero, in place: it has no bytes, so any address in the
    /// optional serves.</summary>
    public static unsafe T* OptionalPayload<T>(ZeroOptional<T>* optional) where T : struct => (T*)optional;

    /// <summary>The payload of an error union, in place, for a store to a part of it (GH #621): C# lets nothing store to
    /// <see cref="ErrUnion{T}.Value"/> itself.</summary>
    public static unsafe T* ErrorPayload<T>(ErrUnion<T>* union) where T : unmanaged
        => (T*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in union->Value));

    /// <summary>zig's <c>o.?</c> as a place, for a store to it (<c>o.? = v</c>) and for its address (<c>&amp;o.?</c>), since
    /// <c>Nullable.Value</c> can only be read (GH #560): <see cref="OptionalPayload{T}(T?*)"/>, after the panic that reading
    /// the payload of a null optional gives.</summary>
    public static unsafe T* Unwrap<T>(T?* optional) where T : unmanaged
        => optional->HasValue ? OptionalPayload(optional) : throw new System.InvalidOperationException("attempt to use null value");

    /// <summary><see cref="Unwrap{T}(T?*)"/> for a payload of size zero.</summary>
    public static unsafe T* Unwrap<T>(ZeroOptional<T>* optional) where T : struct
        => optional->HasValue ? OptionalPayload(optional) : throw new System.InvalidOperationException("attempt to use null value");
}

#pragma warning restore CS8500
