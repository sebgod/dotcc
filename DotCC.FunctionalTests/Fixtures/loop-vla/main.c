/* A variable-length array declared in a loop is storage the loop uses again, also when the length changes from one pass
   to the next (GH #455). */
#include <stdio.h>
#include <string.h>
int main(void) {
    long t = 0;
    for (int i = 1; i < 200000; i++) { int n = i % 997 + 1; int a[n]; a[0] = 1; a[n - 1] = i; t += a[0] + a[n - 1]; }
    printf("%ld\n", t);
    for (int n = 1; n < 20000; n++) { char b[n]; memset(b, 'x', n); b[n - 1] = 0; t += strlen(b); }
    printf("%ld\n", t);
    for (int n = 20000; n > 1; n -= 7) { char *names[n]; names[n - 1] = "last"; names[0] = "first"; t += names[0][0] + names[n - 1][0]; }
    printf("%ld\n", t);
    for (int k = 1; k < 100000; k++) for (int a[k % 50 + 1], i = 0; i < 1; i++) { a[k % 50] = k; t += a[k % 50]; }
    printf("%ld\n", t);
    return 0;
}
