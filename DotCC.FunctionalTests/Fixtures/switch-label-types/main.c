// A switch compares in the promoted type of its controlling expression (C11
// 6.8.4.2p5), so each case label is converted to that type before it is compared,
// whatever it is written as (GH #440, #459). Each kind of label is hit and missed.
#include <stdio.h>

enum Token { TK_NAME = 3, TK_STRING = 4 };

// Labels whose own type is not int, in an int switch.
static int by_int(int x)
{
    switch (x) {
    case sizeof(int[2]): return 1;       // size_t, 8
    case (_Bool)7: return 2;             // _Bool, 1
    case 2 > 3: return 3;                // truth value, 0
    case 4294967295u: return 4;          // unsigned, -1
    case 1LL << 32 | 9: return 5;        // long long, 9
    case 5 ? 6 : 7u: return 6;           // unsigned, 6
    case -2147483647 - 1: return 7;      // the int minimum
    case (int)TK_STRING: return 8;
    case 'a': return 9;
    case 0x10: return 10;
    default: return 0;
    }
}

static int by_unsigned(unsigned x)
{
    switch (x) {
    case -1: return 1;
    case 1 == 1: return 2;
    case 7: return 3;
    case 1ULL << 32 | 12: return 4;      // 12 in unsigned
    default: return 0;
    }
}

static int by_long_long(long long x)
{
    switch (x) {
    case 0x8000000000000000ull: return 1;
    case 7u: return 2;
    case ~0u: return 3;                  // 4294967295, not -1
    case -1: return 4;
    default: return 0;
    }
}

static int by_unsigned_long_long(unsigned long long x)
{
    switch (x) {
    case -1: return 1;
    case sizeof(int): return 2;
    default: return 0;
    }
}

static int by_enum(enum Token t)
{
    switch (t) {
    case TK_NAME: return 1;
    case sizeof(int): return 2;          // 4, which is TK_STRING
    default: return 0;
    }
}

// A narrow subject is promoted, so a label past its range never matches.
static int by_unsigned_char(unsigned char x)
{
    switch (x) {
    case 300: return 1;
    case 255: return 2;
    default: return 0;
    }
}

static int by_signed_char(signed char x)
{
    switch (x) {
    case 200: return 1;
    case -56: return 2;
    default: return 0;
    }
}

static int by_bool(_Bool x)
{
    switch (x) {
    case 7: return 1;
    case (_Bool)0: return 2;
    default: return 0;
    }
}

// Fall-through and goto into a `case sizeof` section.
static int jumps(int x)
{
    int seen = 0;
    switch (x) {
    case 1:
        seen += 1;
    case sizeof(short):
        seen += 10;
        break;
    case 3:
        seen += 100;
        goto wide;
    case sizeof(int[2]):
    wide:
        seen += 1000;
        break;
    case 20:
        goto wide;
    default:
        seen = -1;
    }
    return seen;
}

// A goto around the switch, which the wat backend lowers on its own path.
static int with_goto(int x)
{
    int tries = 0;
again:
    switch (x) {
    case 1LL << 32 | 9:
        return 100 + tries;
    case sizeof(int[2]):
        x = 9;
        tries++;
        goto again;
    default:
        return -1;
    }
}

int main(void)
{
    static const int ints[] = { 8, 1, 0, -1, 9, 6, -2147483647 - 1, 4, 97, 16, 2, 7 };
    for (unsigned i = 0; i < sizeof ints / sizeof ints[0]; i++)
        printf("int %d -> %d\n", ints[i], by_int(ints[i]));

    printf("unsigned %d %d %d %d %d\n",
           by_unsigned(4294967295u), by_unsigned(1), by_unsigned(7), by_unsigned(12), by_unsigned(8));
    printf("long long %d %d %d %d %d\n",
           by_long_long(-9223372036854775807LL - 1), by_long_long(7), by_long_long(4294967295LL),
           by_long_long(-1), by_long_long(8));
    printf("unsigned long long %d %d %d\n",
           by_unsigned_long_long(18446744073709551615ULL), by_unsigned_long_long(4),
           by_unsigned_long_long(4294967295ULL));
    printf("enum %d %d\n", by_enum(TK_NAME), by_enum(TK_STRING));

    unsigned char wrapped = 44, top = 255;
    printf("unsigned char %d %d\n", by_unsigned_char(wrapped), by_unsigned_char(top));
    signed char negative = -56;
    printf("signed char %d %d\n", by_signed_char(negative), by_signed_char(56));
    printf("bool %d %d\n", by_bool(1), by_bool(0));

    static const int targets[] = { 1, 2, 3, 8, 20, 5 };
    for (unsigned i = 0; i < sizeof targets / sizeof targets[0]; i++)
        printf("jumps %d -> %d\n", targets[i], jumps(targets[i]));

    printf("with goto %d %d %d\n", with_goto(9), with_goto(8), with_goto(5));
    return 0;
}
