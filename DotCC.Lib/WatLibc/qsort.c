/* qsort: sorts n elements of size bytes with cmp. A merge sort, so equal elements keep their order, as glibc's does (it merges too, when it can allocate), through a buffer of n elements; without one, an insertion sort. The wat target's libc (WatLibc), compiled with the program. */
#include <stdlib.h>
#include <string.h>

static void merge(char *a, char *buf, size_t lo, size_t mid, size_t hi, size_t size, int (*cmp)(const void *, const void *))
{
    size_t i = lo;
    size_t j = mid;
    size_t k = lo;
    while (i < mid && j < hi)
    {
        if (cmp(a + j * size, a + i * size) < 0) { memcpy(buf + k * size, a + j * size, size); j++; }
        else { memcpy(buf + k * size, a + i * size, size); i++; }
        k++;
    }
    while (i < mid) { memcpy(buf + k * size, a + i * size, size); i++; k++; }
    while (j < hi) { memcpy(buf + k * size, a + j * size, size); j++; k++; }
    memcpy(a + lo * size, buf + lo * size, (hi - lo) * size);
}

void qsort(void *base, size_t n, size_t size, int (*cmp)(const void *, const void *))
{
    char *a = base;
    if (n < 2) { return; }
    char *buf = size && n > (size_t)-1 / size ? NULL : malloc(n * size);
    if (buf)
    {
        for (size_t width = 1; width < n; width *= 2)
        {
            for (size_t lo = 0; lo < n - width; lo += 2 * width)
            {
                size_t hi = n - lo > 2 * width ? lo + 2 * width : n;
                merge(a, buf, lo, lo + width, hi, size, cmp);
            }
        }
        free(buf);
        return;
    }
    for (size_t i = 1; i < n; i++)
    {
        for (size_t j = i; j > 0 && cmp(a + (j - 1) * size, a + j * size) > 0; j--)
        {
            char t;
            for (size_t b = 0; b < size; b++) { t = a[(j - 1) * size + b]; a[(j - 1) * size + b] = a[j * size + b]; a[j * size + b] = t; }
        }
    }
}
