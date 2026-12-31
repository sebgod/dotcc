/* The functions and the object with the names of the tags. */
#include "tags.h"

int both = 33;

static enum color color(int x) { return x == ON ? GREEN : RED; }
static enum color (*const table[])(int) = { color };

int shade(void) { return color(OFF) * 100 + color(ON) * 10 + table[0](ON); }

int triple(void)
{
    struct triple t = { { 1, 2, 3 } };
    union both b = { { 4, 5 } };
    return t.a[BLUE] * 10 + b.a[GREEN];
}
