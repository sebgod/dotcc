/* What a conditional with pointers in its arms points to (C11 6.5.15p6): `void` if either arm does, else the type that both
   say, with the qualifiers of both. A null pointer constant leaves it to the other arm. */
#include <stdio.h>
#include <stdlib.h>

static int numbers[4] = { 1, 2, 3, 4 };
static int number = 5;
static const int fixed = 6;
static int twice(int x) { return 2 * x; }

#define KIND(p) _Generic((p), \
    int *: "int *", const int *: "const int *", volatile int *: "volatile int *", const volatile int *: "const volatile int *", \
    void *: "void *", const void *: "const void *", const volatile void *: "const volatile void *", \
    int (*)[4]: "int (*)[4]", int (*)(int): "int (*)(int)", default: "?")

static int *choose(int which, int *given, void *memory) {
    int *chosen = which ? given : memory;           /* a void * among the arms: the whole is one */
    int *other = which ? memory : given;
    *chosen += 1;
    return chosen == other ? NULL : other;
}

static int apply(int (*f)(int), int x) { return (f ? f : twice)(x); }

int main(void) {
    volatile int yes = 1, no = 0;
    int *ip = &number;
    const int *cip = &fixed;
    volatile int *vip = &number;
    void *vp = &number;
    const void *cvp = &fixed;

    printf("%s, %s\n", KIND(yes ? ip : vp), KIND(yes ? vp : ip));
    printf("%s, %s\n", KIND(yes ? cip : vp), KIND(yes ? vip : cvp));
    printf("%s, %s\n", KIND(yes ? ip : cip), KIND(yes ? cip : vip));
    printf("%s, %s\n", KIND(yes ? numbers : cip), KIND(yes ? &numbers : 0));
    printf("%s, %s, %s\n", KIND(yes ? 0 : ip), KIND(yes ? NULL : cip), KIND(yes ? ip : NULL));
    printf("%s, %s\n", KIND(yes ? twice : NULL), KIND(yes ? NULL : twice));

    int *memory = malloc(sizeof *memory);
    *memory = 10;
    printf("%d", *choose(yes, ip, memory));
    printf(" %d", *choose(no, ip, memory));
    printf(" %d %d\n", number, *memory);

    const int *first = no ? NULL : cip;
    int *second = yes ? 0 : ip;
    printf("%d %d\n", *first, second == NULL);
    printf("%d %d\n", *(const int *)(yes ? cvp : vp), *(const int *)(no ? cvp : vp));
    printf("%d %d\n", apply(NULL, 4), (*(no ? NULL : &numbers))[1]);
    free(memory);
    return 0;
}
