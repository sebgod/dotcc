// Operands of two kinds at one operator (GH #672), where one is complex or the operation is GNU C's. Every printf argument is a plain
// value, since C does not say in which order they are evaluated.
#include <complex.h>
#include <stdio.h>

enum color { RED = -1, GREEN, BLUE = 5 };

static int twice(int x) { return 2 * x; }
static int calls;
static int count(void) { return ++calls; }
static void note(void) { calls += 10; }

static void show(const char *what, double _Complex z) { printf("%s: %g %g\n", what, creal(z), cimag(z)); }

// Beside a complex number every other one is complex.
static void mixed(int yes)
{
    double _Complex z = 1.5 + 2 * I;
    enum color color = BLUE;
    _Bool flag = 1;
    unsigned char small = 200;
    show("enum", z + color);
    show("flag", flag - z);
    show("cast", (double _Complex)color);
    show("complex arm", yes ? z : 3);
    show("integer arm", yes ? 3 : z);
    show("enum arm", yes ? color : z);
    show("flag arm", !yes ? z : flag);
    printf("equal: %d %d %d\n", z == color, z != flag, (z - 2 * I) * 2 == 3);
    printf("tested: %d %d %d %d\n", !z, z && yes, !(z - z) || yes, z ? 1 : 2);
    show("small", z * small);
}

// GNU C's `~` is the conjugate of a complex number.
static void operators(void)
{
    double _Complex z = 3 + 4 * I;
    enum color color = BLUE;
    z += color; show("+= enum", z);
    z /= color; show("/= enum", z);
    show("conjugate", ~z);
    show("conjugate of a sum", ~(z + I));
}

// A conditional with one arm that has no value has none, and one between a pointer to `void` and a function is the former.
static void arms(int yes)
{
    const void *v = &calls;
    const void *function = yes ? twice : v, *object = yes ? v : twice;
    yes ? note() : count();
    yes ? count() : note();
    printf("arms: %d, %d %d\n", calls, object == v, function != v);
}

int main(int argc, char **argv)
{
    (void)argv;
    mixed(argc);
    operators();
    arms(argc);
    return 0;
}
