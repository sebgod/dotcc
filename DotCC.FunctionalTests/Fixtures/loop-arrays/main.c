/* An array declared in a loop has one place in the function's frame, however often its declaration is reached: a long
   loop takes no more stack than a short one, and an initializer stores its values, the zeros that fill it up included,
   on every pass (GH #455). So does an array compound literal, wherever a value may stand. */
#include <stdio.h>
enum E { A, B, C };
struct P { int x, y; const char *n; };
static int one(int v) { return v + 1; }
static int two(int v) { return v + 2; }
static int add(int *p, int n) { int t = 0; for (int i = 0; i < n; i++) t += p[i]; p[0] = 99; return t; }

/* Each of these takes far more than any stack has, if every pass takes its own. */
static void long_loops(void) {
    long long t = 0;
    for (int i = 0; i < 300000; i++) { int a[64]; a[i & 63] = i; t += a[i & 63]; }
    printf("%lld\n", t);
    for (int i = 0; i < 300000; i++) t += add((int[32]){ i, 2 }, 32);
    printf("%lld\n", t);
    int n = 0;
again:;
    { int a[64] = { n, 1 }; a[7]++; t += a[0] + a[1] + a[7]; }
    if (++n < 300000) goto again;
    printf("%lld\n", t);
}

static void every_pass(void) {
    for (int i = 0; i < 3; i++) {
        int a[6] = { i, one(i), [4] = 9 };
        char s[8] = "ab", t[] = "xyz";
        const char *names[3] = { "p", i ? "q" : 0 };
        int (*f[3])(int) = { one, &two };
        struct P ps[2] = { { i, 2, "n" } };
        double d[3] = { 1.5, i };
        _Bool b[3] = { i, 7 };
        enum E e[2] = { B, C };
        int m[2][3] = { { 1, 2 }, { i } };
        int *ptrs[2] = { a, &a[1] };
        printf("%d %d %d %d %d %d|%s %d %s %d|", a[0], a[1], a[2], a[3], a[4], a[5], s, s[7], t, (int)sizeof t);
        printf("%s %d %d|%d %d %d|", names[0], names[1] == 0, names[2] == 0, f[0](i), f[1](i), f[2] == 0);
        printf("%d %d %s %d %d|%g %g %g|", ps[0].x, ps[0].y, ps[0].n, ps[1].x, ps[1].n == 0, d[0], d[1], d[2]);
        printf("%d %d %d|%d %d|%d %d %d|%d %d\n", b[0], b[1], b[2], e[0], e[1], m[0][1], m[0][2], m[1][2], *ptrs[0], *ptrs[1]);
        a[0] = a[2] = a[3] = a[5] = 55; s[7] = 'z'; s[0] = t[0] = 'Q'; names[2] = "dirty"; f[2] = one;
        ps[1].x = 5; ps[1].n = "dirty"; d[2] = 9; b[2] = 1; m[0][2] = m[1][2] = 8;
    }
}

static void anywhere(void) {
    int i = 0, n = 0;
    while (add((int[]){ i, 2, 3 }, 3) < 10) { i++; n++; }
    printf("%d %d\n", i, n);
    i = 0;
    do { n++; } while (add((int[4]){ i++, 1 }, 4) < 7);
    printf("%d %d\n", i, n);
    for (i = 0; add((int[]){ i, i }, 2) < 8; i += add((int[]){ 1 }, 1)) n++;
    printf("%d %d\n", i, n);
    int r = n > 3 ? add((int[]){ i++, 6 }, 1) : add((int[]){ 1, 2 }, 2);
    printf("%d %d\n", r, i);
    r = n < 3 && add((int[]){ i++, 1 }, 2);
    printf("%d %d\n", r, i);
    int *rows[] = { (int[]){ 1, 2 }, (int[]){ i, 4 } };
    printf("%d %d %d %d\n", rows[0][0], rows[0][1], rows[1][0], rows[1][1]);
    for (int *p = (int[]){ 5, 6, 0 }; *p; p++) printf("%d ", *p);
    printf("\n");
}

/* Every call has arrays of its own. */
static int walk(int d) {
    int t = 0;
    for (int i = 0; i < 3; i++) {
        int mine[4] = { d, i };
        if (d > 0) t += walk(d - 1);
        t += mine[0] * 10 + mine[1] + mine[2];
        mine[2] = 100;
    }
    return t;
}

/* The initializer runs where the declaration stands, also when a goto enters its block past it. */
static int enter(int i, int past) {
    int t = 0;
    if (past) goto inside;
    if (i) { i = 5; int a[2] = { i, 7 }; t += a[0] + a[1]; inside: t += 100; }
    return t;
}

int main(void) {
    long_loops();
    every_pass();
    anywhere();
    printf("%d\n", walk(4));
    printf("%d %d %d\n", enter(1, 0), enter(0, 0), enter(1, 1));
    return 0;
}
