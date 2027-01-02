/* Pointers to variadic functions that the program defines (GH #462). */
#include <stdarg.h>
#include <stddef.h>
#include <stdio.h>

/* The sum of n variadic ints. */
static int sum(int n, ...)
{
    va_list ap;
    int total = 0;
    va_start(ap, n);
    for (int i = 0; i < n; i++) { total += va_arg(ap, int); }
    va_end(ap);
    return total;
}

/* The product of n variadic ints. */
static int product(int n, ...)
{
    va_list ap;
    int total = 1;
    va_start(ap, n);
    for (int i = 0; i < n; i++) { total *= va_arg(ap, int); }
    va_end(ap);
    return total;
}

static int twice(int x) { return 2 * x; }

/* Prints one variadic argument for each letter of kinds. */
static void show(const char *kinds, ...)
{
    va_list ap;
    va_start(ap, kinds);
    for (const char *k = kinds; *k; k++) {
        switch (*k) {
        case 'i': printf(" %d", va_arg(ap, int)); break;
        case 'f': printf(" %.2f", va_arg(ap, double)); break;
        case 'q': printf(" %lld", va_arg(ap, long long)); break;
        case 's': printf(" %s", va_arg(ap, char *)); break;
        case 'p': printf(" %s", va_arg(ap, void *) ? "set" : "null"); break;
        }
    }
    va_end(ap);
    printf("\n");
}

typedef int (*reducer)(int, ...);

struct entry { const char *name; reducer run; };

static const struct entry table[] = { { "sum", sum }, { "product", &product }, { "none", NULL } };

static reducer at_file_scope = sum;
static reducer both[2] = { product, sum };
static reducer *second = &both[1];

static int apply(reducer f) { return f(3, 2, 3, 4); }

static reducer pick(int which) { return which ? product : sum; }

enum color { RED, GREEN, BLUE };

int main(void)
{
    int (*fp)(int, ...) = sum;
    printf("local %d %d\n", fp(2, 40, 2), (*fp)(3, 1, 2, 3));
    reducer r = &product;
    printf("typedef %d\n", r(2, 6, 7));
    printf("parameter %d %d\n", apply(sum), apply(product));
    printf("return %d %d\n", pick(0)(2, 5, 6), pick(1)(2, 5, 6));
    for (int i = 0; i < 2; i++) {
        reducer chosen = i ? sum : product;
        printf("ternary %d\n", chosen(2, 8, 9));
    }
    for (int i = 0; i < 3; i++) {
        if (table[i].run) { printf("table %s %d\n", table[i].name, table[i].run(2, 3, 5)); }
        else { printf("table %s is null\n", table[i].name); }
    }
    printf("file scope %d\n", at_file_scope(2, 10, 20));
    printf("array %d %d %d\n", both[0](2, 3, 4), both[1](2, 3, 4), (*second)(2, 7, 8));
    printf("compare %d %d %d\n", fp == sum, fp != &sum, r == sum);
    void *opaque = (void *)fp;
    printf("cast %d %d\n", ((reducer)opaque)(2, 11, 12), ((int (*)(int, ...))opaque)(1, 99));
    printf("designator %d\n", (&sum)(2, 1, 1));
    printf("empty %d %d %d\n", fp(0), table[0].run(0), (&sum)(0));

    void (*p)(const char *, ...) = show;
    char c = 'A';
    short s = -7;
    unsigned char u = 200;
    _Bool b = 1;
    enum color e = BLUE;
    float f = 1.5f;
    double d = 2.25;
    long long q = 1234567890123LL;
    char *text = "text";
    p("iiiii", c, s, u, b, e);
    p("ffq", f, d, q);
    p("sp", text, (char *)0);
    p("p", NULL);
    /* A direct call whose only variadic argument is a null pointer. */
    show("p", NULL);
    show("p", (void *)0);
    p("ppi", twice, &twice, fp(1, 5));
    p("iiii", c > 0, !u, RED, GREEN);
    p("");
    return 0;
}
