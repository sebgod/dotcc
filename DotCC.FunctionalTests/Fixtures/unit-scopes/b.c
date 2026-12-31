enum { SCALE = 5 };
typedef int narrow;
static int id(void) { return 200; }
#include "each.h"

static const char *thing = "text";
int hidden = 70;
static int squares = 6;
static struct link ring[1] = { { ring, 3 } };

/* Declared static, so it is, whatever its definition says. */
static int helper(int);

int b_report(int *out)
{
    out[0] = next_count();
    out[1] = calls();
    out[2] = scaled(5);
    out[3] = narrowed(300);
    out[4] = own();
    out[5] = weigh(1) + factorial(3) + odd(7);
    out[6] = thing[1] + hidden;
    out[7] = squares + table[1];
    out[8] = ring[0].next->value + helper(1);
    total += out[0];
    return 9;
}

int helper(int x) { return x + 40; }
