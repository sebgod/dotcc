#include <math.h>
#include <stdio.h>

/* C99 F.10.9.2: a NaN argument of fmin or fmax is missing data, so the other
   argument is the result. Only two NaNs give a NaN, which is printed through
   isnan because C libraries spell it differently. */
int main(void) {
    printf("%.1f %.1f\n", fmin(NAN, 1.0), fmax(2.0, NAN));

    printf("fmin  %.1f %.1f\n", fmin(NAN, 3.0), fmin(3.0, NAN));
    printf("fmax  %.1f %.1f\n", fmax(NAN, 3.0), fmax(3.0, NAN));
    printf("fminf %.1f %.1f\n", fminf(NAN, 4.0f), fminf(4.0f, NAN));
    printf("fmaxf %.1f %.1f\n", fmaxf(NAN, 4.0f), fmaxf(4.0f, NAN));

    printf("fmin  inf  %.1f %.1f\n", fmin(NAN, INFINITY), fmin(INFINITY, NAN));
    printf("fmax  inf  %.1f %.1f\n", fmax(NAN, INFINITY), fmax(INFINITY, NAN));
    printf("fminf inf  %.1f %.1f\n", fminf(NAN, INFINITY), fminf(INFINITY, NAN));
    printf("fmaxf inf  %.1f %.1f\n", fmaxf(NAN, INFINITY), fmaxf(INFINITY, NAN));

    printf("both %d %d %d %d\n",
           isnan(fmin(NAN, NAN)) != 0, isnan(fmax(NAN, NAN)) != 0,
           isnan(fminf(NAN, NAN)) != 0, isnan(fmaxf(NAN, NAN)) != 0);
    return 0;
}
