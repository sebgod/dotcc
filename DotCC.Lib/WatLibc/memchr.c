/* memchr: the first byte equal to c in count bytes, or NULL. The wat target's libc (WatLibc), compiled with the program. */
#include <string.h>

void *memchr(const void *s, int c, size_t count)
{
    const unsigned char *p = s;
    for (size_t i = 0; i < count; i++)
    {
        if (p[i] == (unsigned char)c) { return (void *)(p + i); }
    }
    return NULL;
}
