/* sizeof of a variable-length array is the size its declaration computed
   (GH #445): the bound runs once, where the array is declared. */
#include <setjmp.h>
#include <stdio.h>
#include <string.h>

struct pair {
    int a;
    int b;
};

static int calls = 0;

static int bound(void)
{
    calls++;
    return 6;
}

static void elements(int n)
{
    int i[n];
    char c[n];
    struct pair s[n];
    char *p[n];
    printf("%zu %zu %zu %zu\n", sizeof i, sizeof c, sizeof s, sizeof p);
}

static void bound_types(void)
{
    long l = 4;
    unsigned char u = 200;
    int a[l];
    char b[u];
    printf("%zu %zu\n", sizeof a, sizeof b);
}

static void changed(int n)
{
    int a[n];
    n = 100;
    printf("%zu %zu %d\n", sizeof a, sizeof(a) / sizeof a[0], n);
}

static void once(void)
{
    int a[bound()];
    size_t first = sizeof a;
    size_t second = sizeof a;
    printf("%zu %zu %d\n", first, second, calls);
}

static void loop(void)
{
    int lengths[4] = { 1, 5, 3, 2 };
    for (int k = 0; k < 4; k++) {
        int a[lengths[k]];
        memset(a, 0, sizeof a);
        a[0] = k;
        printf("%zu:%d ", sizeof a, a[0]);
    }
    printf("\n");
}

static void clause(int n)
{
    for (int a[n], i = 0; i < n; i++) {
        a[i] = i;
        printf("%zu:%d ", sizeof a, a[i]);
    }
    printf("\n");
}

static void of_another(int n)
{
    int a[n];
    char b[sizeof a];
    memset(b, 1, sizeof b);
    printf("%zu %d\n", sizeof b, b[sizeof b - 1]);
}

static void constant_bound(void)
{
    char b[sizeof(jmp_buf)];
    printf("%d\n", sizeof b == sizeof(jmp_buf));
}

int main(void)
{
    elements(5);
    bound_types();
    changed(7);
    once();
    loop();
    clause(3);
    of_another(3);
    constant_bound();
    return 0;
}
