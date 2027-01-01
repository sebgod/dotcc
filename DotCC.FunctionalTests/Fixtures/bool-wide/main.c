// A _Bool converts to and from __int128, unsigned __int128, _Float128, _Complex
// and an _Atomic double (GH #458). Every value is printed through (double) or
// (int). MSVC has none of the wide types.
#include <complex.h>
#include <math.h>
#include <stdatomic.h>
#include <stdio.h>

#define TARGET(NAME, T)                                                        \
    struct NAME##_box { T f; _Bool back; };                                    \
    static T NAME##_global = (_Bool)5;                                         \
    static _Bool NAME##_back_global = (T)5;                                    \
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
        T same = (p == q);                                                     \
        T less;                                                                \
        less = p < q;                                                          \
        T both = (T)(p && q);                                                  \
        T plus = sum + b;                                                      \
        T times = b * diff;                                                    \
        printf(#NAME " %g %g %g %g %g %g %g %g", (double)init, (double)assign, \
               (double)cast, (double)arg, (double)ret, (double)box.f,          \
               (double)box2.f, (double)NAME##_global);                         \
        printf(" | %g %g %g %g %g %g %g %g", (double)arr[0], (double)arr[1],   \
               (double)arr[2], (double)sum, (double)diff, (double)armed,       \
               (double)other, (double)vol);                                    \
        printf(" | %g %g %g %g %g %d %d\n", (double)same, (double)less,        \
               (double)both, (double)plus, (double)times, diff == b,           \
               b != sum);                                                      \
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

TARGET(s128, __int128)
TARGET(u128, unsigned __int128)
TARGET(f128, _Float128)

int main(int argc, char **argv)
{
    _Bool b = argc;
    _Bool z = 0;
    int p = argc, q = argc + 1;

    s128_run(b, z, p, q);
    u128_run(b, z, p, q);
    f128_run(b, z, p, q);

    /* Unequal to 0 is what decides: a fraction and a NaN are 1, a negative zero 0. */
    _Float128 quarter = 0.25;
    _Float128 none = 0;
    _Float128 nan = none / none;
    _Float128 minus = -none;
    _Bool q1 = quarter;
    _Bool q2 = nan;
    _Bool q3 = minus;
    _Bool q4 = (_Bool)quarter;
    __int128 high = (__int128)1 << 100;
    unsigned __int128 top = (unsigned __int128)1 << 127;
    _Bool h1 = high;
    _Bool h2;
    h2 = top;
    printf("edges %d %d %d %d %d %d\n", q1, q2, q3, q4, h1, h2);

    /* _Complex: a _Bool is its real part. */
    double _Complex c = b;
    c += b;
    double _Complex c2 = (double _Complex)z;
    _Bool from = c;
    _Bool from2 = c2;
    printf("complex %g %g %g %d %d %d\n", creal(c), cimag(c), creal(c2), from, from2, c == b);

    /* An atomic store takes the written conversion. */
    _Atomic double a = 0;
    a = b;
    a += b;
    _Atomic unsigned char small = 0;
    small = b;
    small += b;
    _Atomic _Bool flag = 0;
    flag = high;
    printf("atomic %g %d %d\n", (double)a, (int)small, (int)flag);
    return 0;
}
