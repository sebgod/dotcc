/* strspn: the length of s's prefix made of accept's bytes. The wat target's libc (WatLibc), compiled with the program. */
#include <string.h>

size_t strspn(const char *s, const char *accept)
{
    size_t n = 0;
    for (; s[n]; n++)
    {
        const char *a = accept;
        while (*a && *a != s[n]) { a++; }
        if (*a == 0) { break; }
    }
    return n;
}
