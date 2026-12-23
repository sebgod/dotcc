#include <stdio.h>
#include <stdbool.h>

/* `x op= y` computes in the common type of x and y, as `x op y` does, and converts the
   result to x's type (C11 6.5.16.2p3), with x evaluated once. */

enum color { RED = 3, GREEN = 4 };
struct bits { unsigned a : 5; int b : 7; };
struct item { int a[4]; float f; short s; struct item *next; struct bits in; };

static int calls;
static struct item g = { { 10, 20, 30, 40 }, 3.0f, 1000, 0, { 20, -60 } };
static struct item *get(void) { calls++; return &g; }
static int next_index(void) { return calls++ % 4; }

static void integers(void) {
    long long big = 0x100000002LL;
    int q = 10; q /= big;
    int m = 10; m %= big;
    int n = -7; unsigned two = 2; n /= two;
    int o = -7; o %= 4u;
    unsigned u = 10; int neg = -3; u /= neg;
    printf("%d %d %d %d %u\n", q, m, n, o, u);
    short s = -100; s /= 70000;
    unsigned char c = 200; c /= 300;
    signed char sc = -128; sc /= 256;
    short w = 1000; w %= 65537;
    unsigned long long ul = 100; long long ln = -7; ul /= ln;
    printf("%d %d %d %d %llu\n", s, c, sc, w, ul);
    int add = 2000000000; add -= 0x100000001LL;
    unsigned char and = 0xF5; and &= 0x1F3LL;
    printf("%d %d\n", add, and);
}

static void floats(void) {
    int i = 10; i *= 1.5;
    int j = 10; j += 0.75;
    int k = 10; k -= 0.5;
    int d = 10; d /= 2.5;
    unsigned char c = 100; c *= 2.5f;
    long long l = 7; l *= 0.5;
    short s = 7; s /= 0.5;
    printf("%d %d %d %d %d %lld %d\n", i, j, k, d, c, l, s);
    float b = 1.0f; b /= 3.0000001;
    float z = 1e38f; double y = 1e39; z /= y;
    float a = 1.0f; for (int t = 1; t < 50; t++) { a *= 1.1; a -= 0.01; }
    double dd = 1.0; dd *= 0.1f;
    printf("%.9g %.9g %.9g %.17g\n", b, z, a, dd);
}

static void once(void) {
    long long big = 0x100000002LL;
    int a[4] = { 10, 20, 30, 40 }; int i = 0;
    a[i++] /= big; a[i++] /= 3LL; a[i++] *= 1.5;
    printf("%d %d %d %d %d\n", i, a[0], a[1], a[2], a[3]);
    int *p = a; *p++ += 0.5; *p++ *= 2.5; *++p /= 7LL;
    printf("%d %d %d %d %d\n", (int)(p - a), a[0], a[1], a[2], a[3]);
    get()->a[next_index()] /= big; get()->f *= 0.1; get()->s /= 70000;
    printf("%d %d %d %d %d %.9g %d\n", calls, g.a[0], g.a[1], g.a[2], g.a[3], g.f, g.s);
    int r = (a[next_index()] /= 3LL);
    g.next = &g; g.next->next->a[2] /= 7LL;
    printf("%d %d %d\n", r, calls, g.a[2]);
    for (int k = 100; k > 0; k *= 0.5) printf("%d ", k);
    puts("");
    float fs[4] = { 1, 2, 3, 4 }, sum = 0;
    for (float *fp = fs; fp < fs + 4; *fp++ *= 0.1) sum += *fp;
    printf("%g %.9g %.9g\n", sum, fs[0], fs[3]);
}

static void small_types(void) {
    g.in.a /= 0x100000002LL; g.in.b /= 7u;
    printf("%u %d\n", g.in.a, g.in.b);
    get()->in.a = 20; get()->in.a *= 1.5; get()->in.b *= 0.5;
    printf("%u %d %d\n", g.in.a, g.in.b, calls);
    enum color e = GREEN; e += 1; printf("%d ", e);
    e /= 2; printf("%d ", e);
    int ei = 9; ei /= GREEN; printf("%d\n", ei);
    bool t = true; t += 1; printf("%d ", t);
    t /= 2; printf("%d ", t);
    t = true; t &= 2; printf("%d ", t);
    t |= 256; printf("%d ", t);
    t *= 0.5; printf("%d\n", t);
}

int main(void) {
    integers();
    floats();
    once();
    small_types();
    return 0;
}
