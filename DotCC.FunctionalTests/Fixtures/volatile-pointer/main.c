#include <stdio.h>

/* Phase V2: pointer-to-volatile. `volatile int *p` — the POINTEE is volatile, so
 * `*p` and `p[i]` fence (Volatile.Read / Volatile.Write); the pointer object itself
 * is plain. Covers a local volatile pointer, a `volatile T *` function parameter
 * (the MMIO idiom), and the subscript form. Single-threaded the values are
 * deterministic — the point is the emitted C# routes every pointee access through
 * the Volatile API. */

static void poke(volatile int *reg, int v) {
    *reg = v;            /* fence through a volatile-pointer parameter */
}

/* `int *volatile p`: the POINTER is volatile, and not what it points to. */
static int cells[4] = {1, 2, 3, 4};
static int *volatile at = cells;
static int say(int n) { return n * 11; }
static int (*volatile call)(int) = say;
struct cursor { const char *volatile text; int *volatile *where; };

static void pointers(void) {
    int *volatile p = cells, *plain;
    int *const volatile fixed = cells + 3;
    struct cursor c = {"abc", &p};
    p++;
    plain = p = p + 1;
    *c.where += 1;
    ++*p;
    at += 2;
    *at *= 5;
    printf("%d %d %d %d %d", *plain, *p, *fixed, (int)(at - cells), cells[2]);
    while (*c.text) { putchar(*c.text++); }
    printf(" %d", call(3));
    call = 0;
    printf(" %d %d\n", call == 0, *(at = &cells[1]));
}

int main(void) {
    int mem[4] = {0, 0, 0, 0};
    volatile int *p = mem;
    *p = 10;             /* Volatile.Write(ref *p) */
    p[1] = 20;           /* Volatile.Write(ref p[1]) */
    poke(&mem[2], 30);
    p[3] = p[0] + p[1] + mem[2];   /* the pointee reads fence */
    printf("%d %d %d %d\n", p[0], p[1], p[2], p[3]);
    pointers();
    return 0;
}
