// The address of a member through a pointer is the pointer plus an offset that the compiler puts in (GH #682). It has to be where the
// member of the object is, whatever stands before it: each field here follows a `char`, and is named both ways.
#include <complex.h>
#include <setjmp.h>
#include <stddef.h>
#include <stdio.h>
#include <threads.h>
#include <time.h>
#include <wchar.h>

enum e { A, B };
struct in { char c; short s; };
union u { char c; double d; };
struct bits { unsigned a : 3, b : 30; char c; unsigned long long d : 40; short e : 4, f : 13; char g; };
typedef int row[3];
#pragma pack(push, 2)
struct pack2 { char a; int b; char c; double d; struct in e; char f; long long g[2]; char h; };
#pragma pack(pop)
struct __attribute__((packed)) packed { char a; int b; char c; double d; struct in e; char f; };
struct aligned { char a; int b __attribute__((aligned(16))); char c; struct packed p; char d; };

#define FIELDS(F) \
    F(_Bool, a) F(short, b) F(int, c) F(long, d) F(long long, e) F(float, f) F(double, g) F(long double, h) F(_Float128, i) \
    F(__int128, j) F(double _Complex, k) F(enum e, l) F(struct in, m) F(union u, n) F(int *, o) F(row, p) F(wchar_t, q) \
    F(_Atomic int, r) F(_Atomic long, s) F(volatile int, t) F(struct bits, u) F(struct pack2, v) F(struct packed, w) \
    F(struct aligned, x) F(struct tm, y) F(mtx_t, z) F(time_t, aa) F(const char *, ab)
#define ARRAYS(F) \
    F(_Bool, ba, [3]) F(int, bb, [2][3]) F(struct in, bc, [3]) F(int *, bd, [2]) F(enum e, be, [2]) F(union u, bf, [2]) \
    F(double _Complex, bg, [2]) F(_Float128, bh, [2]) F(__int128, bi, [2]) F(unsigned char, bj, [5]) F(struct pack2, bk, [2])

#define DECLARE(T, n) char before_##n; T n;
#define DECLARE_ARRAY(T, n, d) char before_##n; T n d;
struct all { FIELDS(DECLARE) ARRAYS(DECLARE_ARRAY) char last; };

#define CHECK(T, n) same += (char *)&o.n == (char *)&p->n && (char *)&o.before_##n == &p->before_##n; count++;
#define CHECK_ARRAY(T, n, d) same += (char *)o.n == (char *)p->n && (char *)&o.n == (char *)&p->n && (char *)&o.before_##n == &p->before_##n; count++;
#define CHECK_IN(f) same += (char *)&o.f == (char *)&p->f; count++;

// An offset with a subscript in it is a constant as well, which MSVC has only for members.
enum { ELEMENT = (size_t)&((struct all *)0)->bb[1][2] - (size_t)((struct all *)0)->bb };
_Static_assert((char *)&((struct all *)0)->last - (char *)0 == offsetof(struct all, last), "the distance of two null pointers");
static char sized[(size_t)&((struct bits *)0)->g + 1];

int main(void) {
    struct all o, *p = &o;
    int same = 0, count = 0;
    FIELDS(CHECK)
    ARRAYS(CHECK_ARRAY)
    CHECK_IN(last) CHECK_IN(m.s) CHECK_IN(u.c) CHECK_IN(u.g) CHECK_IN(v.b) CHECK_IN(v.d) CHECK_IN(v.e.s) CHECK_IN(v.g[1]) CHECK_IN(v.h)
    CHECK_IN(w.b) CHECK_IN(w.d) CHECK_IN(w.e.s) CHECK_IN(x.b) CHECK_IN(x.p.d) CHECK_IN(x.d) CHECK_IN(y.tm_year) CHECK_IN(bb[1][2]) CHECK_IN(bk[1].g[1])
    printf("%d fields, %d at the same place\n", count, same);
    printf("%d %d\n", (int)ELEMENT, sizeof sized == offsetof(struct bits, g) + 1);
    return 0;
}
