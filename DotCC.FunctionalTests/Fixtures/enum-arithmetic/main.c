/* An enum is its underlying integer wherever it takes part in arithmetic (C11 6.7.2.2p4), so what it is mixed with
   decides the type, as for any integer: a double, a wider integer, an unsigned one (GH #387). */
#include <stdio.h>

enum color { RED = 3, GREEN = 4, BLUE = -7 };

typedef enum { LO = 1, HI = 250 } level;

static void mixed(void)
{
    enum color c = GREEN;
    double d = 0.5;
    float f = 1.25f;
    long long L = 5000000000LL;
    unsigned u = 7;
    unsigned long ul = 10;
    short s = 3;
    level v = HI;
    printf("%.2f %.2f %.2f %.2f\n", c * 0.5, d * c, c / 8.0, (double)c);
    printf("%d %d %d\n", (int)(c * 0.5), (int)(d * c), (int)(c - 0.25));
    printf("%.2f %.2f\n", f + c, c * f);
    printf("%lld %lld %lld\n", L * c, c + L, L - c);
    printf("%lu %lu\n", ul * c, c * ul);
    printf("%u %d\n", u * c, s * c);
    printf("%d %d %d %d\n", c < 4.5, 3.5 > c, L > c, c == 4.0);
    printf("%.1f %.1f\n", 1 ? c : 2.5, 0 ? 2.5 : c);
    printf("%lld\n", (long long)(1 ? c : L));
    printf("%zu %zu %zu %zu\n", sizeof(c + 1.0), sizeof(c + L), sizeof(1 ? c : 2.0), sizeof(c << 1));
    c = BLUE;
    printf("%.2f %d %d %d\n", c * 1.5, c / 2, c % 4, c >> 1);
    printf("%.2f %lld\n", v * 0.1, v * 100000000LL);
    c = RED;
    int i = c * 1.5;
    long long r = c * 2000000000LL;
    float g = c / 2.f;
    printf("%d %lld %.2f\n", i, r, g);
}

static double dd(double x) { return x * 2; }
static float ff(enum color c) { return c; }
static double fd(enum color c) { return c; }
static long long fl(enum color c) { return c; }
static _Bool fb(enum color c) { return c; }
struct S { double d; float f; long long l; _Bool b; enum color c; unsigned char u; };

static void stores(void)
{
    enum color c = GREEN;
    enum color n = -c;
    enum color t = ~c;
    enum color p = +c;
    enum color sh = c << 2;
    enum color sr = c >> 1;
    printf("%d %d %d %d %d\n", n, t, p, sh, sr);
    printf("%d %d %d\n", -c, ~c, !c);
    double d = c;
    float f = c;
    long long l = c;
    _Bool b = c;
    unsigned char u = c;
    long double ld = c;
    printf("%.1f %.1f %lld %d %d %.1Lf\n", d, f, l, b, u, ld);
    printf("%.1f %.1f %.1f %lld %d\n", dd(c), ff(c), fd(c), fl(c), fb(c));
    struct S s = { c, c, c, c, c, c };
    printf("%.1f %.1f %lld %d %d %d\n", s.d, s.f, s.l, s.b, s.c, s.u);
    double a[] = { RED, GREEN, c };
    printf("%.1f %.1f %.1f\n", a[0], a[1], a[2]);
    d = c;
    d = RED;
    printf("%.1f\n", d);
    c = 3.7;
    printf("%d\n", c);
    c = d;
    printf("%d\n", c);
    c = GREEN;
    c++;
    ++c;
    printf("%d ", c);
    c--;
    printf("%d ", c);
    --c;
    printf("%d\n", c);
    int arr[8] = { 0, 1, 2, 3, 4, 5, 6, 7 };
    c = GREEN;
    int *q = arr;
    printf("%d %d %d %d\n", arr[c], *(q + c), *(c + q), c[arr]);
    enum color k = c + 1, m = c * 2, o = c | 1, x = c ? RED : GREEN, y = c ? 5 : c;
    printf("%d %d %d %d %d\n", k, m, o, x, y);
    printf("%s\n", _Generic(c + 1.0, double: "double", int: "int", default: "other"));
    printf("%s\n", _Generic(c + l, long long: "ll", int: "int", default: "other"));
    printf("%s\n", _Generic(c + 1.0f, float: "float", int: "int", default: "other"));
    printf("%d %d\n", d > c && c, c || 0);
}

static void compound(void)
{
    enum color c = GREEN;
    double d = 0.5;
    float f = 2;
    long long l = 3000000000LL;
    unsigned char u = 200;
    int i = 7;
    unsigned long ul = 9;
    _Bool b = 0;
    short s = 5;
    d *= c;
    printf("%.2f\n", d);
    d += c;
    d -= RED;
    d /= c;
    printf("%.4f\n", d);
    f *= c;
    printf("%.2f\n", f);
    l *= c;
    printf("%lld\n", l);
    l += c;
    l <<= RED;
    l |= c;
    printf("%lld\n", l);
    u += c;
    printf("%d\n", u);
    u *= c;
    printf("%d\n", u);
    i *= c;
    i <<= c;
    i ^= c;
    printf("%d\n", i);
    ul *= c;
    ul %= c;
    printf("%lu\n", ul);
    b += c;
    printf("%d\n", b);
    s *= c;
    s >>= RED;
    printf("%d\n", s);
    c *= 1.6;
    printf("%d\n", c);
    c = GREEN;
    c += 1.9;
    printf("%d\n", c);
    c -= 2;
    c <<= 3;
    c |= 1;
    c %= 7;
    c ^= c;
    printf("%d\n", c);
    c = GREEN;
    c += 3LL;
    c /= 2u;
    printf("%d\n", c);
    c = BLUE;
    c += 10u;
    printf("%d\n", c);
    c = BLUE;
    c /= 2;
    printf("%d\n", c);
    enum color a[3] = { RED, GREEN, BLUE };
    int k = 0;
    a[k++] *= 2.5;
    a[k++] += a[0];
    printf("%d %d %d %d\n", a[0], a[1], a[2], k);
}

enum { A = 3, B = 4 };
enum mix { M1 = GREEN * 2, M2 = RED + 1, M3 = GREEN << 2, M4 = ~RED, M5 = -GREEN, M6 = RED == 3 ? GREEN : 9 };
_Static_assert(GREEN * 2 == 8, "x");
_Static_assert(sizeof(GREEN + 1.0) == 8, "y");
_Static_assert(-RED < 0, "z");
static double gd = GREEN * 0.5;
static double ge = GREEN;
static const float gf = RED / 2.0f;
static long long gl = GREEN * 3000000000LL;
static int arr[GREEN * 2];
static enum color gc = RED + 1;
static int gi = GREEN * 0.6;

static void constants(void)
{
    printf("%.2f %.2f %.2f %lld %zu %d %d\n", gd, ge, gf, gl, sizeof arr, gc, gi);
    printf("%d %d %d %d %d %d\n", M1, M2, M3, M4, M5, M6);
    printf("%.2f %.2f\n", A * 0.5, B / 8.0);
    switch (gc)
    {
        case RED: puts("r"); break;
        case RED + 1: puts("g"); break;
        default: puts("?");
    }
    struct { enum color c : 4; unsigned k : 3; } bf = { GREEN, 5 };
    printf("%.2f %d\n", bf.c * 0.5, bf.c + bf.k);
    bf.c -= 1.5;
    printf("%d\n", bf.c);
    enum color *p = &gc;
    *p = GREEN;
    printf("%.2f %.2f\n", *p * 0.5, (*p + RED) / 2.0);
    const enum color cc = RED;
    printf("%.2f\n", cc * 0.5);
    volatile enum color vc = GREEN;
    printf("%.2f\n", vc * 0.5);
}

int main(void)
{
    mixed();
    stores();
    compound();
    constants();
    return 0;
}
