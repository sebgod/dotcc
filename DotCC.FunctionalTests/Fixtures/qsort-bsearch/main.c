/* End-to-end coverage for <stdlib.h> qsort + bsearch with a function-pointer
   comparator (dotcc decays the bare `cmp` name to &cmp at the call site). ISO
   C, validated by both oracles. */

#include <stdio.h>
#include <stdlib.h>

static int cmp_int(const void* a, const void* b)
{
    int x = *(const int*)a;
    int y = *(const int*)b;
    return (x > y) - (x < y);
}

/* An element whose size is no power of two. */
struct rec { int key; char tag[8]; };

static int cmp_rec(const void* a, const void* b)
{
    return cmp_int(&((const struct rec*)a)->key, &((const struct rec*)b)->key);
}

static int many[100000];
static struct rec recs[60000];

/* Enough elements that a quadratic sort would take minutes. */
static void sort_many(void)
{
    unsigned seed = 1, before = 0, after = 0;
    int bad = 0;
    for (int i = 0; i < 100000; i++)
    {
        seed = seed * 1103515245u + 12345u;
        many[i] = (int)((seed >> 8) % 100000u) - 50000;
        before += (unsigned)many[i];
        if (i < 60000)
        {
            recs[i].key = many[i];
            sprintf(recs[i].tag, "%d", many[i]);
        }
    }
    qsort(many, 100000, sizeof many[0], cmp_int);
    qsort(recs, 60000, sizeof recs[0], cmp_rec);
    for (int i = 0; i < 100000; i++)
    {
        after += (unsigned)many[i];
        if (i > 0 && many[i - 1] > many[i]) bad++;
        if (i > 0 && i < 60000 && recs[i - 1].key > recs[i].key) bad++;
        if (i < 60000 && atoi(recs[i].tag) != recs[i].key) bad++;
    }
    printf("many: %d wrong, sum %s, from %d to %d\n", bad, before == after ? "kept" : "changed", many[0], many[99999]);
}

int main(void)
{
    int a[] = {5, 3, 8, 1, 9, 2, 7};
    int n = (int)(sizeof(a) / sizeof(a[0]));

    qsort(a, n, sizeof(int), cmp_int);

    printf("sorted:");
    for (int i = 0; i < n; i++) printf(" %d", a[i]);
    printf("\n");

    int keys[] = {8, 4, 1, 9};
    for (int i = 0; i < 4; i++)
    {
        int* hit = (int*)bsearch(&keys[i], a, n, sizeof(int), cmp_int);
        printf("bsearch %d -> %s\n", keys[i], hit ? "found" : "missing");
    }

    sort_many();
    return 0;
}
