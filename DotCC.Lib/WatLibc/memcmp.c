/* memcmp: compares count bytes as unsigned char. The wat target's libc (WatLibc), compiled with the program. */
#include <string.h>

int memcmp(const void *a, const void *b, size_t count)
{
    const unsigned char *p = a;
    const unsigned char *q = b;
    for (size_t i = 0; i < count; i++)
    {
        if (p[i] != q[i]) { return p[i] - q[i]; }
    }
    return 0;
}
