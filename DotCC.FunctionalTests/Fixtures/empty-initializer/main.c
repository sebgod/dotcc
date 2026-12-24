#include <stdio.h>

/* C23 empty initializer `{}` — zero-initialize any object. dotcc lowers a
   scalar/struct to `= default`, a sized array to a zeroed stackalloc, and an
   empty compound literal `(T){}` to `default(T)`. */

struct Point { int x; int y; };

int main(void) {
    int n = {};
    struct Point p = {};
    int a[4] = {};
    struct Point q = (struct Point){};

    int sum = a[0] + a[1] + a[2] + a[3];
    printf("%d %d %d %d %d %d\n", n, p.x, p.y, sum, q.x, q.y);
    /* The array is zero each time its declaration is reached, whatever the last pass left there. */
    for (int i = 0; i < 3; i++) {
        int again[3] = {}, grid[2][2] = {};
        struct Point ps[2] = {};
        const char *names[2] = {};
        printf("%d %d %d %d\n", again[2], grid[1][1], ps[1].y, names[1] == 0);
        again[2] = grid[1][1] = ps[1].y = 7;
        names[1] = "left over";
    }
    return 0;
}
