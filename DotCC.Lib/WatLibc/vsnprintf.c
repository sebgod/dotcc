/* vsnprintf: format into s, at most n bytes with the terminating NUL, and return the length of the
   whole output (__vformat). The wat target's libc (WatLibc), compiled with the program. */
#include <stdio.h>
#include <stddef.h>
#include <stdarg.h>
#include <wide_impl.h>

int vsnprintf(char *restrict s, size_t n, const char *restrict fmt, va_list ap)
{
	return __vformat(s, n, fmt, ap, 0);
}
