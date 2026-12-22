// `sizeof` yields size_t (an UNSIGNED type) per C / gcc / MSVC — dotcc lowers it
// to ulong. This exercises the unsigned array-cap idiom (a large value / sizeof)
// and the array-length idiom, both of which were ambiguous (CS0034) when dotcc
// modeled sizeof as a signed C# int. Oracled.
#include <stdio.h>
#include <stddef.h>

typedef struct { double a, b; } Big;   // 16 bytes
static char ok[sizeof(int) - 8 > 0 ? 1 : -1];   // valid only when the difference is unsigned

int main(void) {
    size_t n = sizeof(Big);                  // 16
    size_t cap = (size_t)1600 / sizeof(Big); // 100 (size_t / size_t, unsigned)
    printf("%d %d\n", (int)n, (int)cap);

    int arr[10];
    printf("%d\n", (int)(sizeof(arr) / sizeof(arr[0]))); // 10

    // A scalar's size is a size_t too: a difference below zero wraps, and -1
    // converts to the largest size_t.
    int x = 1;
    printf("%d %d %d %d\n", sizeof(int) - 8 > 0, -1 < sizeof(int), sizeof x - 8 > 0, ok[0] == 0 && sizeof ok == 1);

    // Every specifier counts, in any order (`long` is 4 bytes for MSVC, so by comparison).
    typedef long int LongInt;
    printf("%d %d %d %d %d\n", sizeof(long int) == sizeof(long), sizeof(int long) == sizeof(long),
        sizeof(LongInt) == sizeof(long), (int)sizeof(short int), (int)sizeof(unsigned long long int));

    return x - 1;
}
