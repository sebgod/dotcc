#nullable enable

using DotCC.Libc;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

/// <summary>
/// Direct unit tests for the runtime slice value types <see cref="Slice{T}"/> /
/// <see cref="ConstSlice{T}"/> (Milestone E) — the blittable <c>{ ptr, len }</c> fat
/// pointer the Zig front-end lowers <c>[]T</c> / <c>[]const T</c> onto. Exercises the
/// pointer/length surface, the element accessor (lvalue), <c>Sub</c>, the
/// <see cref="System.Span{T}"/> bridge, and the <c>[]T</c> → <c>[]const T</c> conversion.
/// Pure (stack-only, no process-global state) → its own collection.
/// </summary>
[Collection("SliceRuntime")]
public sealed class SliceRuntimeTests
{
    [Fact]
    public unsafe void Len_and_ptr_expose_the_backing()
    {
        int* buf = stackalloc int[3];
        buf[0] = 10; buf[1] = 20; buf[2] = 30;

        var s = new Slice<int>(buf, 3);

        s.Len.ShouldBe((ulong)3);
        (s.Ptr == buf).ShouldBeTrue();
        s[0].ShouldBe(10);
        s[2].ShouldBe(30);
    }

    [Fact]
    public unsafe void Indexer_is_an_lvalue()
    {
        int* buf = stackalloc int[2];
        var s = new Slice<int>(buf, 2);

        s[0] = 42;
        s[1] = s[0] + 1;

        buf[0].ShouldBe(42);
        buf[1].ShouldBe(43);
    }

    [Fact]
    public unsafe void Sub_narrows_to_a_window()
    {
        int* buf = stackalloc int[5];
        for (var i = 0; i < 5; i++) { buf[i] = i; }
        var s = new Slice<int>(buf, 5);

        var mid = s.Sub(1, 4); // [1,4)

        mid.Len.ShouldBe((ulong)3);
        mid[0].ShouldBe(1);
        mid[2].ShouldBe(3);
    }

    [Fact]
    public unsafe void AsSpan_bridges_to_a_BCL_span()
    {
        int* buf = stackalloc int[3];
        buf[0] = 7; buf[1] = 8; buf[2] = 9;
        var s = new Slice<int>(buf, 3);

        var span = s.AsSpan();

        span.Length.ShouldBe(3);
        span[1].ShouldBe(8);
    }

    [Fact]
    public unsafe void Mutable_slice_converts_to_const_slice()
    {
        int* buf = stackalloc int[2];
        buf[0] = 100; buf[1] = 200;
        var s = new Slice<int>(buf, 2);

        ConstSlice<int> cs = s; // implicit []T -> []const T

        cs.Len.ShouldBe((ulong)2);
        (cs.Ptr == buf).ShouldBeTrue();
        cs[1].ShouldBe(200);
    }

    [Fact]
    public unsafe void Optional_payload_points_into_the_optional_in_place()
    {
        // zig's `if (opt) |*v|` (task #94): a write through the pointer changes the optional, and a write to the
        // optional is seen through the pointer.
        int? opt = 5;
        int* v = ZigMem.OptionalPayload(&opt);
        *v += 3;
        opt.ShouldBe(8);
        opt = 40;
        (*v).ShouldBe(40);
    }

    [Fact]
    public unsafe void A_slice_of_optionals_indexes_narrows_and_converts_to_const()
    {
        // zig `[]?i32` (GH #130): C#'s `unmanaged` constraint rejects `Slice<int?>` (CS8377) though `int?*` is legal,
        // so the slice types do without it.
        int?* buf = stackalloc int?[] { 1, null, 3 };
        var s = new Slice<int?>(buf, 3);

        s[1].ShouldBeNull();
        s[1] = 2;
        buf[1].ShouldBe(2);
        s.Sub(1, 3).Len.ShouldBe((ulong)2);
        ConstSlice<int?> cs = s;
        cs[2].ShouldBe(3);
    }

    [Fact]
    public unsafe void Eql_compares_optionals_by_value()
    {
        // An optional's padding, and the payload of a null one, say nothing about its value: a byte comparison would.
        int?* a = stackalloc int?[] { 1, null };
        int?* b = stackalloc int?[] { 1, null };
        new System.Span<byte>(b, 2 * sizeof(int?)).Fill(0xFF);
        b[0] = 1;
        b[1] = null;
        ZigMem.Eql<int?>(new ConstSlice<int?>(a, 2), new ConstSlice<int?>(b, 2)).ShouldBeTrue();

        b[1] = 0;
        ZigMem.Eql<int?>(new ConstSlice<int?>(a, 2), new ConstSlice<int?>(b, 2)).ShouldBeFalse();
        ZigMem.Eql<int?>(new ConstSlice<int?>(a, 2), new ConstSlice<int?>(a, 1)).ShouldBeFalse();
    }

    [Fact]
    public unsafe void The_testing_helpers_compare_optionals()
    {
        // `byte?` meets neither `unmanaged` nor IEquatable, so each of these was a C# error at the call.
        byte? none = null, five = 5, zero = 0;
        ZigTesting.expectEqual(none, none).IsErr.ShouldBeFalse();
        ZigTesting.expectEqual(five, 5).IsErr.ShouldBeFalse();
        ZigTesting.expectEqual(none, zero).IsErr.ShouldBeTrue();
        ZigTesting.expectEqual(five, zero).Code.ShouldBe(ZigTesting.TestExpectedEqual);
        ZigTesting.expectEqual(5, 5).IsErr.ShouldBeFalse();   // two plain values still take the plain overload

        byte?* buf = stackalloc byte?[] { null, 5, null, 0 };
        var head = new ConstSlice<byte?>(buf, 2);
        ZigTesting.expectEqualSlices(head, head).IsErr.ShouldBeFalse();
        ZigTesting.expectEqualSlices(head, new ConstSlice<byte?>(buf + 2, 2)).Code.ShouldBe(ZigTesting.TestExpectedEqualSlices);
        ZigTesting.expectError(3, ErrUnion<byte?>.Err(3)).IsErr.ShouldBeFalse();
        ZigTesting.expectError(3, ErrUnion<byte?>.Ok(null)).IsErr.ShouldBeTrue();
    }

    [Fact]
    public unsafe void Pointer_slice_indexes_slices_and_converts_to_const()
    {
        // zig `[][*]const u8` (task #153): C# forbids `Slice<byte*>`, so a slice of pointers is a PtrSlice over the
        // pointees, its elements lvalue pointers.
        byte* a = stackalloc byte[] { 1, 2 };
        byte* b = stackalloc byte[] { 7, 8 };
        byte** ptrs = stackalloc byte*[] { a, b };
        var s = new PtrSlice<byte>(ptrs, 2);

        s[1][0].ShouldBe((byte)7);
        s[0] = b;
        (ptrs[0] == b).ShouldBeTrue();
        var tail = s.Sub(1, 2);
        tail.Len.ShouldBe((ulong)1);
        (tail[0] == b).ShouldBeTrue();

        ConstPtrSlice<byte> cs = s;   // implicit []*T -> []const *T
        cs.Len.ShouldBe((ulong)2);
        cs[1][1].ShouldBe((byte)8);
    }
}
