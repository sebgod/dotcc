/* strlen: the bytes before the terminating NUL. The wat target's libc (WatLibc), compiled with the program. */
#include <string.h>

size_t strlen(const char *s)
{
    const char *p = s;
    while (*p) { p++; }
    return (size_t)(p - s);
}
