// What is assigned, initializes something, is passed or returned converts to the type it gets there, without a cast where C has the
// conversion (C11 6.5.16.1). GH #680: dotcc did not check that, and now that it does, this is what has to be taken, with its values.
#include <stddef.h>
#include <stdio.h>
#include <string.h>

enum color { RED, GREEN, BLUE };
struct pair { int a, b; };
struct list { struct list *next; int value; };
typedef int row[3];

static int numbers[4] = { 1, 2, 3, 4 }, matrix[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } };
static struct pair given = { 7, 8 };

static int twice(int x) { return 2 * x; }
static int sum(int a, double b) { return a + (int)(2 * b); }
static int constant(const int x) { return x + 1; }
static void *memory(void) { return numbers; }
static int *first(void *p) { return p; }
static const void *view(int *p) { return p; }
static _Bool some(const char *s) { return s; }
static struct pair swapped(struct pair p) { struct pair r = { p.b, p.a }; return r; }
static double half(int x) { return x; }
static int whole(double x) { return x; }

// Each null pointer constant (6.3.2.3p3), and a function from a `void *`, which GNU C and MSVC have.
static int *nulls[6] = { 0, 0L, '\0', 1 - 1, RED, NULL };
static int (*no_function)(int) = 0;
static int *at_third = &numbers[2], *in_row = matrix[1];
static row *rows = matrix;
static void *any = twice;

// A function that returns nothing may return the call of another.
static int calls;
static void count(void) { calls++; }
static void count_if(int x) { if (x) return count(); return (void)x; }

// Before C23 `()` leaves open what a function takes, and the arguments are passed promoted (6.5.2.2p6).
static int call_open(int (*f)(), char c, float x) { return f(c, x); }
static int call_none(int (*f)()) { return f(); }
static int seven(void) { return 7; }
struct ops { const char *name; int (*run)(); };
static struct ops table[2] = { { "twice", twice }, { "sum", sum } };

int main(void) {
    int count_null = 0;
    for (int i = 0; i < 6; i++) { count_null += nulls[i] == 0; }
    printf("%d %d %d %d %d\n", count_null, no_function == 0, *at_third, in_row[1], rows[1][2]);

    int *p = memory();
    void *v = p;
    const int *cp = p;
    const void *cv = view(p);
    int (*f)(int) = any;
    printf("%d %d %d %d %d\n", first(v)[1], v == p, cp[2], cv == v, f(21));

    _Bool b = p, c = nulls[0], d = twice, e = 0.25;
    b = b && some("text") && !some(0);
    printf("%d %d %d %d\n", b, c, d, e);

    char small = 300 - 256;
    unsigned u = -1;
    float g = 0.1;
    enum color color = 2;
    int from_enum = color, from_real = -3.9;
    printf("%d %d %d %d %d %g %d\n", small, u > 5, g == 0.1f, from_enum, from_real, half(5), whole(2.9));
    printf("%g %d\n", half(7.9), whole(from_real));

    struct pair x = given, y[2] = { given, { 1, 2 } }, *at = &x;
    struct { struct pair in; int after; } nested = { given, 3 }, flat = { 1, 2, 3 };
    x = swapped(*at);
    printf("%d %d %d %d %d %d %d %d\n", x.a, x.b, y[0].b, y[1].b, nested.in.a, nested.after, flat.in.b, flat.after);

    struct list last = { NULL, 2 }, head = { &last, 1 };
    int total = 0;
    for (struct list *l = &head; l; l = l->next) { total += l->value; }
    printf("%d\n", total);

    // What a parameter is qualified with is its own business, and an array of unknown size goes with each.
    int (*k)(int) = constant;
    int (*open)[] = &numbers;
    printf("%d %d\n", k(1), (*open)[3]);

    printf("%d %d %d\n", call_open(sum, 2, 1.5f), call_none(seven), table[0].run(4) + table[1].run(1, 2.5));
    count_if(1); count_if(0);
    printf("%d\n", calls);

    const char *words[] = { "one", "three", 0 };
    size_t length = 0;
    for (const char **w = words; *w; w++) { length += strlen(*w); }
    printf("%d %d %d\n", (int)length, *(int *){ p }, (int){ 2.5 });
    return 0;
}
