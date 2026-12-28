// GNU `packed` and `aligned` (and C11 `_Alignas` on a member) lay structs, unions,
// members and enums out as gcc does.
#include <stddef.h>
#include <stdio.h>
#include <string.h>

#define PACKED __attribute__((packed))
#define ALIGNED(n) __attribute__((aligned(n)))

struct PackedHead { char a; int b; } PACKED;
struct PACKED PackedTag { char a; int b; };
struct PackedMember { char a; int b PACKED; double d; };
struct PackedSpec { char a; PACKED int b; double d; };
struct Over { char a; int b; } ALIGNED(16);
struct HoldsOver { char a; struct Over that; char z; };
struct AlignedMember { char a; int b ALIGNED(16); };
struct PackedAligned { char a; int b; char c; } __attribute__((packed, aligned(4)));
struct Inner { char x; int y; };
struct PackedOuter { char a; struct Inner in; } PACKED;
struct PackedRaised { char a; int b ALIGNED(4); } PACKED;
struct PackedBits { unsigned char a : 4, b : 4; unsigned short s; } PACKED;
union PackedUnion { char a[9]; double d; } PACKED;
struct Bare { char a; } __attribute__((aligned));
struct Five { char a; int b; } PACKED;
struct HoldsFive { char a; struct Five p; int z; };
struct PackedFlex { char a; int fa[]; } PACKED;
#pragma pack(push, 2)
struct Capped { char a; int b ALIGNED(8); };
#pragma pack(pop)
struct Alignas { _Alignas(16) int x; char c; };
struct AlignasType { char c; _Alignas(double) char d; };
typedef struct { char tag; long long value; } PACKED Record;
struct Anon { char a; struct { int i; char c; } PACKED; int tail; };
struct AnonAligned { int y; _Alignas(8) struct { int a; }; ALIGNED(16) union { int u; char uc; }; };
struct AnonPlain { _Alignas(0) struct { int a; }; const struct { int k; }; int y; };
struct Members { char a; long v[2] PACKED; short s; char rows[2][4] ALIGNED(8); };
struct Holder { char c; Record r[3]; };

// structs that hold one with a zero-length or flexible array, which has no storage of its own
struct Gap { char b; long z[0]; char c; };
struct Header { int len; long data[]; };
struct HoldsGap { char tag; struct Gap in ALIGNED(8); };
struct HoldsHeader { char tag; struct Header h ALIGNED(8); };
struct AfterGap { char a; struct Gap in; int x ALIGNED(4); };
struct Wrapped { char a; struct Gap in; };
struct AfterWrapped { struct Wrapped w; char t; int x ALIGNED(4); };
union Aligner { long z[0]; char c; };
struct AfterAligner { union Aligner u; char t; int x ALIGNED(4); };

enum PACKED Tiny { T0, T1 };
enum PACKED Small { S0 = 0, S1 = 300 };
enum Signed { N0 = -1, N1 = 200 } PACKED;
struct Enums { enum Tiny t; enum Small s; enum Signed n; };

// members placed apart, among bit-field units and an array of structs
struct Mixed { char c; unsigned char b : 3, d : 5; struct Inner items[2] PACKED; int v ALIGNED(16); unsigned x : 4, y : 4; };
union Nibbles { unsigned a : 3; unsigned b : 5; };
static struct Mixed mixed = {'m', 5, 17, {{1, 2}, {3, 4}}, 9, 6, 11};

#define SHOW(T) printf("%s %d/%d\n", #T, (int)sizeof(T), (int)_Alignof(T))
#define AT(T, m) printf("  %s at %d\n", #m, (int)offsetof(T, m))
// where the member is, beside where `offsetof` says it is
#define PLACED(v, T, m) printf("  %s at %d, %d\n", #m, (int)offsetof(T, m), (int)((char *)&v.m - (char *)&v))

static struct PackedHead statics[3] = {{'a', 1}, {'b', 2}, {'c', 3}};
static struct HoldsOver over = {'x', {'y', 7}, 'z'};
static union PackedUnion text = {"packed!"};

static unsigned long read_le(const void *p, int n) {
    const unsigned char *b = p;
    unsigned long v = 0;
    for (int i = n - 1; i >= 0; i--) v = v * 256 + b[i];
    return v;
}

int main(void) {
    SHOW(struct PackedHead); AT(struct PackedHead, b);
    SHOW(struct PackedTag); AT(struct PackedTag, b);
    SHOW(struct PackedMember); AT(struct PackedMember, b); AT(struct PackedMember, d);
    SHOW(struct PackedSpec); AT(struct PackedSpec, b); AT(struct PackedSpec, d);
    SHOW(struct Over); AT(struct Over, b);
    SHOW(struct HoldsOver); AT(struct HoldsOver, that); AT(struct HoldsOver, z);
    SHOW(struct AlignedMember); AT(struct AlignedMember, b);
    SHOW(struct PackedAligned); AT(struct PackedAligned, b); AT(struct PackedAligned, c);
    SHOW(struct PackedOuter); AT(struct PackedOuter, in);
    SHOW(struct PackedRaised); AT(struct PackedRaised, b);
    SHOW(struct PackedBits); AT(struct PackedBits, s);
    SHOW(union PackedUnion);
    SHOW(struct Bare);
    SHOW(struct HoldsFive); AT(struct HoldsFive, p); AT(struct HoldsFive, z);
    SHOW(struct PackedFlex); AT(struct PackedFlex, fa);
    SHOW(struct Capped); AT(struct Capped, b);
    SHOW(struct Alignas); AT(struct Alignas, c);
    SHOW(struct AlignasType); AT(struct AlignasType, d);
    SHOW(Record); AT(Record, value);
    SHOW(struct Anon); AT(struct Anon, i); AT(struct Anon, c); AT(struct Anon, tail);
    SHOW(struct AnonAligned); AT(struct AnonAligned, a); AT(struct AnonAligned, u);
    SHOW(struct AnonPlain); AT(struct AnonPlain, a); AT(struct AnonPlain, k); AT(struct AnonPlain, y);
    SHOW(struct Members); AT(struct Members, v); AT(struct Members, s); AT(struct Members, rows);
    SHOW(struct Holder); AT(struct Holder, r);
    SHOW(enum Tiny);
    SHOW(enum Small);
    SHOW(enum Signed);
    SHOW(struct Enums); AT(struct Enums, s); AT(struct Enums, n);

    // packed fields, read back through the bytes
    struct PackedHead h = {'q', 0x01020304};
    printf("bytes %lx\n", read_le((char *)&h + 1, 4));
    h.b += 1;
    h.b++;
    int *pb = &h.b;
    printf("field %x %x\n", h.b, *pb);

    // a stride through an array of a packed struct
    printf("stride %d\n", (int)((char *)&statics[1] - (char *)&statics[0]));
    int sum = 0;
    for (struct PackedHead *p = statics; p < statics + 3; p++) sum += p->a + p->b;
    printf("sum %d\n", sum);
    printf("second %lu\n", read_le((char *)statics + sizeof statics[0] + 1, 4));

    // a static initializer of members placed apart
    printf("over %c %c %d %c\n", over.a, over.that.a, over.that.b, over.z);
    printf("over bytes %lu %c\n", read_le((char *)&over + 20, 4), *((char *)&over + 32));
    printf("text %s %d\n", text.a, (int)sizeof text);

    struct Members m = {1, {2, 3}, 4, {"ab", "cd"}};
    m.v[1] += m.v[0];
    m.rows[1][2] = 'e';
    printf("members %ld %ld %d %s %s %lu\n", m.v[0], m.v[1], m.s, m.rows[0], m.rows[1], read_le((char *)&m + 9, 8));

    struct Holder holder;
    memset(&holder, 0, sizeof holder);
    holder.r[2].value = 42;
    holder.r[2].tag = 't';
    printf("holder %lu %c\n", read_le((char *)&holder + 1 + 2 * sizeof(Record) + 1, 8), holder.r[2].tag);

    struct PackedBits bits = {5, 9, 1000};
    printf("bits %d %d %d %lx\n", bits.a, bits.b, bits.s, read_le(&bits, 3));

    struct Anon anon = {'a', {11, 'b'}, 12};
    anon.i += 1;
    printf("anon %d %c %d\n", anon.i, anon.c, anon.tail);

    struct AnonPlain plain = {{1}, {2}, 3};
    struct AnonAligned aligned = {0};
    plain.a = 4;
    aligned.a = 5;
    aligned.u = 6;
    printf("anon specs %d %d %d %d %d\n", plain.a, plain.k, plain.y, aligned.a, aligned.uc);

    struct Enums e = {T1, S1, N0};
    printf("enums %d %d %d\n", e.t, e.s, e.n);

    SHOW(struct Mixed); AT(struct Mixed, items); AT(struct Mixed, v);
    mixed.items[1].y = 100;
    printf("mixed %d %d %d %d %d %d\n", mixed.b, mixed.d, mixed.v, mixed.items[1].y, mixed.x, mixed.y);
    const unsigned char *raw = (const unsigned char *)&mixed;
    printf("mixed bytes %d %lu %d\n", raw[1], read_le(raw + 14, 4), raw[36]);

    union Nibbles u;
    u.b = 21;
    printf("union bits %d %d\n", u.a, u.b);

    struct HoldsGap gap = {0};
    struct HoldsHeader header = {0};
    struct AfterGap after = {0};
    struct AfterWrapped wrapped = {0};
    struct AfterAligner aligner; // `{0}` would give the 0 to `z`, which has no element
    SHOW(struct HoldsGap); PLACED(gap, struct HoldsGap, in);
    SHOW(struct HoldsHeader); PLACED(header, struct HoldsHeader, h);
    SHOW(struct AfterGap); PLACED(after, struct AfterGap, in); PLACED(after, struct AfterGap, x);
    SHOW(struct AfterWrapped); PLACED(wrapped, struct AfterWrapped, t); PLACED(wrapped, struct AfterWrapped, x);
    SHOW(struct AfterAligner); PLACED(aligner, struct AfterAligner, t); PLACED(aligner, struct AfterAligner, x);
    return 0;
}
