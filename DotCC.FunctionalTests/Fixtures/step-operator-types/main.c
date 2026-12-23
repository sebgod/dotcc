/* `x OP= y`, `++x` and `x++` compute as the plain operator does and store the result converted to
   the type of x (C11 6.5.16.2, 6.5.2.4, 6.5.3.1): a shift by an unsigned count stays an
   arithmetic one, and a narrow type wraps (GH #420). */
#include <stdio.h>

struct Bits { unsigned a : 5; int b : 6; unsigned char c : 3; _Bool f : 1; long long w : 40; };
struct Mixed {
    unsigned char uc; signed char sc; short s; unsigned short us; _Bool b;
    float f; double d; long long l; int *p; int i; unsigned u; signed char arr[4];
};
enum Small { ZERO, NINE = 9, NEGATIVE = -1 };

static unsigned char global_uc = 255;
static signed char global_sc = -128;
static int global_i = -64;

static int shift(int x, unsigned n) { x >>= n; return x; }
static int wrap(void) { unsigned char c = 255; c++; return c; }
static int through(unsigned char *p) { return ++*p; }

static void locals(void) {
    unsigned char uc = 0, stored = 255; signed char sc = 127; short s = 32767; unsigned short us = 0; _Bool b = 0;
    int r;
    printf("%d %d %d\n", shift(-64, 2), wrap(), through(&stored));
    r = uc--; printf("%d %d\n", r, uc);
    r = --uc; printf("%d %d\n", r, uc);
    r = sc++; printf("%d %d\n", r, sc);
    r = --sc; printf("%d %d\n", r, sc);
    s++; printf("%d\n", s);
    r = --s; printf("%d %d\n", r, s);
    r = us--; printf("%d %d\n", r, us);
    r = ++us; printf("%d %d\n", r, us);
    b++; b++; printf("%d ", b); b--; printf("%d ", b); b--; printf("%d\n", b);
    (uc) = 255; (uc)++; printf("%d\n", uc);
    for (uc = 250; uc; uc++) { r = uc; }
    printf("%d\n", r);
    double d = 0.5; d++; ++d; double before = d--; printf("%.1f %.1f\n", before, d);
    const char *q = "abc"; q++; ++q; printf("%c", *q--); printf("%c\n", *q);
    long long wide = 2147483647; wide++; printf("%lld\n", wide);
    enum Small e = NINE; e++; ++e; r = e--; printf("%d %d\n", r, e);
}

static void memory(void) {
    int v[4] = { 1, 2, 3, 4 };
    struct Mixed m = { 255, 127, 32767, 65535, 1, 1.5f, 2.5, 1LL << 40, v, -100, 4000000000u, { 1, 2, 3, 127 } };
    struct Mixed *p = &m;
    int r;
    global_uc++; global_sc--; printf("%d %d\n", global_uc, global_sc);
    r = p->uc++; printf("%d %d\n", r, m.uc);
    r = ++p->sc; printf("%d %d\n", r, m.sc);
    r = m.s++; printf("%d %d\n", r, m.s);
    r = ++m.us; printf("%d %d\n", r, m.us);
    m.b++; r = m.b--; printf("%d %d\n", r, m.b);
    float f0 = m.f++; double d0 = --m.d; printf("%.1f %.1f %.1f %.1f\n", f0, m.f, d0, m.d);
    m.l++; printf("%lld\n", m.l);
    r = *m.p++; printf("%d %d\n", r, *m.p);
    r = ++m.arr[3]; printf("%d %d\n", r, m.arr[3]);
}

static void shifts(void) {
    struct Mixed m = { 0 };
    global_i >>= 2u; printf("%d\n", global_i);
    m.i = -100; m.i >>= 3; printf("%d ", m.i); m.i >>= 1ULL; printf("%d\n", m.i);
    m.u = 4000000000u; m.u >>= 3; printf("%u\n", m.u);
    m.l = -5; m.l >>= 1; printf("%lld ", m.l); m.l <<= 3u; printf("%lld\n", m.l);
    m.sc = -128; m.sc >>= 2u; printf("%d\n", m.sc);
    m.uc = 0xF0; m.uc <<= 1; printf("%d\n", m.uc);
    m.s = -1; m.s >>= 15ull; printf("%d\n", m.s);
    unsigned top = 0x80000000u; top >>= (int)31; printf("%u\n", top);
    long long wide = -1024; wide >>= 4u; printf("%lld\n", wide);
    int left = 1; left <<= 4LL; printf("%d\n", left);
}

static void bits(void) {
    struct Bits f = { 31, 31, 7, 1, (1LL << 39) - 2 };
    int r = f.a++; printf("%d %d\n", r, f.a);
    r = f.c++; printf("%d %d\n", r, f.c);
    f.f++; printf("%d ", f.f); f.f--; printf("%d ", f.f); f.f--; printf("%d\n", f.f);
    f.w++; printf("%lld\n", (long long)f.w);
    f.b = -20; f.b >>= 2u; printf("%d\n", f.b);
    f.a = 30; f.a >>= 1; printf("%d\n", f.a);
    f.w = -4096; f.w >>= 4u; printf("%lld\n", (long long)f.w);
}

int main(void) { locals(); memory(); shifts(); bits(); return 0; }
