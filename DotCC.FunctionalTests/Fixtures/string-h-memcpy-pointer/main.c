/* memcpy through a function pointer of C's signature. Not listed in wat-fixtures.txt: the wat
   target has memcpy as an instruction, which has no address. */
#include <stdio.h>
#include <string.h>

int main(void)
{
    void *(*copy)(void *, const void *, size_t) = memcpy;
    char c[8];
    copy(c, "abc", sizeof "abc");
    printf("copied: %zu %s\n", strlen(c), c);
    return 0;
}
