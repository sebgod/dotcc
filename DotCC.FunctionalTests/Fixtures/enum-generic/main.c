// Which integer type carries an enum is for the compiler to say (C11 6.7.2.2p4), and `_Generic` shows it. gcc and clang have
// `unsigned int`, or `int` if an enumerator is negative. The enumerators themselves are `int` (6.4.4.3), unless the enum has a fixed
// type (C23 6.7.2.2). GH #686: a pointer to an enum chose no association at all.
#include <stdio.h>

#define NUMBER(x) _Generic((x), int: "int", unsigned: "unsigned", long: "long", unsigned char: "unsigned char", signed char: "signed char", default: "other")
#define POINTER(x) _Generic((x), int *: "int *", unsigned *: "unsigned *", long *: "long *", unsigned char *: "unsigned char *", signed char *: "signed char *", default: "other")
#define TO_ENUM(x) _Generic((x), negative *: "negative *", unsigned *: "unsigned *", default: "other")
#define FUNCTION(x) _Generic((x), int (*)(int): "int", int (*)(unsigned): "unsigned", default: "other")

typedef enum { PA, PB } positive;
typedef enum { NM = -1, NA } negative;
enum fixed : int { FA };
enum fixed_unsigned : unsigned { UA };
enum fixed_char : unsigned char { CA };
enum fixed_long : long { LA };
enum __attribute__((packed)) small { SA, SB };
enum __attribute__((packed)) small_negative { TM = -1, TA };
enum { LOOSE };

static int takes_negative(negative x) { return x; }
static int takes_positive(positive x) { return x; }
static negative returns_negative(int x) { return x; }

int main(void) {
    positive p = PA, several[2];
    negative n = NA, *pn = &n, rows[2][3];
    enum fixed f = FA; enum fixed_unsigned u = UA; enum fixed_char c = CA; enum fixed_long l = LA;
    enum small s = SA; enum small_negative t = TA;
    int i = 0;
    unsigned v = 0;
    printf("%s, %s, %s, %s, %s, %s, %s, %s, %s\n", NUMBER(PA), NUMBER(NA), NUMBER(FA), NUMBER(UA), NUMBER(CA), NUMBER(LA), NUMBER(SA), NUMBER(TA), NUMBER(LOOSE));
    printf("%s, %s, %s, %s, %s, %s, %s, %s\n", NUMBER(p), NUMBER(n), NUMBER(f), NUMBER(u), NUMBER(c), NUMBER(l), NUMBER(s), NUMBER(t));
    printf("%s, %s, %s, %s, %s, %s, %s, %s\n", POINTER(&p), POINTER(&n), POINTER(&f), POINTER(&u), POINTER(&c), POINTER(&l), POINTER(&s), POINTER(&t));
    printf("%s, %s, %s, %s\n", POINTER(several), POINTER(rows[1]), POINTER(pn), POINTER(&rows[0][1]));
    printf("%s, %s, %s, %s\n", TO_ENUM(&i), TO_ENUM(&n), TO_ENUM(&v), TO_ENUM(&p));
    printf("%s, %s, %s\n", FUNCTION(takes_negative), FUNCTION(takes_positive), FUNCTION(returns_negative));
    printf("%s, %s, %s\n", NUMBER((PA)), NUMBER((0, PA)), NUMBER(p = PB));
    printf("%s, %s\n", _Generic(&rows, int (*)[2][3]: "rows", default: "other"), _Generic(&pn, int **: "int **", default: "other"));
    // The type itself comes first, and an `int` is no `positive`.
    printf("%s, %s, %s\n", _Generic(p, positive: "positive", default: "other"), _Generic(1, positive: "positive", default: "other"), _Generic(1, negative: "negative", default: "other"));
    printf("%s, %s\n", _Generic(p, positive: "positive", int: "int"), _Generic(1, positive: "positive", int: "int"));
    typeof(PA) constant = -1;
    printf("%d\n", constant < 0);
    return 0;
}
