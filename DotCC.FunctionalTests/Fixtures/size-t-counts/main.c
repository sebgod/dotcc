/* <stdlib.h>, <time.h> and <wchar.h> take and return size_t, so a difference of
   a length and a larger number wraps to a huge value, as C says. Also qsort and
   bsearch with 0 and 1 elements and through function pointers. Nothing printed
   depends on the width of wchar_t. */

#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <wchar.h>

static int cmp_int(const void *a, const void *b)
{
    int x = *(const int *)a;
    int y = *(const int *)b;
    return (x > y) - (x < y);
}

static void sorting(void)
{
    int a[] = {5, 3, 8, 1, 9};
    int key = 8, missing = 4;
    size_t n = sizeof a / sizeof a[0];

    qsort(a, 0, sizeof a[0], cmp_int);
    qsort(a, 1, sizeof a[0], cmp_int);
    printf("untouched: %d %d\n", a[0], a[1]);

    qsort(a, n, sizeof a[0], cmp_int);
    printf("sorted: %d %d %d %d %d\n", a[0], a[1], a[2], a[3], a[4]);
    printf("in none: %d\n", bsearch(&key, a, 0, sizeof a[0], cmp_int) != NULL);
    printf("in one: %d %d\n", bsearch(&a[0], a, 1, sizeof a[0], cmp_int) != NULL,
           bsearch(&key, a, 1, sizeof a[0], cmp_int) != NULL);
    printf("in all: %d %d\n", bsearch(&key, a, n, sizeof a[0], cmp_int) != NULL,
           bsearch(&missing, a, n, sizeof a[0], cmp_int) != NULL);
}

static void through_pointers(void)
{
    void (*sort)(void *, size_t, size_t, int (*)(const void *, const void *)) = qsort;
    void *(*find)(const void *, const void *, size_t, size_t, int (*)(const void *, const void *)) = bsearch;
    int a[] = {2, 7, 1};
    int key = 7;
    sort(a, 3, sizeof a[0], cmp_int);
    int *hit = find(&key, a, 3, sizeof a[0], cmp_int);
    printf("by pointer: %d %d %d, found at %d\n", a[0], a[1], a[2], (int)(hit - a));
}

static void wrapping(void)
{
    char buf[32];
    time_t epoch = 0;
    const struct tm *tm = gmtime(&epoch);
    printf("year: %d %s\n", (int)strftime(buf, sizeof buf, "%Y", tm), buf);
    printf("strftime wraps: %d\n", strftime(buf, sizeof buf, "%Y", tm) - 100 > 0);
    /* "1970" and its NUL need 5. A bound of 0 is left to the unit tests:
       MSVC's runtime ends the program there. */
    printf("no room: %d\n", (int)strftime(buf, 4, "%Y", tm));

    const wchar_t *w = L"abc";
    size_t (*len)(const wchar_t *) = wcslen;
    printf("lengths: %d %d %d %d\n", (int)wcslen(w), (int)len(w), (int)wcsspn(w, L"ab"), (int)wcscspn(w, L"c"));
    printf("wcslen wraps: %d\n", wcslen(w) - 4 > 0);
    printf("wcsspn wraps: %d\n", wcsspn(w, L"abc") - 4 > 0);
    printf("wcscspn wraps: %d\n", wcscspn(w, L"") - 4 > 0);
}

int main(void)
{
    sorting();
    through_pointers();
    wrapping();
    return 0;
}
