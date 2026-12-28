// GNU `__attribute__((...))` in every position gcc takes it. `U` is one that changes
// nothing, so each form prints what it prints without the attribute.
#include <stdio.h>

#define U __attribute__((unused))

void die(void) U;
void die(void) {}

// init-declarators, pointers and parenthesized declarators
int x U = 3, y U, U z = 4;
int *U p;
int *U const q = 0;
void (U *fp)(int);
int (U pn) = 5;

static int twice(int v) { return 2 * v; }

// parameters
static int params(int a U, U int c, int U, int (*cb)(int) U, char *U s, int arr[] U) {
    return a + c + cb(a) + s[0] + arr[0];
}
int abstract1(int U *, int *U);
int abstract1(int *a, int *b) { return *a + *b; }

// tag heads, references, tails
struct U S { int m; };
union U X { int i; char c; };
enum U E { E0 U, E1 U = 4 };
struct U S *sp;
typedef struct { int k; } U Tail;
struct { int w; } U v U = {1};

// members
struct M {
    int a U, b U;
    U int c;
    int d:3 U, :2 U;
    struct { int q; } U;
};

typedef int I U;
extern int e U;
int e = 9;

__attribute__(())
static int empty_list(void) { return 0; }

static int pick(int k) {
    int r = 0;
    switch (k) {
    case 0:
        r += 1;
        __attribute__((fallthrough));
    case 1:
        r += 10;
        break;
    default:
        r = -1;
    }
    return r;
}

int main(void) {
    int local U = 1;
    static int counter U = 2;
    for (int i U = 0; i < 3; i++) { counter += i; }

    int v2 = 0;
    goto l1;
l1: U;
    goto l2;
l2: U v2++;
    goto l3;
l3: U int decl_after_label = 6;

    I typed = (I U)7;
    Tail t = {8};
    union X un;
    un.i = 65;
    enum E en = E1;
    struct S s = {11};
    sp = &s;
    struct M m = { 1, 2, 3, 2, { 5 } };
    int arr[1] = {100};
    int one = 1, two = 2;

    printf("%d %d %d %d\n", x, y, z, pn);
    printf("%d\n", params(1, 2, 0, twice, "a", arr));
    printf("%d\n", abstract1(&one, &two));
    printf("%d %d %d %d\n", sp->m, un.i, (int)en + E0, t.k);
    printf("%d %d %d %d %d %d\n", v.w, m.a, m.b, m.c, m.d, m.q);
    printf("%d %d %d\n", typed, e, (int)(sizeof(int U) == sizeof(int)));
    printf("%d %d %d\n", local, counter, v2 + decl_after_label);
    printf("%d %d %d\n", pick(0), pick(1), empty_list());
    printf("%d\n", q == 0 && p == 0 && fp == 0);
    return 0;
}
