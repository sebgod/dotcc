// %ls and %lc in a narrow function write UTF-8: the precision and the width are
// bytes and only whole characters are written. swprintf counts wide characters.
// (C11 7.21.6.1, 7.29.2) #270. Stays below U+10000: wchar_t is 32 bits for gcc.
#include <locale.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

static void show(const char *label, int n, const char *s)
{
    printf("%s n=%d len=%zu [%s]\n", label, n, strlen(s), s);
}

int main(void)
{
    char buf[64];
    wchar_t wide[64];
    int n;

    setlocale(LC_ALL, "C.UTF-8");

    n = snprintf(buf, sizeof buf, "%.2ls", L"h\xe9llo");
    show("precision 2", n, buf);
    n = snprintf(buf, sizeof buf, "%.3ls", L"h\xe9llo");
    show("precision 3", n, buf);
    n = snprintf(buf, sizeof buf, "%.3ls", L"\xe9\xe9");
    show("two accents", n, buf);
    n = snprintf(buf, sizeof buf, "%ls", L"h\xe9llo");
    show("whole", n, buf);
    n = snprintf(buf, sizeof buf, "%5ls|%-6ls|", L"\xe9", L"\x20ac");
    show("width", n, buf);
    n = snprintf(buf, sizeof buf, "%lc%4lc", L'\xe9', L'\x20ac');
    show("char", n, buf);

    n = swprintf(wide, 64, L"%ls!", L"h\xe9llo");
    printf("swprintf %%ls n=%d [%ls]\n", n, wide);
    n = swprintf(wide, 64, L"%.2ls|%3lc|", L"h\xe9llo", L'\xe9');
    printf("swprintf precision n=%d [%ls]\n", n, wide);
    n = swprintf(wide, 64, L"%4s|", "\xc3\xa9");
    printf("swprintf bytes n=%d [%ls]\n", n, wide);
    int at = 0;
    n = swprintf(wide, 64, L"%.1s|%lc%n|", "\xc3\xa9x", L'\xe9', &at);
    printf("swprintf count n=%d at=%d [%ls]\n", n, at, wide);
    n = swprintf(wide, 4, L"%ls", L"h\xe9llo");
    printf("swprintf short n=%d\n", n);
    return 0;
}
