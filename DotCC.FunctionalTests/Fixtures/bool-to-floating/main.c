// A _Bool converts to and from every arithmetic type and an enum (C11 6.3.1.2,
// 6.3.1.8), in every position that converts (GH #458). One macro makes the same
// functions for each type; every value is printed through (double).
#include <math.h>
#include <stdio.h>

enum E { E0, E1, E2, E5 = 5 };

/* MSVC keeps the low byte of a file-scope _Bool's initializer (5 stays 5), where
 * C has 1, so it alone gets the conversion written out. */
#ifdef _MSC_VER
#define AT_FILE_SCOPE(T, v) (_Bool)(T)v
#else
#define AT_FILE_SCOPE(T, v) (T)v
#endif

/* The positions of a value of type T: out of a _Bool, then back into one. */
#define TARGET(NAME, T)                                                        \
    struct NAME##_box { T f; _Bool back; };                                    \
    static T NAME##_global = (_Bool)5;                                         \
    static _Bool NAME##_back_global = AT_FILE_SCOPE(T, 5);                     \
    static T NAME##_ret(_Bool b) { return b; }                                 \
    static T NAME##_arg(T x) { return x; }                                     \
    static _Bool NAME##_to_bool(T x) { return x; }                             \
    static int NAME##_take_bool(_Bool b) { return b; }                         \
    static void NAME##_run(_Bool b, _Bool z, int p, int q)                     \
    {                                                                          \
        T init = b;                                                            \
        T assign;                                                              \
        assign = b;                                                            \
        T cast = (T)z;                                                         \
        T arg = NAME##_arg(b);                                                 \
        T ret = NAME##_ret(b);                                                 \
        struct NAME##_box box = { b, 0 };                                      \
        struct NAME##_box box2;                                                \
        box2.f = b;                                                            \
        T arr[3] = { b, z, 1 };                                                \
        arr[1] = b;                                                            \
        T sum = (T)1;                                                          \
        sum += b;                                                              \
        T diff = (T)2;                                                         \
        diff -= b;                                                             \
        T armed = p > q ? b : (T)0;                                            \
        T other = p > q ? (T)0 : b;                                            \
        volatile T vol = b;                                                    \
        vol = z;                                                               \
        vol = b;                                                               \
        vol += b;                                                              \
        T same = (p == q);                                                     \
        T less;                                                                \
        less = p < q;                                                          \
        T both = (T)(p && q);                                                  \
        printf(#NAME " %g %g %g %g %g %g %g %g", (double)init, (double)assign, \
               (double)cast, (double)arg, (double)ret, (double)box.f,          \
               (double)box2.f, (double)NAME##_global);                         \
        printf(" | %g %g %g %g %g %g %g %g", (double)arr[0], (double)arr[1],   \
               (double)arr[2], (double)sum, (double)diff, (double)armed,       \
               (double)other, (double)vol);                                    \
        printf(" | %g %g %g\n", (double)same, (double)less, (double)both);     \
        _Bool b1 = init;                                                       \
        _Bool b2;                                                              \
        b2 = cast;                                                             \
        _Bool b3 = (_Bool)diff;                                                \
        box.back = assign;                                                     \
        _Bool barr[2] = { sum, cast };                                         \
        _Bool b4 = 0;                                                          \
        b4 += sum;                                                             \
        _Bool b5 = p > q ? sum : b;                                            \
        printf(#NAME " back %d %d %d %d %d %d %d %d %d %d %d\n", b1, b2, b3,   \
               box.back, barr[0], barr[1], b4, b5, NAME##_to_bool(diff),       \
               NAME##_take_bool(sum), NAME##_back_global);                     \
    }

/* The same, for the integer types: a bit-field. */
#define BITS(NAME, T)                                                          \
    static void NAME##_bits(_Bool b, int p, int q)                             \
    {                                                                          \
        struct { T f : 3; T g : 3; } s = { b, 0 };                             \
        s.g = (p == q);                                                        \
        s.g += b;                                                              \
        _Bool back = s.f;                                                      \
        printf(#NAME " bits %d %d %d\n", (int)s.f, (int)s.g, back);            \
    }

TARGET(f32, float)
TARGET(f64, double)
TARGET(f80, long double)
TARGET(chr, char)
TARGET(sch, signed char)
TARGET(uch, unsigned char)
TARGET(i16, short)
TARGET(u16, unsigned short)
TARGET(i32, int)
TARGET(u32, unsigned)
TARGET(lng, long)
TARGET(ulg, unsigned long)
TARGET(i64, long long)
TARGET(u64, unsigned long long)
TARGET(enm, enum E)

BITS(chr, char)
BITS(uch, unsigned char)
BITS(i16, short)
BITS(u16, unsigned short)
BITS(i32, int)
BITS(u32, unsigned)
BITS(ulg, unsigned long)
BITS(u64, unsigned long long)

int main(int argc, char **argv)
{
    /* The program of GH #458. */
    double d = (_Bool)argc;
    float f = (_Bool)5;
    _Bool b = argc;
    d += b;
    printf("issue %g %g\n", d, (double)f);

    _Bool z = 0;
    int p = argc, q = argc + 1;

    f32_run(b, z, p, q);
    f64_run(b, z, p, q);
    f80_run(b, z, p, q);
    chr_run(b, z, p, q);
    sch_run(b, z, p, q);
    uch_run(b, z, p, q);
    i16_run(b, z, p, q);
    u16_run(b, z, p, q);
    i32_run(b, z, p, q);
    u32_run(b, z, p, q);
    lng_run(b, z, p, q);
    ulg_run(b, z, p, q);
    i64_run(b, z, p, q);
    u64_run(b, z, p, q);
    enm_run(b, z, p, q);

    chr_bits(b, p, p);
    uch_bits(b, p, p);
    i16_bits(b, p, p);
    u16_bits(b, p, p);
    i32_bits(b, p, p);
    u32_bits(b, p, p);
    ulg_bits(b, p, p);
    u64_bits(b, p, p);

    /* Floating arithmetic with a _Bool, and math functions of one. */
    double x = 1.5;
    float y = 2.5f;
    x += b;
    y += b;
    x *= b;
    printf("float %g %g %g %g %g\n", x, (double)y, x + b, (double)(y * b), b - x);
    printf("cast %g %g %g %g\n", (double)b, (double)(float)b, (double)(long double)z, (double)(p == q));
    printf("math %g %g %g %g\n", sqrt(b), pow(b, b), fabs((double)b), (double)sqrtf(b));
    printf("cmp %d %d %d %d\n", x > b, b == 1.0, y != b, (b ? b : x) == 1.0);

    /* An enum both ways. */
    enum E e = b;
    enum E e2 = (enum E)z;
    enum E e3 = (p == p);
    e = b;
    _Bool from = e;
    _Bool from2 = (_Bool)E5;
    _Bool from3 = (_Bool)e2;
    printf("enum %d %d %d %d %d %d\n", (int)e, (int)e2, (int)e3, from, from2, from3);
    return (int)(d + f) - 3;
}
