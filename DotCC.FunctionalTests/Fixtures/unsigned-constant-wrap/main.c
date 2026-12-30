/* Unsigned constant arithmetic wraps (C11 6.2.5p9), where C# refuses a constant that overflows (GH #391).
 * The 64-bit parts are unsigned long long, so that MSVC's 32-bit long checks them too. */
#include <stdio.h>

static void show(unsigned long long v) { printf("%llu\n", v); }

int main(void) {
    show(~0u / 2 * 3);
    show(-1u / 2 * 3);
    show(0u - (~0u / 2 * 3));
    show(~0ull / 2 * 3);
    show(18446744073709551615ull / 2 * 3);
    show(18446744073709551615ull * 18446744073709551615ull);
    show(9223372036854775808ull + 9223372036854775808ull);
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

    unsigned char c = 200;
    c /= ~0u / 2 * 3 + 5u;
    show(c);
    return 0;
}
