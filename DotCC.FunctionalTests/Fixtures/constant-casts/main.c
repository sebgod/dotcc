/* A cast in an integer constant expression converts as it does anywhere else (C11 6.6p6, 6.3.1): an integer
   wraps to the type, _Bool is whether the value is not 0, and a unary operator promotes its operand (GH #394). */
#include <stdio.h>

enum { A = (char)300, B = (_Bool)5, C = (_Bool)0.5, D = (unsigned char)300, E = (signed char)200, F = (short)70000 };
enum { G = (_Bool)0, H = (int)3.9, I = (unsigned char)200.5, J = (signed char)-3.7, K = (unsigned short)-1, L = (_Bool)256 };
enum { M = ~(unsigned char)0, N = -(unsigned char)1, O = !(char)256, P = (char)256 ? 1 : 2, Q = (_Bool)2 + (_Bool)3 };
enum { R = (long long)-1u == 4294967295LL, S = (long long)~0u == 4294967295LL, T = -(_Bool)5 };

struct Z { unsigned w : (char)259; };
static int arr[(char)260];
static int table[] = { [(char)257] = 5 };
static char c = (char)300;
static _Bool b = (_Bool)5;
static int i = (char)300;
static double d = (char)300;
_Static_assert((char)300 == 44, "wraps");
_Static_assert((_Bool)5 == 1, "is 0 or 1");

static int which(int v) {
    switch (v) {
        case (char)300: return 1;
        case (unsigned char)299: return 2;
        case (short)70000: return 3;
        case ~(unsigned char)0: return 4;
        default: return 5;
    }
}

int main(void) {
    struct Z z;
    char local = (char)300;
    printf("%d %d %d %d %d %d\n", A, B, C, D, E, F);
    printf("%d %d %d %d %d %d\n", G, H, I, J, K, L);
    printf("%d %d %d %d %d\n", M, N, O, P, Q);
    printf("%d %d %d\n", R, S, T);
    z.w = 15;
    printf("%d %d %d %d\n", (int)z.w, (int)(sizeof arr / sizeof *arr), (int)(sizeof table / sizeof *table), table[1]);
    printf("%d %d %d %d %d\n", which(44), which(43), which(4464), which(-1), which(300));
    printf("%d %d %d %g %d\n", c, b, i, d, local + (_Bool)5);
    return 0;
}
