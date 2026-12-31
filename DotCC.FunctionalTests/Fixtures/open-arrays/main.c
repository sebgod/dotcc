/* Arrays of unknown size (C11 6.2.5p22): an incomplete type, compatible with an array of any size (6.7.6.2p6), until a
   declaration says the size (6.2.7p4). A tentative definition that none completes has one element (6.9.2p5). GH #663. */
#include <stdio.h>
#include "tables.h"

static const int limit = 42;
static const int steps[2] = { 3, 4 };

int alone[];
struct point { int x, y; } points[];
long cells[][3];

/* Used before its size is known. */
int queue[];
static void put(int i, int value) { queue[i] = value; }
int queue[5];

char name[];
static int length(void) { int n = 0; while (name[n]) n++; return n; }
char name[] = "tentative";

#define SIZE(p) _Generic((p), int (*)[3]: 3, int (*)[4]: 4, int (*)[5]: 5, default: 0)

static int sum(int (*numbers)[4]) {
    int all = 0;
    for (int i = 0; i < 4; i++) all += (*numbers)[i];
    return all;
}

int main(void) {
    /* The other file's arrays: here their size is unknown, so their addresses fit any. */
    printf("%d %d\n", _Generic(&primes, int (*)[4]: 1, default: 0), _Generic(&primes, int (*)[9]: 1, default: 0));
    printf("%d %d\n", _Generic(&grid, long (*)[7][3]: 1, default: 0), _Generic(&grid, long (*)[7][4]: 1, default: 0));
    printf("%d %d %ld\n", sum(&primes), sum(row(1)), total());

    /* One element each. */
    alone[0] += 7;
    points[0].y = alone[0] * 2;
    cells[0][2] = 30;
    printf("%d %d %d %ld\n", alone[0], points->x, points->y, cells[0][0] + cells[0][2]);

    /* The size came later. */
    put(4, 44);
    printf("%d %d %d\n", SIZE(&queue), (int)(sizeof queue / sizeof queue[0]), queue[4]);
    printf("%d %d %s\n", length(), (int)sizeof name, name);

    {
        /* In a block the declaration may say more than the one outside. */
        extern int primes[4];
        printf("%d %d\n", SIZE(&primes), (int)(sizeof primes / sizeof primes[0]));
    }

    {
        /* The two arms of a conditional make one type too (6.5.15p6). */
        static int four[4] = { 1, 1, 1, 1 };
        volatile int yes = 1;
        printf("%d %d %d\n", (int)sizeof *(yes ? &primes : &four), SIZE(yes ? &four : &primes), (*(yes ? &primes : &four))[3]);
    }

    printf("%d %d, %d %d\n", limit, steps[0] + steps[1], tables_limit(), tables_steps());
    return 0;
}
