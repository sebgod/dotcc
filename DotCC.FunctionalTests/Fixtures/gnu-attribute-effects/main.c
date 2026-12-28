#include <stdio.h>

/* The priority on a prototype reaches the definition; a lower priority runs first. */
static void second(void) __attribute__((constructor(102)));
static void second(void) { printf("constructor 102\n"); }

/* No priority: after the constructors that have one. */
__attribute__((constructor)) static void last(void) { printf("constructor\n"); }

/* In the specifiers, spelled with underscores. */
static void __attribute__((__constructor__(101))) first(void) { printf("constructor 101\n"); }

__attribute__((deprecated("use shift"))) static int old_shift(int v);
static int old_shift(int v) { return v + 1; }

/* Attributes after a declarator apply to what it declares. */
static int checked(int v) __attribute__((warn_unused_result, noinline, pure));
static int checked(int v) { return v * 2; }

static int classify(int v)
{
    int n = 0;
    switch (v) {
    case 0:
        n += 1;
        __attribute__((fallthrough));
    case 1:
        n += 10;
        break;
    default:
        n = -1;
    }
    return n;
}

int main(void)
{
    int spare __attribute__((unused)) = 3;
    __attribute__((__unused__)) int other = 4;
    for (int i __attribute__((unused)) = 0; i < 1; i++) { }
    printf("main\n");
    printf("%d %d %d\n", classify(0), classify(1), classify(2));
    printf("%d %d\n", old_shift(4), checked(21));
    return 0;
}
