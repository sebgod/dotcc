/* An enum with a fixed underlying type (C23 6.7.2.2) is that type in arithmetic: a narrow one is promoted, a wide or an
   unsigned one makes its mix wide or unsigned (GH #387). */
#include <stdio.h>

enum small : unsigned char { S1 = 1, S200 = 200 };
enum wide : long long { W1 = 1, WBIG = 5000000000LL };
enum un : unsigned { U0, U1, UMAX = 4294967295u };

int main(void)
{
    enum small s = S200;
    enum wide w = WBIG;
    enum un u = UMAX;
    double d = 0.25;
    int i = -1;
    printf("%d %d\n", s + s, s * 2);
    printf("%lld %lld\n", w + 1, w * 2);
    printf("%u %u\n", u, u + 1);
    printf("%.2f %.2f %.2f\n", s * d, w * d, u * d);
    printf("%d %d %d\n", i < s, i < w, i < u);
    printf("%lld\n", (long long)u + 1);
    printf("%lld\n", w + s);
    printf("%lld %lld\n", w << 1, w >> 1);
    printf("%d %d\n", ~s, -s);
    printf("%u\n", u >> 1);
    printf("%lld\n", -w);
    printf("%zu %zu %zu %zu %zu\n", sizeof s, sizeof w, sizeof(s + s), sizeof(w + s), sizeof(+s));
    s += 100;
    printf("%d\n", s);
    w /= 3;
    printf("%lld\n", w);
    u += 2;
    printf("%u\n", u);
    u = UMAX;
    double x = u;
    printf("%.1f\n", x);
    w *= 0.5;
    printf("%lld\n", w);
    long long sum = 0;
    sum += u;
    sum -= w;
    printf("%lld\n", sum);
    printf("%d\n", UMAX > 0);
    printf("%lld\n", 1 ? w : s);
    return 0;
}
