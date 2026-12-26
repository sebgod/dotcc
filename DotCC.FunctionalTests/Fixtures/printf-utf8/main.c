// The narrow printf family counts bytes: sprintf stores UTF-8, and widths,
// precisions, %c and %n are all in bytes (C11 7.21.6.1). #398.
#include <locale.h>
#include <stdio.h>
#include <string.h>

static void dump(const char *label, int n, const char *s)
{
    printf("%s n=%d len=%zu:", label, n, strlen(s));
    while (*s)
        printf(" %02x", (unsigned char)*s++);
    printf("\n");
}

int main(void)
{
    char buf[64];
    int n, at;

    setlocale(LC_ALL, "C.UTF-8");

    n = sprintf(buf, "\xc3\xa9\xf0\x9f\x98\x80");
    dump("text", n, buf);
    n = sprintf(buf, "%s", "\xc3\xa9\xf0\x9f\x98\x80");
    dump("string", n, buf);
    n = sprintf(buf, "%.2s", "\xc3\xa9" "a");
    dump("precision 2", n, buf);
    n = sprintf(buf, "%.1s", "\xc3\xa9" "a");
    dump("precision 1", n, buf);
    n = sprintf(buf, "[%5s]", "\xc3\xa9");
    dump("width", n, buf);
    n = sprintf(buf, "[%-5s]", "\xc3\xa9");
    dump("left", n, buf);
    n = sprintf(buf, "%c", 0xE9);
    dump("byte", n, buf);
    n = sprintf(buf, "%c%c", 0xC3, 0xA9);
    dump("two bytes", n, buf);
    n = snprintf(buf, 4, "ab\xc3\xa9z");
    dump("cut at 4", n, buf);
    n = snprintf(buf, 4, "a\xf0\x9f\x98\x80");
    dump("cut inside", n, buf);
    at = -1;
    n = sprintf(buf, "\xc3\xa9\xc3\xa9%n!", &at);
    printf("count at %d of %d\n", at, n);
    n = printf("%s|\n", "\xc3\xa9\xf0\x9f\x98\x80");
    printf("printf returned %d\n", n);
    n = fprintf(stdout, "%.4s|\n", "\xc3\xa9\xc3\xa9");
    printf("fprintf returned %d\n", n);
    printf("%c%c joined\n", 0xC3, 0xA9);
    return 0;
}
