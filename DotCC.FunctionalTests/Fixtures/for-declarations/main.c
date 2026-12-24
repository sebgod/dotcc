/* The first clause of a for may declare whatever a block may: arrays, and variables of different types (GH #463). Their
   scope is the loop, and each execution of the statement makes them anew. */
#include <stdio.h>
struct P { int x, y; };
static int inc(int v) { return v + 1; }

static void kinds(void) {
    for (int b[3] = { 4, 5 }, i = 0; i < 3; i++) printf("%d ", b[i]);
    for (char *s = "ab", c = 'x'; *s; s++) printf("%c%c ", *s, c);
    for (int a[2] = { 0, 3 }; a[0] < a[1]; a[0]++) printf("%d ", a[0]);
    for (int i = 1, b[2] = { i, i + 1 }, j = b[1]; j < 4; j++, b[0]++) printf("%d%d%d ", i, b[0], j);
    for (struct P p = { 1, 2 }, *q = &p, a[2] = { { 3, 4 } }; q->x < 3; q->x++) printf("%d%d%d%d ", p.x, q->y, a[0].y, a[1].x);
    for (int (*f)(int) = inc, i = 0; i < 3; i = f(i)) printf("%d ", i);
    for (long n = 0, *a[2] = { &n, 0 }; *a[0] < 2; ++*a[0]) printf("%ld ", n);
    printf("\n");
}

static void scopes(void) {
    int i = 9;
    const char *b = "outer";
    for (int b[2] = { 1, 2 }, i = 0; i < 2; i++) printf("%d ", b[i]);
    for (int b[2] = { 3, 4 }, i = 0; i < 2; i++) printf("%d ", b[i]);
    printf("%d %s ", i, b);
    for (int i = 0, *p = &i; i < 2; ++*p) printf("%d ", i);
    printf("%d\n", i);
}

static void places(int n) {
    if (n) for (int b[2] = { 1, 2 }, i = 0; i < 2; i++) printf("%d ", b[i]); else printf("none ");
    while (n--) for (char *s = "xy", c = '-'; *s; s++) printf("%c%c", *s, c);
    for (int k = 0; k < 3; k++) switch (k) {
    case 0: for (int b[2] = { 5, 6 }, i = 0; i < 2; i++) printf(" %d", b[i]); break;
    default: for (short s = 1, *q = &s; *q < 3; ++s) printf(" s%d", s);
    }
    n = 0;
again:
    for (int b[2] = { n, 2 }, i = 0; i < 2; i++) { printf(" %d", b[i]); b[i] = 50; }
    if (++n < 2) goto again;
    printf("\n");
}

static void jumps(void) {
    for (int b[5] = { 1, 2, 3, 4, 5 }, i = 0; i < 5; i++) { if (b[i] == 2) continue; if (b[i] == 4) break; printf("%d ", b[i]); }
    for (int b[3] = { 1, 2, 3 }, i = 0;; i++) { if (i == 3) goto out; if (i == 1) continue; printf("%d ", b[i]); }
out:
    printf("\n");
}

/* As anywhere in a loop, the array has one place in the frame (GH #455). */
static void long_loop(void) {
    long long t = 0;
    for (int k = 0; k < 200000; k++) for (int a[64] = { k }, i = 0; i < 2; i++) { t += a[0] + a[i]; a[i] = 7; }
    printf("%lld\n", t);
}

int main(void) { kinds(); scopes(); places(2); places(0); jumps(); long_loop(); return 0; }
