/* The address of a variable-length array is the array, not the address of the
   pointer that holds it (GH #468). */
#include <stdio.h>
#include <string.h>

static int sum(int n)
{
    int v[n];
    memset(&v, 0, n * sizeof(int));
    for (int i = 0; i < n; i++) { v[i] += i; }
    int (*p)[] = &v;
    (*p)[0] = 10;
    int t = 0;
    for (int i = 0; i < n; i++) { t += v[i]; }
    return t + (&(v))[0][1];
}

int main(void)
{
    printf("%d %d\n", sum(4), sum(6));
    return 0;
}
