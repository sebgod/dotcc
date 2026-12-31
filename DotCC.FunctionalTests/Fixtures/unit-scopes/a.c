enum { SCALE = 3 };
typedef unsigned char narrow;
static int id(void) { return 100; }
#include "each.h"

/* `thing` is something else in every unit. */
static int thing(int x) { return x + 1; }

/* A static object, then an extern declaration of it: still this unit's. */
static int hidden = 7;
extern int hidden;

/* Three declarations of one array. */
static int squares[4];
static int first_square(void) { return squares[1]; }
static int squares[4] = { 0, 1, 4, 9 };

static struct link ring[2] = { { &ring[1], 1 }, { &ring[0], 2 } };

int a_report(int *out)
{
    extern int hidden;
    next_count(); next_count(); calls();
    out[0] = next_count();
    out[1] = calls();
    out[2] = scaled(5);
    out[3] = narrowed(300);
    out[4] = own();
    out[5] = weigh(2) + factorial(4) + even(10);
    out[6] = thing(hidden);
    out[7] = first_square() + squares[3];
    out[8] = ring[0].next->value;
    total += out[0];
    return 9;
}

/* Only the address of this pointer leaves the unit. */
char **label_slot(void) { return &label; }
