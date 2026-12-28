#nullable enable

namespace DotCC.Libc;

// A `T` here is any blittable type, a value optional (`Nullable<T>`) included. C#'s `unmanaged` constraint refuses that
// one, although C# has pointers to it and its layout is blittable, so there is no constraint (GH #130); CS8500 is the
// warning that a pointer to an unconstrained `T` might be one to a managed type, which the lowering never makes.
#pragma warning disable CS8500

/// <summary>
/// The runtime backing for the Zig front-end's allocators (Milestone F) — the shared
/// <c>std.mem.Allocator</c> abstraction. Auto-spliced into every emitted program (the
/// <c>DotCC.Libc/*.cs</c> <c>&lt;EmbeddedResource&gt;</c> glob) and compiled into
/// <c>DotCC.Libc.dll</c> for the unit tests, exactly like <see cref="Slice{T}"/> /
/// <see cref="ErrUnion{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Zig's <c>std.mem.Allocator</c> is a fat pointer <c>{ ptr, *vtable }</c> whose high-level
/// generic methods (<c>alloc</c>/<c>free</c>) dispatch through a vtable of raw byte-level
/// function pointers. dotcc mirrors that shape with <see cref="Allocator"/> (the fat pointer),
/// <see cref="AllocatorVTable"/> (the fn-ptr table), and a second concrete allocator,
/// <see cref="FixedBufferAllocator"/>, to exercise genuine indirect dispatch.
/// </para>
/// <para>
/// <b>Devirtualization.</b> When the lowering can PROVE the allocator is the statically-known
/// C-heap default (<c>std.heap.page_allocator</c> / <c>std.heap.c_allocator</c>), it bypasses
/// the vtable entirely and emits a direct call to <see cref="AllocCHeap{T}"/> /
/// <see cref="FreeCHeap{T}"/> (which reach <see cref="Libc.malloc"/>/<see cref="Libc.free"/>
/// with no indirection). A runtime-selected allocator (an opaque <c>std.mem.Allocator</c>
/// parameter, or a <see cref="FixedBufferAllocator"/>'s <see cref="FbaAllocator"/> result) pays
/// the indirect <c>delegate*</c> dispatch through <see cref="Allocator.Alloc{T}"/> /
/// <see cref="Allocator.Free{T}"/> instead. Both paths produce the same
/// <c>ErrUnion&lt;Slice&lt;T&gt;&gt;</c>, so they compose with <c>try</c>/<c>catch</c>.
/// </para>
/// <para>
/// The vtable function pointers are MANAGED (<c>delegate*&lt;…&gt;</c>, not
/// <c>unmanaged[Cdecl]</c>): an <see cref="Allocator"/> never crosses a real C ABI (it is a
/// Zig-internal abstraction), and a managed function pointer targets a plain <c>static</c>
/// method with no <c>[UnmanagedCallersOnly]</c> ceremony, which keeps the whole file
/// AOT-clean. The vtable is carried <b>by value</b> inside <see cref="Allocator"/> (rather
/// than a <c>*const VTable</c>) so there is no managed-static address to pin — the fn-ptr
/// targets are themselves address-stable, so the table is rebuilt cheaply at each
/// materialization point.
/// </para>
/// </remarks>
public unsafe struct AllocatorVTable
{
    /// <summary>Raw allocation: <c>(ctx, len, alignment, ret_addr) → ?[*]u8</c>; null on failure.
    /// Mirrors Zig's <c>VTable.alloc</c> exactly (the field name matches, so a user
    /// <c>std.mem.Allocator.VTable{ .alloc = … }</c> literal binds 1:1).</summary>
    public delegate*<void*, ulong, Alignment, ulong, byte*> alloc;

    /// <summary>In-place resize: <c>(ctx, memory: []u8, alignment, new_len, ret_addr) → bool</c>.
    /// dotcc's own <c>realloc</c> emulates via alloc+copy+free; std code reaches this through
    /// <c>a.rawResize</c> (<see cref="ZigAlloc.RawResize"/>) and <c>a.resize</c>.</summary>
    public delegate*<void*, Slice<byte>, Alignment, ulong, ulong, CBool> resize;

    /// <summary>Resize-possibly-moving: <c>(ctx, memory: []u8, alignment, new_len, ret_addr) → ?[*]u8</c>.
    /// Reached through <c>a.rawRemap</c> (<see cref="ZigAlloc.RawRemap"/>, std.Io.Writer.Allocating) and <c>a.remap</c>.</summary>
    public delegate*<void*, Slice<byte>, Alignment, ulong, ulong, byte*> remap;

    /// <summary>Raw free: <c>(ctx, memory: []u8, alignment, ret_addr) → void</c>.</summary>
    public delegate*<void*, Slice<byte>, Alignment, ulong, void> free;
}

/// <summary>
/// Models Zig's <c>std.mem.Alignment</c> (Milestone W) — a power-of-two byte alignment threaded
/// through the allocator vtable. Real zig stores <c>log2(bytes)</c> in an <c>enum(u6)</c>; dotcc
/// carries the byte count directly and exposes <see cref="toByteUnits"/> (identity). The
/// <see cref="FixedBufferAllocator"/> genuinely honors the request (it aligns its bump pointer up);
/// the C heap and arena over-align (≥16-aligned) and dotcc's <see cref="ZigAlloc.AlignOf{T}"/> caps
/// requests at 16, so on those two the exact value is satisfied by construction. <b>Cut:</b>
/// <c>@intFromEnum</c> (the log2) is not modeled — use <c>.toByteUnits()</c>.
/// </summary>
public readonly struct Alignment
{
    private readonly ulong _bytes;

    /// <summary>Construct an alignment of <paramref name="bytes"/> bytes (a power of two).</summary>
    public Alignment(ulong bytes) { _bytes = bytes; }

    /// <summary>Zig's <c>Alignment.toByteUnits()</c> — the alignment in bytes.</summary>
    public ulong toByteUnits() => _bytes;

    /// <summary>Zig's <c>Alignment.fromByteUnits(n)</c> — the alignment of <paramref name="bytes"/> bytes (a
    /// power of two), as std's hash_map spells its buffer alignment (<c>comptime .fromByteUnits(…)</c>).</summary>
    public static Alignment fromByteUnits(ulong bytes) => new(bytes);

    /// <summary><c>a.toByteUnits()</c> called on a curated <c>std.mem.Alignment</c> value (emitted statically).</summary>
    public static ulong ToByteUnits(Alignment a) => a._bytes;

    /// <summary><c>a.forward(address)</c> — <paramref name="address"/> rounded UP to the alignment.</summary>
    public static ulong Forward(Alignment a, ulong address) => (address + a._bytes - 1) & ~(a._bytes - 1);

    /// <summary><c>a.backward(address)</c> — <paramref name="address"/> rounded DOWN to the alignment.</summary>
    public static ulong Backward(Alignment a, ulong address) => address & ~(a._bytes - 1);

    /// <summary><c>a.check(address)</c> — whether <paramref name="address"/> is aligned.</summary>
    public static bool Check(Alignment a, ulong address) => (address & (a._bytes - 1)) == 0;
}

/// <summary>
/// The Zig <c>std.mem.Allocator</c> fat pointer — an opaque context <see cref="Ctx"/> plus a
/// vtable of raw byte-level allocation function pointers. The high-level generic
/// <see cref="Alloc{T}"/> / <see cref="Free{T}"/> compute element sizes and wrap the raw
/// results in a <see cref="Slice{T}"/> / <see cref="ErrUnion{T}"/>, dispatching through the
/// vtable (the indirect path; the devirt path on <see cref="ZigAlloc"/> bypasses this).
/// </summary>
public unsafe struct Allocator
{
    /// <summary>The opaque allocator context (e.g. a <c>FixedBufferAllocator*</c>; null for
    /// the stateless C heap).</summary>
    public void* Ctx;

    /// <summary>The raw allocation function pointers (carried by value — see the file remarks).</summary>
    public AllocatorVTable Vtable;

    /// <summary><c>a.alloc(T, n)</c>: <paramref name="n"/> elements of <typeparamref name="T"/> through the vtable, or the
    /// error code <paramref name="oom"/> (zig's <c>error.OutOfMemory</c>). The rules are <see cref="ZigAllocRules"/>'.</summary>
    public ErrUnion<Slice<T>> Alloc<T>(ulong n, ushort oom) => ZigAllocRules.Alloc<VTableMemory, T>(new(this), n, oom);

    /// <summary><c>a.free(slice)</c>: the memory goes back with its byte length (zig allocators take the size at free
    /// time).</summary>
    public void Free<T>(Slice<T> s) => ZigAllocRules.Free<VTableMemory, T>(new(this), s);

    /// <summary><c>a.free(slice)</c> of a <c>[]const T</c> (std.StaticStringMap.deinit's
    /// <c>allocator.free(self.len_indexes[0..self.len_indexes_len])</c>): zig's <c>free</c> takes any
    /// slice, const or not, as the memory it gives back.</summary>
    public void Free<T>(ConstSlice<T> s) => Free(new Slice<T>(s.Ptr, s.Len));

    /// <summary><c>a.create(T)</c> — allocate one <typeparamref name="T"/> through the vtable
    /// (Milestone U). The address is carried back as an <c>nint</c>: a pointer cannot be the
    /// generic argument of <see cref="ErrUnion{T}"/> (C# takes no pointer as a type
    /// argument), so <c>Error!*T</c> is represented as <c>ErrUnion&lt;nint&gt;</c> and the caller
    /// casts the unwrapped value back to <c>T*</c>. Returns <paramref name="oom"/> on failure.</summary>
    public ErrUnion<nint> Create<T>(ushort oom)
    {
        if (ZigAlloc.SizeOf<T>() == 0) { return ErrUnion<nint>.Ok((nint)ZigAllocRules.NoMemory<T>()); }
        byte* p = Vtable.alloc(Ctx, (ulong)sizeof(T), ZigAlloc.AlignOf<T>(), 0);
        return p == null ? ErrUnion<nint>.Err(oom) : ErrUnion<nint>.Ok((nint)p);
    }

    /// <summary><c>a.destroy(p)</c> — free a single object previously returned by
    /// <see cref="Create{T}"/>, passing <c>sizeof(T)</c> back as the byte length. A <c>T*</c>
    /// is a legal method PARAMETER even though it cannot be a generic type ARGUMENT.</summary>
    public void Destroy<T>(T* p)
    {
        if (ZigAlloc.SizeOf<T>() != 0) { Vtable.free(Ctx, new Slice<byte>((byte*)p, (ulong)sizeof(T)), ZigAlloc.AlignOf<T>(), 0); }
    }

    /// <summary><c>a.realloc(slice, n)</c>: the slice at <paramref name="n"/> elements, which may have moved, or
    /// <paramref name="oom"/>. See <see cref="ZigAllocRules.Realloc"/>.</summary>
    public ErrUnion<Slice<T>> Realloc<T>(Slice<T> old, ulong n, ushort oom, ulong terminator = 0)
        => ZigAllocRules.Realloc<VTableMemory, T>(new(this), old, n, oom, terminator);

    /// <summary><c>a.resize(slice, n)</c>: resize in place, returning whether it succeeded (zig's <c>bool</c>). The answer
    /// is whatever the concrete allocator gives: a <see cref="FixedBufferAllocator"/> applies its last-allocation logic, while
    /// the C heap and the arena never grow or shrink in place, so the caller falls back to a copy.</summary>
    public CBool Resize<T>(Slice<T> s, ulong n, ulong terminator = 0)
        => ZigAllocRules.Resize<VTableMemory, T>(new(this), s, n, terminator);

    /// <summary><c>a.remap(slice, n)</c>: resize, possibly moving. The slice at its new length, or <c>null</c> (zig's
    /// <c>?[]T</c>) when the allocator cannot do it without a copy.</summary>
    public Slice<T>? Remap<T>(Slice<T> s, ulong n, ulong terminator = 0)
        => ZigAllocRules.Remap<VTableMemory, T>(new(this), s, n, terminator);
}

/// <summary>A generated value type standing for a zig array <c>[N]T</c> as a type argument (GH #481), which tells an
/// allocator the alignment it asks for: its element's.</summary>
public interface IZigArrayValue
{
    /// <summary>The alignment of the array's element, in bytes.</summary>
    ulong ZigAlignment { get; }
}

/// <summary>A type argument that stands for a zig type of size zero (GH #416): C# gives an empty struct one byte, where
/// zig gives it none. <see cref="ZigAlloc.SizeOf{T}"/> answers 0 for it.</summary>
public interface IZigZeroSize
{
}

/// <summary>Where an allocator's bytes come from: the four functions of zig's <c>std.mem.Allocator.VTable</c>, without the
/// return address. <see cref="ZigAllocRules"/> is generic over it, so an allocator the lowering has proven is called
/// directly: the JIT compiles one copy per implementation, and none of them is boxed.</summary>
internal interface IZigMemory
{
    /// <summary><paramref name="len"/> bytes, or null when there are none to give.</summary>
    unsafe byte* Alloc(ulong len, Alignment alignment);

    /// <summary>Whether <paramref name="memory"/> now has <paramref name="newLen"/> bytes where it is.</summary>
    CBool Resize(Slice<byte> memory, Alignment alignment, ulong newLen);

    /// <summary><paramref name="memory"/> at <paramref name="newLen"/> bytes, which may have moved, or null.</summary>
    unsafe byte* Remap(Slice<byte> memory, Alignment alignment, ulong newLen);

    /// <summary>Give <paramref name="memory"/> back.</summary>
    void Free(Slice<byte> memory, Alignment alignment);
}

/// <summary>The memory of an allocator known only at run time: its vtable.</summary>
internal readonly struct VTableMemory(Allocator a) : IZigMemory
{
    /// <inheritdoc/>
    public unsafe byte* Alloc(ulong len, Alignment alignment) => a.Vtable.alloc(a.Ctx, len, alignment, 0);

    /// <inheritdoc/>
    public unsafe CBool Resize(Slice<byte> memory, Alignment alignment, ulong newLen) => a.Vtable.resize(a.Ctx, memory, alignment, newLen, 0);

    /// <inheritdoc/>
    public unsafe byte* Remap(Slice<byte> memory, Alignment alignment, ulong newLen) => a.Vtable.remap(a.Ctx, memory, alignment, newLen, 0);

    /// <inheritdoc/>
    public unsafe void Free(Slice<byte> memory, Alignment alignment) => a.Vtable.free(a.Ctx, memory, alignment, 0);
}

/// <summary>What zig's <c>std.mem.Allocator</c> does between a typed call and the allocator's own functions, written once
/// for every allocator (GH #380). An allocator never sees a request for no bytes, nor gets an empty slice back: an empty
/// allocation is a pointer that owns nothing, and freeing one does nothing. The same holds for a type of size zero
/// (GH #416), whose slice of any length is empty in bytes; only <c>resize</c> still asks the allocator, with 0 bytes.
/// <para><c>terminator</c> is the number of elements a slice owns past its length, 1 for a <c>[:s]T</c>. zig tests a slice's
/// length without it and hands the allocator the memory with it (<c>mem.absorbSentinel</c>).</para></summary>
internal static unsafe class ZigAllocRules
{
    /// <summary><c>a.alloc(T, n)</c>. A byte count past 64 bits is <c>error.OutOfMemory</c>.</summary>
    internal static ErrUnion<Slice<T>> Alloc<TMemory, T>(TMemory memory, ulong n, ushort oom) where TMemory : struct, IZigMemory
    {
        if (!TryByteCount<T>(n, out var bytes)) { return ErrUnion<Slice<T>>.Err(oom); }
        T* p = bytes == 0 ? NoMemory<T>() : (T*)memory.Alloc(bytes, ZigAlloc.AlignOf<T>());
        return p == null ? ErrUnion<Slice<T>>.Err(oom) : ErrUnion<Slice<T>>.Ok(new Slice<T>(p, n));
    }

    /// <summary><c>a.free(slice)</c>, the slice already holding its terminator.</summary>
    internal static void Free<TMemory, T>(TMemory memory, Slice<T> s) where TMemory : struct, IZigMemory
    {
        if (s.Len != 0 && ZigAlloc.SizeOf<T>() != 0) { memory.Free(Bytes(s, 0), ZigAlloc.AlignOf<T>()); }
    }

    /// <summary><c>a.resize(slice, n)</c>. A resize to nothing frees the slice; an empty slice has no memory to grow.</summary>
    internal static CBool Resize<TMemory, T>(TMemory memory, Slice<T> s, ulong n, ulong terminator) where TMemory : struct, IZigMemory
    {
        if (n == 0) { Free(memory, new Slice<T>(s.Ptr, s.Len + terminator)); return true; }
        if (s.Len == 0 || !TryByteCount<T>(n, out var bytes)) { return false; }
        return memory.Resize(Bytes(s, terminator), ZigAlloc.AlignOf<T>(), bytes);
    }

    /// <summary><c>a.remap(slice, n)</c>, with the same two rules as <see cref="Resize"/>.</summary>
    internal static Slice<T>? Remap<TMemory, T>(TMemory memory, Slice<T> s, ulong n, ulong terminator) where TMemory : struct, IZigMemory
    {
        if (n == 0) { Free(memory, new Slice<T>(s.Ptr, s.Len + terminator)); return new Slice<T>(s.Ptr, 0); }
        if (s.Len == 0 || !TryByteCount<T>(n, out var bytes)) { return null; }
        if (ZigAlloc.SizeOf<T>() == 0) { return new Slice<T>(s.Ptr, n); }
        var p = (T*)memory.Remap(Bytes(s, terminator), ZigAlloc.AlignOf<T>(), bytes);
        return p == null ? null : new Slice<T>(p, n);
    }

    /// <summary><c>a.realloc(slice, n)</c>: a remap when the allocator can, else a new block, a copy and a free of the old one.
    /// The old slice is still the caller's when the result is <paramref name="oom"/>.</summary>
    internal static ErrUnion<Slice<T>> Realloc<TMemory, T>(TMemory memory, Slice<T> old, ulong n, ushort oom, ulong terminator)
        where TMemory : struct, IZigMemory
    {
        if (old.Len == 0) { return Alloc<TMemory, T>(memory, n, oom); }
        if (n == 0)
        {
            Free(memory, new Slice<T>(old.Ptr, old.Len + terminator));
            return ErrUnion<Slice<T>>.Ok(new Slice<T>(NoMemory<T>(), 0));
        }
        if (!TryByteCount<T>(n, out var bytes)) { return ErrUnion<Slice<T>>.Err(oom); }
        var held = Bytes(old, terminator);
        byte* p = memory.Remap(held, ZigAlloc.AlignOf<T>(), bytes);
        if (p == null)
        {
            p = memory.Alloc(bytes, ZigAlloc.AlignOf<T>());
            if (p == null) { return ErrUnion<Slice<T>>.Err(oom); }
            System.Buffer.MemoryCopy(held.Ptr, p, bytes, System.Math.Min(bytes, held.Len));
            memory.Free(held, ZigAlloc.AlignOf<T>());
        }
        return ErrUnion<Slice<T>>.Ok(new Slice<T>((T*)p, n));
    }

    /// <summary>The bytes of a slice and of the <paramref name="terminator"/> elements it owns past its length.</summary>
    private static Slice<byte> Bytes<T>(Slice<T> s, ulong terminator) => new((byte*)s.Ptr, (s.Len + terminator) * ZigAlloc.SizeOf<T>());

    /// <summary>The size of <paramref name="n"/> elements, or false when it does not fit 64 bits.</summary>
    private static bool TryByteCount<T>(ulong n, out ulong bytes)
    {
        var size = ZigAlloc.SizeOf<T>();
        bytes = unchecked(n * size);
        return size == 0 || n <= ulong.MaxValue / size;
    }

    /// <summary>The pointer of an empty allocation: the highest aligned address, as zig gives it. It is not null, which is an
    /// optional pointer's none, and nothing is read through it.</summary>
    internal static T* NoMemory<T>() => (T*)(ulong.MaxValue & ~(ZigAlloc.AlignOf<T>().toByteUnits() - 1));
}

/// <summary>
/// A bump allocator over a caller-supplied fixed byte buffer — Zig's
/// <c>std.heap.FixedBufferAllocator</c>. The second concrete allocator, so the
/// <see cref="Allocator"/> vtable has something other than the C heap to dispatch to. No heap,
/// fully deterministic: allocation past the buffer end returns null (→ <c>error.OutOfMemory</c>),
/// which makes overflow an observable, repeatable test.
/// </summary>
public unsafe struct FixedBufferAllocator
{
    /// <summary>The backing buffer.</summary>
    public byte* Buffer;

    /// <summary>The buffer's capacity in bytes.</summary>
    public ulong Capacity;

    /// <summary>The bump cursor — bytes handed out so far.</summary>
    public ulong EndIndex;

    /// <summary><c>FixedBufferAllocator.init(buf)</c> — wrap a buffer of
    /// <paramref name="cap"/> bytes at <paramref name="buf"/>.</summary>
    public static FixedBufferAllocator Init(byte* buf, ulong cap)
        => new() { Buffer = buf, Capacity = cap, EndIndex = 0 };
}

/// <summary>The header of one <see cref="ArenaAllocator"/> chunk — a singly-linked node prefixing a
/// run of <see cref="Cap"/> bump-allocatable bytes. The usable space starts a fixed,
/// 16-byte-aligned distance after the header (<c>ZigAlloc.ArenaHeaderBytes</c>), so every handed-out
/// pointer is at least 16-aligned. Public so it can be the type of <see cref="ArenaAllocator"/>'s
/// public <c>Current</c> field (a self-pointer chain has no encapsulation to protect here).</summary>
public unsafe struct ArenaChunk
{
    /// <summary>The previously-allocated chunk (freed before this one at deinit), or null.</summary>
    public ArenaChunk* Prev;

    /// <summary>The usable capacity in bytes (after the aligned header).</summary>
    public nuint Cap;

    /// <summary>Bytes handed out of this chunk so far.</summary>
    public nuint Used;
}

/// <summary>
/// A growing arena over a backing <see cref="Allocator"/> — Zig's <c>std.heap.ArenaAllocator</c>.
/// The third concrete allocator: it bump-allocates within malloc'd chunks (grown on demand from
/// <see cref="Backing"/>) and reclaims EVERYTHING at once in <see cref="Deinit"/> — the headline
/// pairing with <c>defer arena.deinit()</c>. Per-allocation <c>free</c> is a no-op (an arena only
/// frees wholesale). AOT-clean: a raw <see cref="ArenaChunk"/>* chain, no managed collections.
/// </summary>
public unsafe struct ArenaAllocator
{
    /// <summary>The backing allocator the chunks are drawn from (and returned to at deinit).</summary>
    public Allocator Backing;

    /// <summary>The current (newest) chunk — null until the first allocation.</summary>
    public ArenaChunk* Current;

    /// <summary><c>std.heap.ArenaAllocator.init(backing)</c> — wrap a backing allocator. No chunk is
    /// allocated until the first <c>alloc</c>.</summary>
    public static ArenaAllocator Init(Allocator backing)
        => new() { Backing = backing, Current = null };

    /// <summary><c>arena.deinit()</c> — free every chunk back to <see cref="Backing"/> (newest
    /// first) and reset. Idempotent: a second call sees an empty chain.</summary>
    public void Deinit()
    {
        ArenaChunk* ch = Current;
        while (ch != null)
        {
            ArenaChunk* prev = ch->Prev;
            Backing.Vtable.free(Backing.Ctx,
                new Slice<byte>((byte*)ch, (ulong)((nuint)ZigAlloc.ArenaHeaderBytes + ch->Cap)), new Alignment(16), 0);
            ch = prev;
        }
        Current = null;
    }
}

/// <summary>
/// Static entry points for the Zig allocator runtime: the C-heap raw functions (which back the
/// devirtualized default), the <see cref="FixedBufferAllocator"/> raw functions, and the
/// factory helpers the lowering emits (<see cref="CHeap"/>, <see cref="FbaAllocator"/>, and the
/// devirt'd <see cref="AllocCHeap{T}"/> / <see cref="FreeCHeap{T}"/>).
/// </summary>
public static unsafe class ZigAlloc
{
    /// <summary>The byte alignment dotcc requests for an element type <typeparamref name="T"/> — the
    /// largest power of two ≤ <c>min(sizeof(T), 16)</c>. The single source of truth: both the vtable
    /// path (<see cref="Allocator"/>) and the devirtualized allocator sites feed it, so a given
    /// source allocation requests the same alignment either way. .NET has no <c>alignof</c>, so this
    /// size-derived value is an approximation — exact alignment is not modeled (documented in
    /// <see cref="Alignment"/>). It caps at 16, which is why the C heap (≥16-aligned) and the arena
    /// (16-aligned data start) satisfy every request dotcc can generate.</summary>
    internal static Alignment AlignOf<T>()
    {
        // An array element asks for its ELEMENT's alignment, as zig does (`[4]u8` is 1), not its own size's (GH #481).
        if (default(T) is IZigArrayValue array) { return new Alignment(array.ZigAlignment); }
        ulong s = (ulong)sizeof(T);
        ulong a = 1;
        while ((a << 1) <= s && (a << 1) <= 16) { a <<= 1; }
        return new Alignment(a);
    }

    /// <summary>The bytes one element <typeparamref name="T"/> takes: 0 for a stand-in of a type of size zero
    /// (<see cref="IZigZeroSize"/>, GH #416), else C#'s size.</summary>
    internal static ulong SizeOf<T>() => default(T) is IZigZeroSize ? 0UL : (ulong)sizeof(T);

    // ---- C heap (the statically-known default) ---------------------------

    /// <summary>Raw C-heap allocation — the vtable's <c>alloc</c> for a materialized default
    /// allocator. <see cref="Libc.malloc"/> takes an <c>int</c>, so a request wider than
    /// <see cref="int.MaxValue"/> is treated as a failure (null).</summary>
    private static byte* CHeapAlloc(void* ctx, ulong len, Alignment alignment, ulong retAddr)
        => len > int.MaxValue ? null : (byte*)Libc.malloc((int)len);

    /// <summary>Raw C-heap resize — always <c>false</c> (malloc can't grow/shrink in place; the
    /// caller falls back to a copying realloc). Part of the 4-fn vtable shape; see
    /// <see cref="AllocatorVTable.resize"/>.</summary>
    private static CBool CHeapResize(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr) => false;

    /// <summary>Raw C-heap remap — always <c>null</c> (no in-place move; the caller copies).</summary>
    private static byte* CHeapRemap(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr) => null;

    /// <summary>Raw C-heap free — the vtable's <c>free</c>. <see cref="Libc.free"/> ignores the
    /// size + alignment, so the <c>[]u8</c> / <c>Alignment</c> are dropped.</summary>
    private static void CHeapFree(void* ctx, Slice<byte> memory, Alignment alignment, ulong retAddr) => Libc.free(memory.Ptr);

    /// <summary>Materialize the C-heap default as a runtime <see cref="Allocator"/> value —
    /// used when the statically-known default is passed to an opaque
    /// <c>std.mem.Allocator</c> sink (a parameter / return), where it must become a real
    /// fat-pointer value. Its vtable still reaches <see cref="Libc.malloc"/>/<see cref="Libc.free"/>.</summary>
    public static Allocator CHeap()
        => new() { Ctx = null, Vtable = new AllocatorVTable { alloc = &CHeapAlloc, resize = &CHeapResize, remap = &CHeapRemap, free = &CHeapFree } };

    /// <summary>The C heap's memory, called without a vtable wherever the lowering proves the allocator is the C-heap
    /// default. Unlike the vtable's <c>remap</c> this one moves the block, through <see cref="Libc.realloc"/>: only
    /// <c>realloc</c> reaches it, since the lowering refuses <c>remap</c> on this allocator.</summary>
    private readonly struct CHeapMemory : IZigMemory
    {
        /// <inheritdoc/>
        public unsafe byte* Alloc(ulong len, Alignment alignment) => CHeapAlloc(null, len, alignment, 0);

        /// <inheritdoc/>
        public CBool Resize(Slice<byte> memory, Alignment alignment, ulong newLen) => false;

        /// <inheritdoc/>
        public unsafe byte* Remap(Slice<byte> memory, Alignment alignment, ulong newLen)
            => newLen > int.MaxValue ? null : (byte*)Libc.realloc(memory.Ptr, (int)newLen);

        /// <inheritdoc/>
        public unsafe void Free(Slice<byte> memory, Alignment alignment) => Libc.free(memory.Ptr);
    }

    /// <summary>The <b>devirtualized</b> <c>page_allocator.alloc(T, n)</c>: no vtable load.</summary>
    public static ErrUnion<Slice<T>> AllocCHeap<T>(ulong n, ushort oom) => ZigAllocRules.Alloc<CHeapMemory, T>(default, n, oom);

    /// <summary>The <b>devirtualized</b> <c>page_allocator.free(slice)</c>.</summary>
    public static void FreeCHeap<T>(Slice<T> s) => ZigAllocRules.Free<CHeapMemory, T>(default, s);

    /// <summary><c>a.rawAlloc(len, alignment, ret_addr)</c>: the vtable's byte-level alloc, null on failure
    /// (std.Io.Writer.Allocating grows its buffer this way).</summary>
    public static byte* RawAlloc(Allocator a, ulong len, Alignment alignment, ulong retAddr)
        => a.Vtable.alloc(a.Ctx, len, alignment, retAddr);

    /// <summary><c>a.rawResize(memory, alignment, new_len, ret_addr)</c>: whether the block resized in place.</summary>
    public static CBool RawResize(Allocator a, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr)
        => a.Vtable.resize(a.Ctx, memory, alignment, newLen, retAddr);

    /// <summary><c>a.rawRemap(memory, alignment, new_len, ret_addr)</c>: the possibly-moved block, null when it could not.</summary>
    public static byte* RawRemap(Allocator a, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr)
        => a.Vtable.remap(a.Ctx, memory, alignment, newLen, retAddr);

    /// <summary><c>a.rawFree(memory, alignment, ret_addr)</c>: the vtable's byte-level free.</summary>
    public static void RawFree(Allocator a, Slice<byte> memory, Alignment alignment, ulong retAddr)
        => a.Vtable.free(a.Ctx, memory, alignment, retAddr);

    /// <summary><c>allocator.dupe(T, m)</c>: allocate <c>m.len</c> elements through <paramref name="a"/> and copy
    /// <paramref name="src"/> into them. Returns the copy, or the error code <paramref name="oom"/> when the
    /// allocation fails.</summary>
    public static ErrUnion<Slice<T>> Dupe<T>(Allocator a, ConstSlice<T> src, ushort oom)
    {
        var fresh = a.Alloc<T>(src.Len, oom);
        if (!fresh.IsErr && src.Len > 0)
        {
            ulong bytes = src.Len * SizeOf<T>();
            Buffer.MemoryCopy(src.Ptr, fresh.Value.Ptr, bytes, bytes);
        }
        return fresh;
    }

    /// <summary>The memory a <c>[:s]T</c> owns, as an allocator is given it back: its elements and the sentinel past them
    /// (real std's <c>mem.absorbSentinel</c>).</summary>
    public static Slice<T> AbsorbSentinel<T>(Slice<T> s) => new(s.Ptr, s.Len + 1);

    /// <summary><inheritdoc cref="AbsorbSentinel{T}(Slice{T})"/></summary>
    public static ConstSlice<T> AbsorbSentinel<T>(ConstSlice<T> s) => new(s.Ptr, s.Len + 1);

    /// <summary><inheritdoc cref="AbsorbSentinel{T}(Slice{T})"/> This one takes a slice of pointers.</summary>
    public static PtrSlice<T> AbsorbSentinel<T>(PtrSlice<T> s) => new(s.Ptr, s.Len + 1);

    /// <summary><inheritdoc cref="AbsorbSentinel{T}(PtrSlice{T})"/></summary>
    public static ConstPtrSlice<T> AbsorbSentinel<T>(ConstPtrSlice<T> s) => new(s.Ptr, s.Len + 1);

    /// <summary><c>a.dupeSentinel(T, m, s)</c> → <c>Error![:s]T</c>: a copy of <paramref name="src"/> with
    /// <paramref name="sentinel"/> stored one past its end, so the allocation holds <c>len + 1</c> elements and the
    /// returned slice the <c>len</c> before the sentinel (zig's <c>[:s]T</c> layout).</summary>
    public static ErrUnion<Slice<T>> DupeSentinel<T>(Allocator a, ConstSlice<T> src, T sentinel, ushort oom)
    {
        var fresh = a.Alloc<T>(src.Len + 1, oom);
        if (fresh.IsErr) { return fresh; }
        if (src.Len > 0)
        {
            ulong bytes = src.Len * SizeOf<T>();
            Buffer.MemoryCopy(src.Ptr, fresh.Value.Ptr, bytes, bytes);
        }
        if (SizeOf<T>() != 0) { fresh.Value.Ptr[src.Len] = sentinel; }
        return ErrUnion<Slice<T>>.Ok(new Slice<T>(fresh.Value.Ptr, src.Len));
    }

    /// <summary><c>a.allocSentinel(T, n, s)</c> → <c>Error![:s]T</c>: <c>n + 1</c> elements with
    /// <paramref name="sentinel"/> at index <paramref name="n"/>, returned as the <c>n</c>-long slice before it.</summary>
    public static ErrUnion<Slice<T>> AllocSentinel<T>(Allocator a, ulong n, T sentinel, ushort oom)
    {
        var fresh = a.Alloc<T>(n + 1, oom);
        if (fresh.IsErr) { return fresh; }
        if (SizeOf<T>() != 0) { fresh.Value.Ptr[n] = sentinel; }
        return ErrUnion<Slice<T>>.Ok(new Slice<T>(fresh.Value.Ptr, n));
    }

    /// <summary>The <b>devirtualized</b> <c>page_allocator.create(T)</c> — a direct
    /// <see cref="Libc.malloc"/> of <c>sizeof(T)</c> bytes, no vtable. The address is carried as a
    /// <c>nint</c> (see <see cref="Allocator.Create{T}"/> for why).</summary>
    public static ErrUnion<nint> CreateCHeap<T>(ushort oom)
    {
        if (SizeOf<T>() == 0) { return ErrUnion<nint>.Ok((nint)ZigAllocRules.NoMemory<T>()); }
        byte* p = (byte*)Libc.malloc(sizeof(T));
        return p == null ? ErrUnion<nint>.Err(oom) : ErrUnion<nint>.Ok((nint)p);
    }

    /// <summary>The <b>devirtualized</b> <c>page_allocator.destroy(p)</c> — a direct
    /// <see cref="Libc.free"/>.</summary>
    public static void DestroyCHeap<T>(T* p)
    {
        if (SizeOf<T>() != 0) { Libc.free(p); }
    }

    // ---- FixedBufferAllocator (the second allocator) ---------------------

    /// <summary>Raw FBA allocation — align the next pointer up to the requested
    /// <paramref name="alignment"/> (exactly as real zig's <c>alignPointerOffset</c> does: the pad
    /// is charged to the bump cursor), then bump <see cref="FixedBufferAllocator.EndIndex"/>. Returns
    /// null when the aligned request would overflow the buffer (Zig's <c>error.OutOfMemory</c>).</summary>
    private static byte* FbaAlloc(void* ctx, ulong len, Alignment alignment, ulong retAddr)
    {
        var self = (FixedBufferAllocator*)ctx;
        ulong a = alignment.toByteUnits();
        if (a < 1) { a = 1; }
        // Offset needed to align (buffer base + cursor) up to `a`; real zig aligns the POINTER, not
        // just the index, so the buffer's own base address participates.
        nuint cur = (nuint)(self->Buffer + self->EndIndex);
        ulong pad = (ulong)((((cur + (nuint)a - 1) & ~((nuint)a - 1))) - cur);
        ulong adjusted = self->EndIndex + pad;
        ulong end = adjusted + len;
        if (end > self->Capacity) { return null; }
        byte* p = self->Buffer + adjusted;
        self->EndIndex = end;
        return p;
    }

    /// <summary>Raw FBA resize — change a block's length IN PLACE (no move), returning whether it
    /// succeeded, exactly as real zig's <c>FixedBufferAllocator.resize</c>. The LAST allocation can
    /// grow (if the buffer has room) or shrink (rewinding the cursor); any earlier block can only
    /// shrink in place (a grow would collide with the block above it) — a grow of a non-last block
    /// fails, a shrink is a no-op success. Deterministic (no page rounding), which is why resize is
    /// wired for a provable FBA but stays deferred for the C heap / opaque allocators.</summary>
    private static CBool FbaResize(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr)
    {
        var self = (FixedBufferAllocator*)ctx;
        bool isLast = (byte*)memory.Ptr + memory.Len == self->Buffer + self->EndIndex;
        if (!isLast)
        {
            return newLen <= memory.Len;   // a non-last block: shrink is a no-op success, grow fails
        }
        if (newLen <= memory.Len)
        {
            self->EndIndex -= memory.Len - newLen;   // shrink the last block: rewind the cursor
            return true;
        }
        ulong add = newLen - memory.Len;
        if (self->EndIndex + add > self->Capacity) { return false; }   // grow the last block if room
        self->EndIndex += add;
        return true;
    }

    /// <summary>Raw FBA remap — resize-possibly-moving; returns the (unchanged) pointer on success or
    /// null. An FBA never moves a block, so remap IS resize: real zig's
    /// <c>return if (resize(…)) memory.ptr else null;</c>.</summary>
    private static byte* FbaRemap(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr)
        => FbaResize(ctx, memory, alignment, newLen, retAddr) != 0 ? (byte*)memory.Ptr : null;

    /// <summary>Raw FBA free — reclaim the space iff this is the LAST allocation (real zig's
    /// <c>isLastAllocation</c> trick: the freed region ends exactly at the bump cursor, so the cursor
    /// rewinds by its length). Freeing any earlier region is a no-op — a bump allocator can only pop
    /// the top. The alignment pad ahead of the region is intentionally not reclaimed (matches zig).</summary>
    private static void FbaFree(void* ctx, Slice<byte> memory, Alignment alignment, ulong retAddr)
    {
        var self = (FixedBufferAllocator*)ctx;
        if ((byte*)memory.Ptr + memory.Len == self->Buffer + self->EndIndex)
        {
            self->EndIndex -= memory.Len;
        }
    }

    /// <summary><c>fba.allocator()</c> — produce an <see cref="Allocator"/> fat pointer whose
    /// context is the FBA and whose vtable bumps it. The caller passes <c>&amp;fba</c>, so the
    /// returned allocator is valid only while that <see cref="FixedBufferAllocator"/> local is
    /// alive (the same stack-lifetime rule as Zig).</summary>
    public static Allocator FbaAllocator(FixedBufferAllocator* self)
        => new() { Ctx = self, Vtable = new AllocatorVTable { alloc = &FbaAlloc, resize = &FbaResize, remap = &FbaRemap, free = &FbaFree } };

    /// <summary>A <see cref="FixedBufferAllocator"/>'s memory, called without a vtable wherever the lowering proves
    /// <c>a</c> is a particular <c>fba.allocator()</c>.</summary>
    private readonly unsafe struct FbaMemory(FixedBufferAllocator* self) : IZigMemory
    {
        /// <inheritdoc/>
        public byte* Alloc(ulong len, Alignment alignment) => FbaAlloc(self, len, alignment, 0);

        /// <inheritdoc/>
        public CBool Resize(Slice<byte> memory, Alignment alignment, ulong newLen) => FbaResize(self, memory, alignment, newLen, 0);

        /// <inheritdoc/>
        public byte* Remap(Slice<byte> memory, Alignment alignment, ulong newLen) => FbaRemap(self, memory, alignment, newLen, 0);

        /// <inheritdoc/>
        public void Free(Slice<byte> memory, Alignment alignment) => FbaFree(self, memory, alignment, 0);
    }

    /// <summary>The <b>FBA-site-devirtualized</b> <c>a.alloc(T, n)</c>: a direct bump, no vtable load.</summary>
    public static ErrUnion<Slice<T>> AllocFba<T>(FixedBufferAllocator* self, ulong n, ushort oom)
        => ZigAllocRules.Alloc<FbaMemory, T>(new(self), n, oom);

    /// <summary>The FBA-site-devirtualized <c>a.free(slice)</c> (see <see cref="FbaFree"/>).</summary>
    public static void FreeFba<T>(FixedBufferAllocator* self, Slice<T> s) => ZigAllocRules.Free<FbaMemory, T>(new(self), s);

    /// <summary>The FBA-site-devirtualized <c>a.create(T)</c> (Milestone U) — a direct FBA bump of
    /// <c>sizeof(T)</c> bytes; the address rides as an <c>nint</c> (see <see cref="Allocator.Create{T}"/>).</summary>
    public static ErrUnion<nint> CreateFba<T>(FixedBufferAllocator* self, ushort oom)
    {
        if (SizeOf<T>() == 0) { return ErrUnion<nint>.Ok((nint)ZigAllocRules.NoMemory<T>()); }
        byte* p = FbaAlloc(self, (ulong)sizeof(T), AlignOf<T>(), 0);
        return p == null ? ErrUnion<nint>.Err(oom) : ErrUnion<nint>.Ok((nint)p);
    }

    /// <summary>The FBA-site-devirtualized <c>a.destroy(p)</c> — reclaims the object iff it is the
    /// last allocation (see <see cref="FbaFree"/>).</summary>
    public static void DestroyFba<T>(FixedBufferAllocator* self, T* p)
    {
        if (SizeOf<T>() != 0) { FbaFree(self, new Slice<byte>((byte*)p, (ulong)sizeof(T)), AlignOf<T>(), 0); }
    }

    // ---- realloc / resize / remap, devirtualized ---------------------------

    /// <summary>The devirtualized C-heap <c>a.realloc(slice, n)</c>, through <see cref="Libc.realloc"/>.</summary>
    public static ErrUnion<Slice<T>> ReallocCHeap<T>(Slice<T> old, ulong n, ushort oom, ulong terminator = 0)
        => ZigAllocRules.Realloc<CHeapMemory, T>(default, old, n, oom, terminator);

    /// <summary>The FBA-site-devirtualized <c>a.realloc(slice, n)</c>: in place when the slice is the last allocation and the
    /// buffer has room, else a fresh block and a copy.</summary>
    public static ErrUnion<Slice<T>> ReallocFba<T>(FixedBufferAllocator* self, Slice<T> old, ulong n, ushort oom, ulong terminator = 0)
        => ZigAllocRules.Realloc<FbaMemory, T>(new(self), old, n, oom, terminator);

    /// <summary>The FBA-site-devirtualized <c>a.resize(slice, n)</c> (see <see cref="FbaResize"/>).</summary>
    public static CBool ResizeFba<T>(FixedBufferAllocator* self, Slice<T> s, ulong n, ulong terminator = 0)
        => ZigAllocRules.Resize<FbaMemory, T>(new(self), s, n, terminator);

    /// <summary>The FBA-site-devirtualized <c>a.remap(slice, n)</c> (see <see cref="FbaRemap"/>).</summary>
    public static Slice<T>? RemapFba<T>(FixedBufferAllocator* self, Slice<T> s, ulong n, ulong terminator = 0)
        => ZigAllocRules.Remap<FbaMemory, T>(new(self), s, n, terminator);

    // ---- ArenaAllocator (the third allocator, Milestone U) ---------------

    /// <summary>The 16-byte-aligned distance from a chunk's start to its usable space.
    /// <see cref="ArenaChunk"/> is 24 bytes on 64-bit; rounding to 32 keeps the data start
    /// 16-aligned (malloc returns ≥16-aligned), so every handed-out pointer is 16-aligned.</summary>
    internal const int ArenaHeaderBytes = 32;

    /// <summary>Raw arena allocation — bump within the current chunk, growing when the request doesn't fit the way zig's
    /// ArenaAllocator does: first the current chunk IN PLACE through the backing allocator's resize (a FixedBufferAllocator
    /// grows its last allocation), else a new chunk sized from what is needed, <c>alignForward(big + big / 2, 2)</c> with
    /// <c>big = previous chunk + header + request + 16</c>. A fixed 4 KiB first chunk had failed with OutOfMemory over a
    /// 1 KiB buffer zig's arena fits in. Requests are 16-byte-aligned so mixed-type allocations stay aligned. Returns null
    /// only when the backing allocator is exhausted.</summary>
    private static byte* ArenaAlloc(void* ctx, ulong len, Alignment alignment, ulong retAddr)
    {
        var self = (ArenaAllocator*)ctx;
        nuint need = ((nuint)len + 15) & ~(nuint)15;   // round up to a 16-byte multiple
        if (self->Current is var current && current != null && current->Used + need > current->Cap)
        {
            nuint grown = current->Used + need;
            var held = new Slice<byte>((byte*)current, (ulong)((nuint)ArenaHeaderBytes + current->Cap));
            if ((int)self->Backing.Vtable.resize(self->Backing.Ctx, held, alignment, (ulong)((nuint)ArenaHeaderBytes + grown), 0) != 0)
            {
                current->Cap = grown;
            }
        }
        if (self->Current == null || self->Current->Used + need > self->Current->Cap)
        {
            nuint previous = self->Current == null ? 0 : (nuint)ArenaHeaderBytes + self->Current->Cap;
            nuint big = previous + (nuint)ArenaHeaderBytes + need + 16;
            nuint total = (big + big / 2 + 1) & ~(nuint)1;
            byte* raw = self->Backing.Vtable.alloc(self->Backing.Ctx, (ulong)total, alignment, 0);
            if (raw == null) { return null; }
            var ch = (ArenaChunk*)raw;
            ch->Prev = self->Current;
            ch->Cap = total - (nuint)ArenaHeaderBytes;
            ch->Used = 0;
            self->Current = ch;
        }
        byte* p = (byte*)self->Current + ArenaHeaderBytes + self->Current->Used;
        self->Current->Used += need;
        return p;
    }

    /// <summary>Raw arena resize/remap — never succeeds in place (false / null); part of the 4-fn
    /// vtable shape (see <see cref="AllocatorVTable.resize"/>).</summary>
    private static CBool ArenaResize(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr) => false;
    private static byte* ArenaRemap(void* ctx, Slice<byte> memory, Alignment alignment, ulong newLen, ulong retAddr) => null;

    /// <summary>Raw arena free — a no-op (an arena reclaims wholesale in <see cref="ArenaAllocator.Deinit"/>).</summary>
    private static void ArenaFree(void* ctx, Slice<byte> memory, Alignment alignment, ulong retAddr) { }

    /// <summary><c>arena.allocator()</c> — produce an <see cref="Allocator"/> fat pointer whose
    /// context is the arena and whose vtable bump-allocates it. Valid only while the
    /// <see cref="ArenaAllocator"/> local is alive (the same stack-lifetime rule as Zig).</summary>
    public static Allocator ArenaToAllocator(ArenaAllocator* self)
        => new() { Ctx = self, Vtable = new AllocatorVTable { alloc = &ArenaAlloc, resize = &ArenaResize, remap = &ArenaRemap, free = &ArenaFree } };

    /// <summary><c>arena.deinit()</c> — free the whole chunk chain. A static wrapper over
    /// <see cref="ArenaAllocator.Deinit"/> (called by-ref on the local, like <see cref="ArenaToAllocator"/>).</summary>
    public static void ArenaDeinit(ArenaAllocator* self) => self->Deinit();

    // ---- array-by-value return (the Milestone K cut, made sound) ---------

    /// <summary>Copy an <paramref name="n"/>-element array at <paramref name="src"/> into a fresh
    /// heap-owned buffer and return the pointer — the sound lowering of a Zig <c>[N]T</c> by-value
    /// return. The callee's array local is a <c>stackalloc</c> that dies with its frame, but Zig
    /// arrays are VALUE types, so the caller must receive a copy that outlives the call (returning
    /// the stackalloc pointer directly would be a dangling pointer). V1: the buffer is NOT freed
    /// (leaked — sound values, unfreed); a caller-allocated result pointer (sret) would avoid the
    /// leak but rewrites the call ABI. BCL names are fully qualified because the runtime-splice
    /// strips <c>using</c> directives when this file is embedded into an emitted program.</summary>
    public static T* CopyArrayResult<T>(T* src, int n)
    {
        nuint bytes = (nuint)n * (nuint)sizeof(T);
        var dst = (T*)System.Runtime.InteropServices.NativeMemory.Alloc(bytes);
        System.Buffer.MemoryCopy(src, dst, (long)bytes, (long)bytes);
        return dst;
    }
}

#pragma warning restore CS8500
