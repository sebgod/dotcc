// A pointer to an integer goes where one to the other signedness is asked for. ISO C wants a cast (C11 6.5.16.1p1), but gcc, clang and
// MSVC take it, and much code relies on that: strings as `unsigned char *` above all. The C# target did not compile it (GH #686).
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static char text[] = "abc";
static signed char signed_text[] = "de";
static unsigned char unsigned_text[] = "fg";
static unsigned char *a = text;
static signed char *b = text;
static char *c = signed_text, *d = unsigned_text;
static const signed char *literal = "lit";
static unsigned char *table[2] = { text, "x" };
static long l = 7;
static short h = -1;
static long long q = 9;
static unsigned long *pl = &l;
static unsigned short *ph = &h;
static unsigned long long *pq = &q;

static size_t length(const unsigned char *s) { return strlen(s); }
static signed char *copy(const signed char *s) { return strcpy(malloc(strlen(s) + 2), s); }
static int sum(const unsigned char *s, size_t n) { int t = 0; while (n--) { t += *s++; } return t; }

int main(void) {
    char buffer[8] = "hey";
    unsigned char *u = buffer;
    signed char *s = buffer;
    const unsigned char *constant = "const";
    printf("%d %d %s %s %d\n", a[0], b[1], c, d, literal[2]);
    printf("%d %d %lu %u %llu\n", table[0][1], table[1][0], *pl, *ph, *pq);
    printf("%d %d %c %d\n", u[0], s[1], constant[2], (int)length("four"));
    signed char *copied = copy(signed_text);
    strcpy(copied, "zz");
    strcat(copied, unsigned_text + 1);
    printf("%s %d\n", (char *)copied, (int)strlen(copied));
    free(copied);
    printf("%d %d\n", sum(buffer, 3), sum(signed_text, 2));
    unsigned exponent;
    printf("%g ", frexp(8.0, &exponent));
    printf("%u\n", exponent);
    unsigned long long n = 12;
    long long *pn = &n;
    *pn = -*pn;
    printf("%d\n", n > 12);
    sprintf(u, "%d", 42);
    printf("%s %d\n", (char *)u, atoi(u));
    memcpy(u, s, 2);
    u = s;
    s = u;
    printf("%d\n", u == (void *)s);
    int i = -5;
    unsigned *pu = &i;
    *pu += 1;
    printf("%d\n", i);
    return 0;
}
