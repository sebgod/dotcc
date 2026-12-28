/* A constant of type float has float's precision while the compiler computes with it, too: 0.1f is not 0.1, and a sum of
 * floats is rounded to one. A literal is rounded once: EDGE lies a little above the middle between 1 and the next float,
 * and the double nearest to it is that middle, which would round to 1. */
#include <stdio.h>
#define EDGE 1.00000005960464477540f

_Static_assert(0.1f != 0.1, "0.1f is the float nearest to 0.1");
_Static_assert(16777216.0f + 1.0f == 16777216.0f, "a float has 24 bits");
_Static_assert(EDGE > 1.0f, "a float literal is rounded once");

static const int same = (0.1f == 0.1) ? 1 : 2;
static float edge = EDGE;
enum { LESS = 0.1f < 0.1 ? 1 : 2, THIRD = 1.0f / 3.0f == 1.0 / 3.0 ? 1 : 2 };

int main(void) {
    int a[0.1f == 0.1 ? 1 : 3];
    float x = 0.1f, y = EDGE;
    printf("%d %d %d %d\n", same, LESS, THIRD, (int)(sizeof a / sizeof a[0]));
    printf("%d %d\n", x == 0.1f, x == 0.1);
    printf("%d %d %d\n", edge > 1.0f, y > 1.0f, (float)1.00000005960464477540 > 1.0f);
    return 0;
}
