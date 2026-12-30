/* Unsigned constant arithmetic wraps (C11 6.2.5p9), where C# refuses a constant that overflows (GH #391). */
#include <stdio.h>

static void show(unsigned long v) { printf("%lu\n", v); }

static void pick(unsigned long x) {
    switch (x) {
        case (unsigned long)(char *)(~0ul / 2 * 3): printf("product\n"); break;
        case (unsigned long)(char *)(unsigned long)(~0u >> 4): printf("shifted\n"); break;
        case (unsigned long)(char *)-1: printf("all ones\n"); break;
        default: printf("default\n"); break;
    }
}

int main(void) {
    show(~0u / 2 * 3);
    show(-1u / 2 * 3);
    show(0u - (~0u / 2 * 3));
    show(~0ul / 2 * 3);
    show(18446744073709551615ul / 2 * 3);
    show(18446744073709551615ul * 18446744073709551615ul);
    show(9223372036854775808ul + 9223372036854775808ul);
    show((1 ? ~0u : 0u) + 2u);
    show(!0 + ~0u);
    show(4000000000u + (0 ? 1u : 4000000000u));
    show((unsigned)3000000000.0 + 2000000000u);

    unsigned int x = 0;
    x += ~0u / 2 * 3;
    show(x);
    unsigned int one = 1;
    show(one * (~0u / 2 * 3));
    if (~0u / 2 * 3 > 5u) { printf("above\n"); }
    switch (x) {
        case ~0u / 2 * 3: printf("case\n"); break;
        default: printf("default\n"); break;
    }

    pick(9223372036854775805ul);
    pick(268435455ul);
    pick(18446744073709551615ul);
    pick(0ul);

    unsigned char c = 200;
    c /= ~0u / 2 * 3 + 5u;
    show(c);
    return 0;
}
