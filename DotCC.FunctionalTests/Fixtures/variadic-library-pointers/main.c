/* Pointers to the C library's variadic functions (GH #462). */
#include <stdarg.h>
#include <stdio.h>
#include <wchar.h>

/* A variadic function of the program's, of printf's type. */
static int quiet(const char *format, ...)
{
    (void)format;
    return -1;
}

typedef int (*printer)(const char *, ...);

struct entry { const char *name; printer run; };

static const struct entry table[] = { { "printf", printf }, { "quiet", quiet }, { "address", &printf } };

static printer at_file_scope = printf;

static void say(printer out, const char *who) { out("argument %s\n", who); }

int main(void)
{
    int (*out)(const char *, ...) = printf;
    int written = out("local %d %s %c %ld %x %.1f\n", -3, "text", 'k', 1234567890L, 255u, 1.25f);
    out("count %d\n", written);
    out("plain\n");
    at_file_scope("file scope %d\n", 5);
    say(printf, "printf");
    say(&printf, "&printf");
    for (int i = 0; i < 3; i++) {
        int n = table[i].run("table %s\n", table[i].name);
        printf("returned %d\n", n);
    }
    for (int i = 0; i < 2; i++) {
        printer chosen = i ? quiet : printf;
        int n = chosen("ternary %d\n", i);
        printf("returned %d\n", n);
    }
    printf("compare %d %d %d\n", out == printf, out != &printf, out == quiet);
    (*printf)("starred %d\n", 1);
    (&printf)("addressed %d\n", 2);

    int (*to_stream)(FILE *, const char *, ...) = fprintf;
    printf("returned %d\n", to_stream(stdout, "fprintf %d %s\n", 7, "seven"));

    char buffer[64];
    int (*into)(char *, const char *, ...) = sprintf;
    int n = into(buffer, "%s=%d", "sprintf", 42);
    printf("%s (%d)\n", buffer, n);

    int (*bounded)(char *, size_t, const char *, ...) = &snprintf;
    n = bounded(buffer, 8, "%s=%d", "snprintf", 42);
    printf("%s (%d)\n", buffer, n);

    int (*scan)(const char *, const char *, ...) = sscanf;
    int number = 0;
    double real = 0.0;
    char word[16] = "";
    n = scan("12 2.5 word", "%d %lf %15s", &number, &real, word);
    printf("sscanf %d %d %.2f %s\n", n, number, real, word);

    int (*wide)(wchar_t *, size_t, const wchar_t *, ...) = swprintf;
    wchar_t units[32];
    wchar_t letter = L'w';
    /* No %s here: C says it takes a narrow string in a wide format, MSVC takes a wide one. */
    n = wide(units, 32, L"%ls %lc %d", L"wide", letter, 9);
    printf("swprintf %d ", n);
    for (int i = 0; i < n; i++) { putchar((int)units[i]); }
    putchar('\n');
    return 0;
}
