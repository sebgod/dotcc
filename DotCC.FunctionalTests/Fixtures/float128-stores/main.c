/* GH #442: a _Float128 converts wherever C converts by itself, to and from every arithmetic type and an enum.
 * Every value prints through (double), never %Lf, so that gcc on x64 checks it too. */
#include <stdio.h>
#include <math.h>

enum E { A = 3, B = 5 };

typedef _Bool boolean;
typedef signed char schar;
typedef unsigned char uchar;
typedef unsigned short ushort_t;
typedef unsigned int uint_t;
typedef unsigned long ulong_t;
typedef long long llong;
typedef unsigned long long ullong;
typedef __int128 i128;
typedef unsigned __int128 u128;
typedef long double ldouble;
typedef float float_t_;
typedef double double_t_;
typedef enum E enum_t;

#define SHOW(x) ((double)(x))

/* One function per position, q to T and T to q. `v` is a T and `q` a _Float128. */
#define STORES(N, T)                                                                                     \
    struct S_##N { T m; T a[2]; };                                                                       \
    struct Q_##N { _Float128 m; _Float128 a[2]; };                                                       \
    static T take_##N(T v) { return v; }                                                                 \
    static _Float128 takeq_##N(_Float128 q) { return q; }                                                \
    static T ret_##N(_Float128 q) { return q; }                                                          \
    static _Float128 retq_##N(T v) { return v; }                                                         \
    static void into_##N(_Float128 q) {                                                                  \
        T init = q;                                                                                      \
        T assigned; assigned = q;                                                                        \
        struct S_##N field = { q };                                                                      \
        field.a[1] = q;                                                                                  \
        T elements[2] = { q, q };                                                                        \
        volatile T vol = q;                                                                              \
        vol = q;                                                                                         \
        printf(#N " into %g %g %g %g %g %g %g %g %g\n", SHOW(init), SHOW(assigned), SHOW(field.m),        \
               SHOW(field.a[1]), SHOW(elements[1]), SHOW(vol), SHOW(take_##N(q)), SHOW(ret_##N(q)),       \
               SHOW((T)q));                                                                              \
    }                                                                                                    \
    static void from_##N(T v) {                                                                          \
        _Float128 init = v;                                                                              \
        _Float128 assigned; assigned = v;                                                                \
        struct Q_##N field = { v };                                                                      \
        field.a[1] = v;                                                                                  \
        _Float128 elements[2] = { v, v };                                                                \
        volatile _Float128 vol = v;                                                                      \
        vol = v;                                                                                         \
        _Float128 copy = vol;                                                                            \
        printf(#N " from %g %g %g %g %g %g %g %g %g\n", SHOW(init), SHOW(assigned), SHOW(field.m),        \
               SHOW(field.a[1]), SHOW(elements[1]), SHOW(copy), SHOW(takeq_##N(v)), SHOW(retq_##N(v)),    \
               SHOW((_Float128)v));                                                                      \
    }                                                                                                    \
    static void operands_##N(T v, _Float128 q) {                                                         \
        printf(#N " ops %g %g %g %g %g %g %g %g\n", SHOW(v + q), SHOW(q + v), SHOW(v - q), SHOW(q - v),   \
               SHOW(v * q), SHOW(q * v), SHOW(v / q), SHOW(q / v));                                       \
        int lt = v < q, gt = q > v, eq = v == q, ne = q != v, le = q <= v, ge = v >= q;                   \
        printf(#N " cmp %d %d %d %d %d %d\n", lt, gt, eq, ne, le, ge);                                    \
        T picked = v ? q : v;                                                                            \
        _Float128 wide = q ? v : q;                                                                      \
        printf(#N " arms %g %g %g\n", SHOW(picked), SHOW(wide), SHOW(v ? v : q));                         \
    }                                                                                                    \
    static void compound_##N(T v, _Float128 q) {                                                         \
        _Float128 sum = q, difference = q, product = q, quotient = q;                                    \
        sum += v; difference -= v; product *= v; quotient /= v;                                          \
        printf(#N " q op= %g %g %g %g\n", SHOW(sum), SHOW(difference), SHOW(product), SHOW(quotient));    \
        T add = v, sub = v, mul = v, div = v;                                                            \
        add += q; sub -= q; mul *= q; div /= q;                                                          \
        printf(#N " t op= %g %g %g %g\n", SHOW(add), SHOW(sub), SHOW(mul), SHOW(div));                    \
        volatile T vol = v;                                                                              \
        vol += q;                                                                                        \
        printf(#N " volatile op= %g\n", SHOW(vol));                                                      \
    }

/* An _Atomic object has at most 8 bytes in dotcc's runtime, so not for the 128-bit types. */
#define ATOMICS(N, T)                                                                                    \
    static void atomic_##N(T v, _Float128 q) {                                                           \
        _Atomic T a = v;                                                                                 \
        a = q;                                                                                           \
        printf(#N " atomic %g", SHOW(a));                                                                \
        a = v; a += q; printf(" %g", SHOW(a));                                                           \
        a = v; a -= q; printf(" %g", SHOW(a));                                                           \
        a = v; a *= q; printf(" %g", SHOW(a));                                                           \
        a = v; a /= q; printf(" %g\n", SHOW(a));                                                         \
    }

STORES(boolean, boolean)     ATOMICS(boolean, boolean)
STORES(schar, schar)         ATOMICS(schar, schar)
STORES(uchar, uchar)         ATOMICS(uchar, uchar)
STORES(short_, short)        ATOMICS(short_, short)
STORES(ushort_, ushort_t)    ATOMICS(ushort_, ushort_t)
STORES(int_, int)            ATOMICS(int_, int)
STORES(uint_, uint_t)        ATOMICS(uint_, uint_t)
STORES(long_, long)          ATOMICS(long_, long)
STORES(ulong_, ulong_t)      ATOMICS(ulong_, ulong_t)
STORES(llong, llong)         ATOMICS(llong, llong)
STORES(ullong, ullong)       ATOMICS(ullong, ullong)
STORES(i128, i128)
STORES(u128, u128)
STORES(float_, float_t_)     ATOMICS(float_, float_t_)
STORES(double_, double_t_)   ATOMICS(double_, double_t_)
STORES(ldouble, ldouble)     ATOMICS(ldouble, ldouble)
STORES(enum_, enum_t)        ATOMICS(enum_, enum_t)

/* q holds 2.75 (an integer takes 2), v a value of the type. */
#define RUN(N, v) into_##N(2.75); from_##N(v); operands_##N(v, 2.75); compound_##N(v, 2.75)
#define RUN_ATOMIC(N, v) atomic_##N(v, 2.75)

/* Bit-fields, both ways. */
struct Bits { unsigned u : 7; int s : 7; _Bool b : 1; };

static void bit_fields(void) {
    _Float128 q = 2.75;
    struct Bits bits = { q, -q, q };
    printf("bits %u %d %d\n", bits.u, bits.s, (int)bits.b);
    bits.u = q; bits.s = q; bits.b = q;
    bits.u += q; bits.s -= q;
    _Float128 sum = bits.u + q;
    q = bits.s;
    printf("bits %u %d %d %g %g\n", bits.u, bits.s, (int)bits.b, SHOW(sum), SHOW(q));
}

/* A _Float128 as a condition: a NaN is true, -0 is false. */
static void conditions(const char *name, _Float128 q) {
    int r = 0, k = 0;
    if (q) r += 1;
    while (q) { r += 2; break; }
    for (; q;) { r += 4; break; }
    do { if (k++) break; } while (q);
    r += k * 8;
    r += !q * 64;
    r += (q && 1) * 128;
    r += (0 || q) * 256;
    r += q ? 512 : 0;
    r += !!q * 1024;
    printf("%s %d\n", name, r);
}

/* The program of the issue. */
static void issue_442(void) {
    float f = 3; _Float128 q = 0.1;
    f = f * q;
    int i = 7;
    i = i * q;
    printf("issue %.9g %d\n", (double)f, i);
}

static void exactness(void) {
    ullong u = 18446744073709551615ull;
    _Float128 q = u;
    _Float128 less = u - 1;
    ullong back = q;
    printf("ullong %g %llu\n", SHOW(q - less), back);
    u128 wide = ((u128)1 << 100) + 3;
    q = wide;
    q -= (u128)1 << 100;
    printf("u128 %g\n", SHOW(q));
    i128 negative = -((i128)1 << 90) - 7;
    q = negative;
    q += (i128)1 << 90;
    printf("i128 %g\n", SHOW(q));
    q = 1;
    q += u;
    printf("plus %g\n", SHOW(q - u));

    /* Just above the tie between two floats: rounded once it is 1 + 2^-23, through a double it is 1. */
    _Float128 above = 1;
    above = above + 1.0 / 16777216;                 /* 2^-24 */
    above = above + 1.0 / 1099511627776.0 / 1099511627776.0; /* 2^-80 */
    float once = above;
    float written = (float)above;
    printf("rounded %.10g %.10g %d\n", (double)once, (double)written, once == 1.0f + 1.0f / 8388608);
}

int main(void) {
    RUN(boolean, 1);      RUN_ATOMIC(boolean, 1);
    RUN(schar, 5);        RUN_ATOMIC(schar, 5);
    RUN(uchar, 5);        RUN_ATOMIC(uchar, 5);
    RUN(short_, 5);       RUN_ATOMIC(short_, 5);
    RUN(ushort_, 5);      RUN_ATOMIC(ushort_, 5);
    RUN(int_, 5);         RUN_ATOMIC(int_, 5);
    RUN(uint_, 5);        RUN_ATOMIC(uint_, 5);
    RUN(long_, 5);        RUN_ATOMIC(long_, 5);
    RUN(ulong_, 5);       RUN_ATOMIC(ulong_, 5);
    RUN(llong, 5);        RUN_ATOMIC(llong, 5);
    RUN(ullong, 5);       RUN_ATOMIC(ullong, 5);
    RUN(i128, 5);
    RUN(u128, 5);
    RUN(float_, 2.5f);    RUN_ATOMIC(float_, 2.5f);
    RUN(double_, 2.5);    RUN_ATOMIC(double_, 2.5);
    RUN(ldouble, 2.5);    RUN_ATOMIC(ldouble, 2.5);
    RUN(enum_, B);        RUN_ATOMIC(enum_, B);

    bit_fields();

    double zero = 0.0;
    conditions("quarter", 0.25);
    conditions("zero", 0);
    conditions("minus zero", -zero);
    conditions("nan", zero / zero);

    issue_442();
    exactness();

    _Float128 q;
    float f;
    int i;
    i = f = q = 2.5;
    printf("chain %d %g %g\n", i, (double)f, SHOW(q));
    q = 2;
    double root = sqrt(q);
    _Float128 stored = sqrt(q);
    printf("sqrt %.15g %.15g\n", root, SHOW(stored));
    return 0;
}
