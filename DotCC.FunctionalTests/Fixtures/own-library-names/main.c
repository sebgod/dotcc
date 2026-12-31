/* A program may have functions and variables with the names of the C library's
   (C11 7.1.3 reserves those only as external names, or with the header that has
   them), and here they are its own in every unit that says so (GH #656). */
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>

int counted(void);
int formatted(void);
int shadowed(int (*printf)(int), int (*puts)(int));
int another(void);

static int twice(int x) { return 2 * x; }
static int next(int x) { return x + 1; }

int main(void)
{
    char text[32];
    char *copy = malloc(4);
    copy[0] = 'o';
    copy[1] = 'k';
    copy[2] = 0;
    sprintf(text, "%s %d", "library", 7);
    printf("%s %c%c\n", text, copy[0], copy[1]);
    free(copy);
    printf("%d\n", counted());
    printf("%d\n", formatted());
    printf("%d\n", shadowed(twice, next));
    printf("%d\n", another());
    return 0;
}
