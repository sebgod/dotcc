#include "tables.h"

int primes[4] = { 2, 3, 5, 7 };
long grid[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } };
static int rows[2][4] = { { 10, 11, 12, 13 }, { 20, 21, 22, 23 } };

int (*row(int n))[4] { return &rows[n]; }

/* Here the size is known, by the definition above. */
long total(void) {
    long sum = 0;
    for (unsigned i = 0; i < sizeof grid / sizeof grid[0]; i++)
        for (unsigned k = 0; k < sizeof grid[0] / sizeof grid[0][0]; k++) sum += grid[i][k];
    return sum + (long)(sizeof *row(0) / sizeof(int));
}

int tables_limit(void) { return limit; }
int tables_steps(void) { return steps[0] + steps[1]; }
