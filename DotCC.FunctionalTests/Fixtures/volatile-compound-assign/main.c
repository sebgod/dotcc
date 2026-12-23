#include <stdio.h>

/* A compound assignment (and ++/--) to a volatile object is one read, the operation in
   the common type, and one store of the converted result, with the lvalue evaluated once. */

static volatile int vol[4] = { 100, 200, 300, 400 };

int main(void) {
    volatile int q = 10; q /= 0x100000002LL;
    volatile int i = 10; i *= 1.5;
    volatile float f = 3.0f; f *= 0.1;
    volatile unsigned long long v = 5; int m = -2; v += m;
    printf("%d %d %.9g %llu\n", q, i, f, v);
    volatile unsigned char c = 254; c++; printf("%d ", c); c--; printf("%d ", c);
    volatile signed char s = -128; ++s; printf("%d ", s); s /= 3LL; printf("%d\n", s);

    int k = 0; vol[k++] += 5; vol[k++]++; --vol[k++]; vol[k++] /= 0.5;
    printf("%d %d %d %d %d\n", k, vol[0], vol[1], vol[2], vol[3]);
    volatile int *p = vol; *p++ *= 2; (*p++)--;
    printf("%d %d %d\n", (int)(p - vol), vol[0], vol[1]);
    int plain[3] = { 1, 2, 3 }; int *volatile w = plain; w += 2; w--; w -= 1; ++w;
    printf("%d\n", *w);
    return 0;
}
