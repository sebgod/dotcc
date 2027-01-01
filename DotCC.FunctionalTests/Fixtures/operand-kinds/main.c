// Operands of two kinds at one operator (GH #672). C converts each of these by itself, or has an answer without a conversion;
// C# has neither.
#include <stddef.h>
#include <stdio.h>

enum color { RED = -1, GREEN, BLUE = 5 };

static int numbers[8] = { 10, 11, 12, 13, 14, 15, 16, 17 };
static int calls;

static int twice(int x) { return 2 * x; }
static int thrice(int x) { return 3 * x; }
static void count(void) { calls++; }

// A function is an address that is not null, wherever a value is tested.
static void functions(void)
{
    int n = 0;
    if (twice) { n += 1; }
    if (!twice) { n += 100; } else { n += 2; }
    while (&twice) { n += 4; break; }
    do { n += 8; } while (!thrice);
    for (; thrice; ) { n += 16; break; }
    printf("functions: %d, %d %d, %d %d, %d\n", n, !twice, !!&twice, twice && n, !n || thrice, twice ? 1 : 2);
}

// A pointer beside an integer: 0 is null, and any other is taken for an address.
static void addresses(void)
{
    enum color color = BLUE;
    _Bool yes = 1;
    int *p = numbers + 5, *nothing = 0;
    printf("equal: %d %d %d, %d %d %d\n", p == color, p != yes, (p == 0) + (0 == nothing), nothing == GREEN, nothing == (color < 2), GREEN != p);
    printf("order: %d %d %d, %d %d\n", p > color, yes < p, (color > 2) >= p, (void *)0 <= (void *)0, (char *)0 > (char *)0);
}

// An enumerator, a truth value and an address as each other.
static void casts(void)
{
    enum color color = BLUE;
    void *v = (void *)color, *w = (void *)(color == BLUE);
    printf("casts: %d %d %d, %d %d\n", (int)(size_t)v, (int)(size_t)w, (int)(size_t)(int *)(_Bool)7, (enum color)(size_t)v == BLUE, (enum color)(void *)0 == GREEN);
}

// A pointer to an enum is one to the integer that carries it.
static void carriers(void)
{
    enum color *shade = (enum color *)(numbers + 2);
    int *p = numbers + 5;
    printf("carriers: %d %d, %d %d, %d\n", (int)((enum color *)p - shade), p > (int *)shade, *(calls < 0 ? p : (int *)shade), *(calls < 0 ? (int *)shade : p), (int)*shade);
}

// What a conditional gives when nothing reads it.
static void arms(void)
{
    calls ? count() : (void)0;
    calls ? (void)0 : count();
    calls ? (void)calls : count();
    printf("arms: %d\n", calls);
}

// An index from either side, by any integer.
static void subscripts(void)
{
    enum color color = BLUE;
    _Bool yes = 1;
    char text[] = "operand";
    printf("subscripts: %d %d %d, %c %c %c, %c\n", numbers[color], yes[numbers], (color == BLUE)[numbers], text[yes], 3[text], *(color + text), "xyz"[color > 2]);
}

int main(void)
{
    functions();
    addresses();
    casts();
    carriers();
    arms();
    subscripts();
    return 0;
}
