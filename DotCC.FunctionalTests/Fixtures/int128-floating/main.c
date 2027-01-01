/* GH #441: a 128-bit integer computes with float, double and long double. C converts it implicitly;
 * C# has only an explicit conversion, so the emitted program writes the cast. Every value here that
 * meets a long double is exact in a double, which is what dotcc's long double is: gcc's is wider
 * (80 bits on x64, 128 on arm64), and a wider one keeps what a double loses. */
#include <stdio.h>
#include <math.h>
#include <stdatomic.h>

typedef __int128 i128;
typedef unsigned __int128 u128;
typedef long double ldouble;

enum E { E0, E1 = 3, E2 = 1000 };

static void wide(const char *what, u128 v)
{
    printf("%s=%llx:%llx\n", what, (unsigned long long)(v >> 64), (unsigned long long)v);
}

/* one function per pair of types, one line per position */
#define PAIR(I, F) \
    static F arg_##I##_##F(F a, F b) { return a + b; } \
    static F ret_##I##_##F(I x) { return x; } \
    static void pair_##I##_##F(I x, F f, int c) \
    { \
        F init = x; \
        F assigned; assigned = x; \
        F cast = (F)x; \
        struct { F m; F n; } s = { x, f }; \
        F arr[2] = { x, f }; \
        printf("store %.17g %.17g %.17g\n", (double)init, (double)assigned, (double)cast); \
        s.n = x; arr[1] = x; \
        printf("call %.17g %.17g %.17g %.17g\n", (double)arg_##I##_##F(x, x), (double)ret_##I##_##F(x), \
               (double)(s.m + s.n), (double)(arr[0] + arr[1])); \
        printf("x?f %.17g %.17g %.17g %.17g\n", (double)(x + f), (double)(x - f), (double)(x * f), (double)(x / f)); \
        printf("f?x %.17g %.17g %.17g %.17g\n", (double)(f + x), (double)(f - x), (double)(f * x), (double)(f / x)); \
        printf("cmp %d%d%d%d%d%d %d%d%d%d%d%d\n", \
               x == f, x != f, x < f, x > f, x <= f, x >= f, \
               f == x, f != x, f < x, f > x, f <= x, f >= x); \
        printf("arm %.17g %.17g\n", (double)(c ? x : f), (double)(c ? f : x)); \
        F a = f; a += x; F b = f; b -= x; F m = f; m *= x; F d = f; d /= x; \
        printf("f op= x %.17g %.17g %.17g %.17g\n", (double)a, (double)b, (double)m, (double)d); \
        volatile F v = x; v += x; \
        volatile F w; w = x; \
        printf("volatile %.17g %.17g\n", (double)v, (double)w); \
    }

/* the compound assignments of the integer, computed in the floating type and converted back: the
 * values are ones every result of which the integer type holds */
#define BACK(I, F) \
    static void back_##I##_##F(I x, F f) \
    { \
        I a = x; a += f; I b = x; b -= f; I m = x; m *= f; I d = x; d /= f; \
        wide("+=", a); wide("-=", b); wide("*=", m); wide("/=", d); \
        volatile I v = x; v *= f; wide("volatile*=", v); \
    }

/* _Atomic is taken by the floating types only: a 16-byte atomic is not supported */
#define ATOMIC(I, F) \
    static void atomic_##I##_##F(I x, F f) \
    { \
        _Atomic F a = x; \
        printf("atomic %.17g", (double)a); \
        a = f; a += x; printf(" %.17g", (double)a); \
        a -= x; printf(" %.17g", (double)a); \
        a = x; a *= f; printf(" %.17g", (double)a); \
        a /= x; printf(" %.17g\n", (double)a); \
    }

#define EACH(M, I) M(I, float) M(I, double) M(I, ldouble)
EACH(PAIR, i128)
EACH(PAIR, u128)
EACH(BACK, i128)
EACH(BACK, u128)
EACH(ATOMIC, i128)
EACH(ATOMIC, u128)

#define RUN(M, I, x, f) M##_##I##_float(x, f); M##_##I##_double(x, f); M##_##I##_ldouble(x, f)
#define RUNC(I, x, f, c) pair_##I##_float(x, f, c); pair_##I##_double(x, f, c); pair_##I##_ldouble(x, f, c)

/* file-scope initializers */
static float g_float = ((i128)1 << 100) + ((i128)1 << 76) + 1;
static double g_double = -((i128)3 << 65);
static ldouble g_long = (u128)1 << 90;
static float g_floats[2] = { (i128)-7, (u128)9 };

/* float rounds once: above a tie goes up, a tie goes to even */
static void show(float a) { printf(" %.9g", a); }
static float give(i128 x) { return x; }
static float giveu(u128 x) { return x; }

static void rounding(u128 u)
{
    i128 x = (i128)u;
    float init = x;
    float cast = (float)x;
    float ucast = (float)u;
    float sum = 0; sum += x;
    float usum = 0; usum += u;
    _Atomic float a; a = x;
    volatile float v = u;
    float zero = 0;
    printf("round");
    show(init); show(cast); show(ucast); show(sum); show(usum); show(a); show(v);
    show(give(x)); show(giveu(u)); show(x + zero); show(zero + u);
    show(-x); show((float)-x); show(sqrtf(x));
    printf(" %d %d\n", x > init, u < ucast);
}

static void enums(i128 x, u128 u, int c)
{
    enum E a = (enum E)x;
    enum E b; b = u;
    i128 w = (i128)E2;
    u128 y = (u128)a;
    i128 z = x; z += a;
    u128 t = u; t += b;
    enum E d = E1; d += x;
    double g = E1; g += x;
    printf("enum %d %d\n", a, b);
    wide("w", w); wide("y", y); wide("z", z); wide("t", t);
    wide("arm", c ? x : a); wide("uarm", c ? b : u);
    printf("enum %d %.17g\n", d, g);
    _Atomic enum E m; m = x;
    printf("enum %d\n", (int)m);
}

static void issue(void)
{
    __int128 x = 100;
    double d = (double)(x * 0.5);
    x *= 0.5;
    printf("issue %.17g ", d);
    wide("x", x);
}

int main(void)
{
    issue();

    RUNC(i128, -12, 0.5f, 1);
    RUNC(i128, 100, -4.0f, 0);
    RUNC(i128, -((i128)1 << 70), 2.0f, 1);
    RUNC(i128, (i128)3 << 65, 0.5f, 0);
    RUNC(u128, 12, 0.5f, 1);
    RUNC(u128, (u128)1 << 70, -4.0f, 0);
    RUNC(u128, (u128)3 << 65, 2.0f, 1);
    RUNC(u128, (u128)1 << 127, 0.5f, 0);

    RUN(back, i128, -12, 0.5f);
    RUN(back, i128, 100, -4.0f);
    RUN(back, i128, -((i128)1 << 70), 1048576.0f);
    RUN(back, u128, 100, 0.5f);
    RUN(back, u128, (u128)3 << 65, 65536.0f);

    RUN(atomic, i128, -((i128)1 << 70), 1048576.0f);
    RUN(atomic, u128, (u128)3 << 65, 65536.0f);

    printf("global %.9g %.17g %.17g %.9g %.9g\n", g_float, g_double, (double)g_long, g_floats[0], g_floats[1]);

    rounding(((u128)1 << 100) + ((u128)1 << 76) + 1);
    rounding(((u128)1 << 100) + ((u128)1 << 76));
    rounding(((u128)1 << 100) + ((u128)3 << 76));
    rounding(((u128)1 << 100) + ((u128)1 << 76) - 1);
    rounding(((u128)1 << 64) + ((u128)1 << 40) + 1);
    printf("largest %.9g %.9g %.9g\n", (float)(u128)-1, (float)(i128)((u128)1 << 127), (float)(i128)(((u128)-1) >> 1));
    printf("double %.17g %.17g\n", (double)(u128)-1, (double)(i128)((u128)1 << 127));
    printf("sqrt %.17g %.17g\n", sqrt((i128)1 << 80), sqrt((u128)144));

    enums(3, 1000, 1);
    enums(1000, 3, 0);
    return 0;
}
