/* <string.h> takes and returns size_t, so a length subtracted from wraps as in C. */
#include <stdio.h>
#include <string.h>

int main(void)
{
    const char *s = "abc";
    const char *a = "ab";
    const char *b = "abcd";
    size_t n = 1;

    printf("strlen(s) - 4 > 0: %d\n", strlen(s) - 4 > 0);
    printf("strlen(\"\") - 1 == (size_t)-1: %d\n", strlen("") - 1 == (size_t)-1);
    printf("strlen(a) - strlen(b) > n: %d\n", strlen(a) - strlen(b) > n);
    printf("strspn wraps: %d\n", strspn(s, "ab") - 3 > 0);
    printf("strcspn wraps: %d\n", strcspn(s, "c") - 3 > 0);
    printf("sizeof strlen(s) == sizeof(size_t): %d\n", sizeof strlen(s) == sizeof(size_t));
    printf("lengths: %zu %zu %zu\n", strlen(s), strspn(s, "ab"), strcspn(s, "c"));

    char d[16] = "x";
    strncat(d, s, (size_t)-1);
    printf("strncat: %s\n", d);
    const char *found = memchr(s, 'c', (size_t)-1);
    printf("memchr: %d\n", (int)(found - s));

    int len = strlen(s);
    printf("int len: %d\n", len);

    size_t (*length)(const char *) = strlen;
    /* memcpy's address is in string-h-memcpy-pointer: on wat it is an instruction. */
    char *(*copy)(char *, const char *, size_t) = strncpy;
    char c[8];
    copy(c, s, length(s) + 1);
    printf("through pointers: %zu %s\n", length(c), c);
    printf("memcmp: %d\n", memcmp(c, s, len));
    return 0;
}
