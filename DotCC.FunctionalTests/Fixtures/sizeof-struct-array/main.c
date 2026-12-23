#include <stdio.h>

/* A constant sizeof of an array of structs or unions, where only a constant will do. */

struct S { int a; char b; };
union U { double d; char c[12]; };
struct H { struct S arr[5]; char tail; };
struct V { int len; struct S items[]; };

struct S table[3];
int counts[sizeof table / sizeof table[0]];
char room[sizeof(struct H)];
enum { K = sizeof(struct S[4]), K2 = sizeof(union U[2]), K3 = sizeof(struct S[2][3]), P = sizeof(struct S *[3]) };
_Static_assert(sizeof(struct S[4]) == 32, "four structs");
_Static_assert(sizeof(struct V) == 4, "no room for the flexible member");

int main(void) {
    printf("%d %d %d %d %d\n", (int)(sizeof counts / sizeof counts[0]), K, K2, K3, P);
    static const struct S tab[] = { {1, 2}, {3, 4}, {5, 6}, {7, 8}, {9, 10} };
    static int seen[sizeof tab / sizeof tab[0]];
    enum { N = sizeof tab / sizeof *tab };
    printf("%d %d %d\n", (int)sizeof room, (int)(sizeof seen / sizeof seen[0]), N);
    return 0;
}
