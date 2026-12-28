/* The controlling expression of a switch is promoted (C11 6.8.4.2p5), so one that is a truth value, a comparison, an &&
 * or a _Bool, is an int that is 0 or 1. */
#include <stdbool.h>
#include <stdio.h>

static int compare(int x) {
    switch (x > 3) {
        case 1: return 10;
        case 0: return 20;
    }
    return 0;
}

static int flag(bool b) {
    switch (b) {
        case true: return 1;
        default: return 2;
    }
}

static int both(int x, int y) {
    int n = 0;
    switch (x && y) {
        case 1: n += 100;
        case 0: n += 7;
    }
    return n;
}

int main(void) {
    printf("%d %d\n", compare(5), compare(1));
    printf("%d %d %d\n", flag(true), flag(false), flag(5));
    printf("%d %d\n", both(2, 3), both(2, 0));
    return 0;
}
