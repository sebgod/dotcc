/* The kernel way: a printf that takes a descriptor first and returns nothing. */
#include <stdarg.h>

static int total;

static void printf(int fd, const char *format, ...)
{
    va_list ap;
    va_start(ap, format);
    for (; *format; format++) {
        if (*format == 'd') { total += va_arg(ap, int); }
        if (*format == 's') { total += va_arg(ap, const char *)[0]; }
    }
    va_end(ap);
    total += fd;
}

int another(void)
{
    printf(1000, "%d %s %d\n", 1, "A", 2);
    printf(2000, "nothing");
    return total;
}
