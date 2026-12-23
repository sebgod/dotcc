#include <stdio.h>
#include <stdatomic.h>

/* Every compound assignment works on an atomic object: one atomic read-modify-write
   (C11 6.5.16.2p3) of the value computed in the common type. */

static _Atomic int g = 7;
static int calls;
static int three(void) { calls++; return 3; }

int main(void) {
    g *= three(); printf("%d %d\n", g, calls);
    g /= 4LL; printf("%d ", g); g %= 3; printf("%d ", g);
    g |= 8L; printf("%d ", g); int r = (g *= 2); printf("%d\n", r);
    _Atomic int i = -7; i /= 2u; printf("%d ", i);
    i = 9; i += 5LL; printf("%d\n", i);
    _Atomic unsigned char c = 250; c += 10; printf("%d ", c); c *= 100; printf("%d\n", c);
    _Atomic unsigned long long u = 5; int m = -2; u += m; printf("%llu ", u); u /= m; printf("%llu\n", u);
    return 0;
}
