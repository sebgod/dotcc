#include <stdio.h>
#include <string.h>

/* fscanf reads its FILE as fgetc does: its end-of-file indicator, its bytes, and the
   character that ended an item kept for the next read (dotcc #474). */

static FILE *holding(const char *text) {
    FILE *t = tmpfile();
    if (t != NULL) {
        fputs(text, t);
        rewind(t);
    }
    return t;
}

int main(void) {
    FILE *t = holding("1 2\n3");
    if (t == NULL) {
        printf("no tmpfile\n");
        return 1;
    }

    int a = 0, runs = 0, sum = 0;
    while (runs < 10 && fscanf(t, "%d", &a) != EOF) {
        runs++;
        sum += a;
    }
    printf("until EOF: %d runs, sum %d, feof %d, ferror %d\n", runs, sum, feof(t) != 0, ferror(t) != 0);

    rewind(t);
    int n = fscanf(t, "%d", &a);
    long at = ftell(t);
    int next = fgetc(t);
    printf("one %%d: %d a=%d ftell=%ld then '%c'\n", n, a, at, next);
    fclose(t);

    t = holding("1 2\n3\n");
    int calls = 0, read = 0;
    while (!feof(t) && calls < 10) {
        calls++;
        if (fscanf(t, "%d", &a) == 1) read++;
    }
    printf("until feof: %d calls, %d read\n", calls, read);
    fclose(t);

    t = holding("h\xc3\xa9llo \xe2\x82\xac" "5");
    char word[32] = "";
    int used = 0;
    n = fscanf(t, "%31s%n", word, &used);
    printf("word: %d \"%s\" %d bytes, %%n %d\n", n, word, (int)strlen(word), used);
    n = fscanf(t, "%31s", word);
    printf("word: %d \"%s\" %d bytes, feof %d\n", n, word, (int)strlen(word), feof(t) != 0);
    n = fscanf(t, "%31s", word);
    printf("after the end: %d\n", n);
    fclose(t);

    /* A relative seek counts from where ftell says the stream is, not from the byte read too far. */
    t = holding("12\nXYZ");
    n = fscanf(t, "%d", &a);
    at = ftell(t);
    fseek(t, 1, SEEK_CUR);
    next = fgetc(t);
    printf("seek 1: %d a=%d ftell=%ld then '%c'\n", n, a, at, next);
    rewind(t);
    n = fscanf(t, "%d", &a);
    fseek(t, 0, SEEK_CUR);
    at = ftell(t);
    next = fgetc(t);
    printf("seek 0: %d a=%d ftell=%ld then %d\n", n, a, at, next);
    fclose(t);
    return 0;
}
