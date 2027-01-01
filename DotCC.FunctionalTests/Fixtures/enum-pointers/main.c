// An enum is carried by an integer type and compatible with it (C11 6.7.2.2p4), so a pointer to one goes where a pointer to the other
// is asked for, and a function that takes one for a function that takes the other. GH #686: the C# target did not compile these.
// gcc carries an enum with a negative enumerator by `int`, and any other by `unsigned int`.
#include <stdio.h>

enum e { M = -1, A, B, C };
enum p { PA, PB, PC };
typedef int (*unary)(int);
typedef enum e (*named)(enum e);

static enum e one = B, several[3] = { A, B, C };
static enum p other = PC;
static int number = 1, numbers[3] = { 0, 1, 2 };

// Static initializers, of objects, arrays and members.
static int *to_enum = &one, *to_array = several, *to_element = &several[2], *past_first = several + 1;
static enum e *to_number = &number, *to_numbers = numbers;
static unsigned *to_other = &other;
static int *list[3] = { &one, several, &several[2] };
struct holder { int *i; enum e *e; unsigned *u; int *list[2]; struct { int *in; } sub; };
static struct holder held = { &one, &number, &other, { &one, several }, { several } };
static struct holder designated = { .e = numbers, .list[1] = &several[1], .sub.in = several };

static int read(int *at) { return *at; }
static int read_enum(const enum e *at) { return *at; }
static unsigned read_unsigned(unsigned *at) { return *at; }
static int *int_at(int k) { if (k) { return &one; } return several; }
static enum e *enum_at(int k) { return k ? &number : numbers; }

static int twice(enum e x) { return 2 * x; }
static enum e next(int x) { return x + 1; }
static int plain(int x) { return x - 1; }
static int through(enum e *at) { return *at + 10; }
static void store(enum e *at, int value) { *at = value; }
static int apply(unary f, int value) { return f(value); }
static enum e apply_named(named f, enum e value) { return f(value); }
static unary pick(int k) { return k ? twice : plain; }
static unary table[3] = { twice, next, plain };
static struct { const char *name; unary f; named g; } operations[2] = { { "twice", twice, next }, { .g = twice, .name = "next", .f = &next } };
static int (*reader)(int *) = through;

int main(void) {
    printf("%d %d %d %d %d %d %u\n", *to_enum, *to_array, *to_element, *past_first, *to_number, to_numbers[2], *to_other);
    printf("%d %d %d\n", *list[0], *list[1], *list[2]);
    printf("%d %d %u %d %d %d\n", *held.i, *held.e, *held.u, *held.list[0], held.list[1][2], held.sub.in[1]);
    printf("%d %d %d\n", designated.e[2], *designated.list[1], designated.sub.in[2]);

    enum e x = B, a[3] = { A, B, C }, m[2][3] = { { A, B, C }, { C, B, A } }, *px = &x;
    enum p y = PB;
    int i = 5, *pi = &x, *pa = a, **ppi = &px;
    unsigned *pu = &y;
    printf("%d %d %d %u\n", *pi, pa[2], **ppi, *pu);
    printf("%d %d %d %d\n", read(&x), read(a + 1), read(m[1]), read(px));
    printf("%d %d %d %u\n", read_enum(&i), read_enum(numbers + 1), read_enum(pi), read_unsigned(&y));
    printf("%d %d %d %d\n", *int_at(1), *int_at(0), *enum_at(1), enum_at(0)[2]);
    pi = &a[1]; pa = m[1]; ppi = &px; *ppi = &x; pu = &other; px = &i;
    printf("%d %d %d %u %d\n", *pi, pa[0], **ppi, *pu, *px);
    struct holder h = { &x, &i, &y, { a, &a[1] }, { &x } }, k;
    k.i = a; k.e = &i; k.u = &y; k.list[1] = &x; k.sub.in = m[0]; k.list[0] = k.e;
    printf("%d %d %u %d %d %d\n", *h.i, *h.e, *h.u, h.list[0][2], *h.list[1], *h.sub.in);
    printf("%d %d %u %d %d %d\n", k.i[1], *k.e, *k.u, *k.list[1], k.sub.in[1], *k.list[0]);
    int *local[3] = { &x, a, [2] = m[1] }, (*row)[3] = m;
    printf("%d %d %d %d\n", *local[0], local[1][1], local[2][0], row[1][1]);
    printf("%d %d\n", *(int *[]){ &x, a }[0], *((struct holder){ .i = &a[2] }).i);
    printf("%d %d %d %d\n", *(i ? pi : &x), *(i ? &x : pi), *(0, &x), *(pi = &x));
    printf("%d %d %d\n", pi == &x, &x != pi, (int)((int *)&a[2] - (pa = a)));
    static int *kept = &one, *kept_array = several;
    printf("%d %d\n", *kept, kept_array[2]);
    for (int *w = a; w < (int *)a + 3; w++) { *w += 1; }
    printf("%d %d %d\n", a[0], a[1], a[2]);

    unary f = twice;
    named g = plain;
    printf("%d %d %d\n", f(3), g(3), (*f)(4));
    f = next; g = &twice;
    printf("%d %d %d %d\n", f(3), g(3), apply(twice, 5), apply_named(plain, B));
    printf("%d %d\n", pick(1)(6), pick(0)(6));
    for (int n = 0; n < 3; n++) { printf("%d ", table[n](n + 1)); }
    for (int n = 0; n < 2; n++) { printf("%s %d %d ", operations[n].name, operations[n].f(8), operations[n].g(8)); }
    printf("\n%d %d\n", reader(&i), reader(&x));
    void (*s)(int *, int) = store;
    s(&i, 9); s(&x, 0);
    printf("%d %d\n", i, x);
    f = i ? twice : next; g = f;
    printf("%d %d\n", f(2), g(5));
    f = (i, twice);
    printf("%d %d\n", f == twice, (unary)next == next);
    unary own[2] = { [1] = twice, [0] = next };
    printf("%d %d\n", own[0](1), own[1](1));
    return 0;
}
