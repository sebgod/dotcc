/* strcspn: the length of s's prefix with none of reject's bytes. The wat target's libc (WatLibc), compiled with the program. */
#include <string.h>

size_t strcspn(const char *s, const char *reject)
{
    size_t n = 0;
    for (; s[n]; n++)
    {
        const char *r = reject;
        while (*r && *r != s[n]) { r++; }
        if (*r) { break; }
    }
    return n;
}
