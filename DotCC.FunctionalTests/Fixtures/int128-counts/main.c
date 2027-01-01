// A pointer moved and an array subscripted by a 128-bit integer (GH #672), which C# does by no more than 64 bits.
#include <stdio.h>

static int numbers[6] = { 10, 11, 12, 13, 14, 15 };
static int rows[3][2] = { { 1, 2 }, { 3, 4 }, { 5, 6 } };

int main(void)
{
    __int128 two = 2;
    unsigned __int128 one = 1;
    int *p = numbers + two, *q = one + p, *r = p - one;
    void *v = numbers;
    printf("%d %d %d\n", *p, *q, *r);
    p += two; q -= one;
    printf("%d %d %d\n", *p, *q, *(int *)(v + two * 4));
    printf("%d %d %d\n", numbers[two], one[numbers], rows[two][one]);
    printf("%d %d %d\n", p != two, p > one, (int)(long)(int *)two);
    return 0;
}
