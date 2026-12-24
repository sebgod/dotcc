/* Arrays in the code a longjmp comes back to: the branch that handles it, and a body that runs once for each return of
   setjmp (GH #455). */
#include <stdio.h>
#include <string.h>
#include <setjmp.h>
static jmp_buf env;
static int retry(void) {
    static int n = 0;
    int r = setjmp(env);
    { int big[1000] = { 1 }; big[3]++; n++; if (n < 5000) longjmp(env, big[0] + big[3]); printf("%d %d\n", n, big[3]); }
    return r;
}
int main(void) {
    if (setjmp(env) == 0) { char b[8] = "try"; printf("%s\n", b); longjmp(env, 1); }
    else { char c[16]; strcpy(c, "catch"); int v[3] = { 1, 2 }; printf("%s %d %d %d\n", c, v[0], v[1], v[2]); }
    printf("%d\n", retry());
    return 0;
}
