// GH #390: a goto into another case of a switch, from wherever it stands.
// C# sees a label that stands directly in a case section from anywhere in that
// switch, but not one inside the braces of a case body.
#include <stdio.h>
#include <setjmp.h>

/* The program of #390: the goto is in a switch nested in another case. */
static int from_nested(int a, int b) {
    int r = 0;
    switch (a) {
    case 1: { switch (b) { case 7: goto hit; default: r = 1; } break; }
    case 2: { r = 2; hit: r += 10; break; }
    }
    return r;
}

/* The label starts its section. */
static int to_a_start_label(int a, int b) {
    int r = 0;
    switch (a) {
    case 1: switch (b) { case 7: goto two; default: r = 1; } break;
    case 2: { two: r += 10; break; }
    }
    return r;
}

/* No braces: C# sees the label from the nested switch as it stands. */
static int to_a_bare_label(int a, int b) {
    int r = 0;
    switch (a) {
    case 1: switch (b) { case 7: goto two; default: r = 1; } break;
    case 2: r = 2; two: r += 10; break;
    }
    return r;
}

/* The switch is the whole body of a while, and the goto comes from before it. */
static int while_body(const char *s) {
    int r = 0;
    if (*s == 'z') goto hit;
    while (*s) switch (*s++) {
    case 'a': r += 1; break;
    case 'b': { r += 2; hit: r += 10; break; }
    default: r += 100;
    }
    return r;
}

/* The same, reached from a nested switch: the body of a for, a do, an if arm and a label. */
static int for_body(const char *s) {
    int r = 0;
    for (; *s; s++) switch (*s) {
    case 'a': switch (s[1]) { case 'x': goto hit; default: r += 1; } break;
    case 'b': { r += 2; hit: r += 10; break; }
    default: r += 100;
    }
    return r;
}

static int do_body(const char *s) {
    int r = 0;
    do switch (*s) {
    case 'a': switch (s[1]) { case 'x': goto hit; default: r += 1; } break;
    case 'b': { r += 2; hit: r += 10; break; }
    default: r += 100;
    } while (*s && *++s);
    return r;
}

static int if_arm(int a, int b) {
    int r = 0;
    if (a)
        switch (a) {
        case 1: switch (b) { case 7: goto hit; default: r = 1; } break;
        case 2: { r = 2; hit: r += 10; break; }
        }
    else r = -1;
    return r;
}

static int labelled(int a, int b) {
    int r = 0;
again:
    switch (a) {
    case 1: switch (b) { case 7: goto hit; default: r += 1; } break;
    case 2: { r += 2; hit: r += 10; break; }
    }
    if (r < 10) { a = 2; goto again; }
    return r;
}

/* The tail moves out of its case and uses a variable declared before the label. */
static int tail_reads_head(int a) {
    int r = 0;
    switch (a) {
    case 1: goto hit;
    case 2: { int x = 2; r = x; hit: x = 5; r += x; break; }
    }
    return r;
}

static int tail_reads_bare_head(int a) {
    int r = 0;
    switch (a) {
    case 1: goto hit;
    case 2:; int x = 2; r = x; hit: x = 5; r += x; break;
    }
    return r;
}

static int tail_reads_array(int a) {
    int r = 0;
    switch (a) {
    case 1: goto hit;
    case 2: { int v[2]; v[0] = 3; r = v[0]; hit: v[1] = 4; r += v[1]; break; }
    }
    return r;
}

/* The moved tail jumps back to a label that stays in the switch. */
static int tail_jumps_back(int a) {
    int r = 0, n = 0;
    switch (a) {
    case 1: goto hit;
    case 2: { r += 2; hit: r += 10; if (n++ == 0) goto three; break; }
    case 3: { three: r += 100; break; }
    }
    return r;
}

/* The goto stands in the `if (setjmp(env))` of a case. */
static jmp_buf env;

static int from_setjmp(int a) {
    int r = 0;
    switch (a) {
    case 1:
        if (setjmp(env)) goto hit;
        else { r += 1; longjmp(env, 1); }
    case 2: { r += 2; hit: r += 10; break; }
    }
    return r;
}

/* The target falls through into the next case. */
static int target_falls(int a, int b) {
    int r = 0;
    switch (a) {
    case 1: switch (b) { case 7: goto hit; default: r = 1; } break;
    case 2: { r = 2; hit: r += 10; }
    case 3: r += 1000; break;
    }
    return r;
}

/* Three switches deep, in a loop, to a tail that continues the loop. */
static int three_deep(int n) {
    int r = 0, i = 0;
    while (i < n) {
        switch (i % 3) {
        case 0: switch (i) {
            default: switch (i) {
                case 3: goto hit;
                default: r += 1; break;
            }
            break;
        } break;
        case 1: { r += 2; hit: i++; r += 10; continue; }
        default: r += 100; break;
        }
        i++;
    }
    return r;
}

int main(void) {
    printf("%d %d %d\n", from_nested(1, 7), from_nested(1, 0), from_nested(2, 0));
    printf("%d %d %d\n", to_a_start_label(1, 7), to_a_start_label(1, 0), to_a_start_label(2, 0));
    printf("%d %d %d\n", to_a_bare_label(1, 7), to_a_bare_label(1, 0), to_a_bare_label(2, 0));
    printf("%d %d\n", while_body("abc"), while_body("zb"));
    printf("%d %d\n", for_body("axb"), for_body("abc"));
    printf("%d %d\n", do_body("axb"), do_body("abc"));
    printf("%d %d %d %d\n", if_arm(1, 7), if_arm(1, 0), if_arm(2, 0), if_arm(0, 0));
    printf("%d %d %d\n", labelled(1, 7), labelled(1, 0), labelled(2, 0));
    printf("%d %d\n", tail_reads_head(1), tail_reads_head(2));
    printf("%d %d\n", tail_reads_bare_head(1), tail_reads_bare_head(2));
    printf("%d %d\n", tail_reads_array(1), tail_reads_array(2));
    printf("%d %d %d\n", tail_jumps_back(1), tail_jumps_back(2), tail_jumps_back(3));
    printf("%d %d\n", from_setjmp(1), from_setjmp(2));
    printf("%d %d %d\n", target_falls(1, 7), target_falls(2, 0), target_falls(3, 0));
    printf("%d\n", three_deep(7));
    return 0;
}
