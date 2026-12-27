#include <stdio.h>
#include <wchar.h>

/* C99 array compound literals in NON-initializer positions — a call argument, a
   direct subscript, an arithmetic operand, and a return value. dotcc hoists each
   to a block-local pointer temp (C's block-scoped automatic storage), so the
   array outlives the use. (MSVC's C frontend has spotty C99 compound-literal
   support — gcc is the oracle.) */

static int sum(const int *a, int n) {
    int s = 0;
    for (int i = 0; i < n; i++) { s += a[i]; }
    return s;
}

static int third(void) {
    return ((int[]){100, 200, 300})[2];   /* read 300 back out of the literal */
}

/* A string that initializes an array literal is its characters (GH #392). At file
   scope the literal lives as long as the program. */
static char *greeting = (char[]){"hello"};

static void chars(const char *p, int n) {
    for (int i = 0; i < n; i++) { printf(" %d", (unsigned char)p[i]); }
    printf("\n");
}

static void strings(void) {
    char *open = (char[]){"abc"};
    char *larger = (char[8]){("abc")};
    char *exact = (char[3]){"abc",};
    const char *fixed = (const char[]){"ab"};
    unsigned char *high = (unsigned char[]){"\xff"};
    wchar_t *wide = (wchar_t[]){L"hi"};
    chars(greeting, 6);
    chars(open, 4);
    chars(larger, 8);
    chars(exact, 3);
    chars(fixed, 3);
    chars((char[]){"xyz"}, 4);                 /* call argument */
    printf("%d %d %d %d\n", high[0], high[1], (int)wide[1], (int)wide[2]);
    printf("sub=%c size=%d %d %d\n", (char[]){"abc"}[1], (int)sizeof (char[]){"abc"},
           (int)sizeof (char[8]){"abc"}, (int)sizeof (char[3]){"abc"});
}

int main(void) {
    printf("sum=%d\n", sum((int[]){1, 2, 3, 4}, 4));   /* call argument */
    printf("mid=%d\n", ((int[]){5, 6, 7})[1]);         /* subscripted directly */
    int t = sum((int[]){10, 20}, 2) * 2;               /* nested in arithmetic */
    printf("t=%d\n", t);
    printf("third=%d\n", third());                     /* returned via a literal */
    strings();
    return 0;
}
