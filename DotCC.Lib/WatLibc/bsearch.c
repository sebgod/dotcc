/* bsearch: a binary search of n sorted elements of size bytes for key, or NULL. The wat target's libc (WatLibc), compiled with the program. */
#include <stdlib.h>

void *bsearch(const void *key, const void *base, size_t n, size_t size, int (*cmp)(const void *, const void *))
{
    size_t lo = 0;
    size_t hi = n;
    while (lo < hi)
    {
        size_t mid = lo + (hi - lo) / 2;
        char *at = (char *)base + mid * size;
        int c = cmp(key, at);
        if (c == 0) { return at; }
        if (c < 0) { hi = mid; } else { lo = mid + 1; }
    }
    return NULL;
}
