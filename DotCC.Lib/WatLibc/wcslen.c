/* wcslen: the code units before the terminating 0. The wat target's libc (WatLibc), compiled with the program. */
#include <wchar.h>
#include <string.h>
#include <stdlib.h>

size_t wcslen(const wchar_t *s)
{
    size_t n = 0;
    while (s[n]) { n++; }
    return n;
}
