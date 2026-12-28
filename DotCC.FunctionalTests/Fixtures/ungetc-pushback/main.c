/* One pushback buffer per stream (dotcc #400): what ungetc pushes is seen by every reader, dropped
   by a seek and counted by ftell. Several bytes may be pushed, as glibc and musl take them. */
#include <stdio.h>
#include <string.h>

/* A fresh stream over "12 34", at its start. */
static FILE *file_of_numbers(void)
{
    FILE *f = tmpfile();
    fputs("12 34", f);
    rewind(f);
    return f;
}

int main(void)
{
    FILE *f;
    char buf[16];
    int a = 0, c, d, e;

    /* The two snippets of the issue: they print 1 and 72. */
    f = file_of_numbers();
    fgetc(f);
    ungetc('9', f);
    fseek(f, 0, SEEK_SET);
    printf("%c\n", fgetc(f));
    ungetc('7', f);
    fscanf(f, "%d", &a);
    printf("%d\n", a);
    printf("after the scan %ld\n", ftell(f));
    fclose(f);

    /* ftell and SEEK_CUR count the pushed byte. */
    f = file_of_numbers();
    fgetc(f);
    c = fgetc(f);
    ungetc(c, f);
    printf("ftell %ld\n", ftell(f));
    fseek(f, 0, SEEK_CUR);
    printf("then %c\n", fgetc(f));
    ungetc('9', f);
    fseek(f, 0, SEEK_END);
    printf("at the end %d\n", fgetc(f));
    fclose(f);

    /* Several bytes, last one first. */
    f = file_of_numbers();
    fgetc(f);
    ungetc('a', f);
    ungetc('b', f);
    ungetc('c', f);
    c = fgetc(f);
    d = fgetc(f);
    printf("%c%c", c, d);
    c = fgetc(f);
    d = fgetc(f);
    printf("%c%c\n", c, d);
    fclose(f);

    /* After a scan, which gives back the byte that ended it. */
    f = file_of_numbers();
    fscanf(f, "%d", &a);
    ungetc('Q', f);
    printf("ftell %ld\n", ftell(f));
    c = fgetc(f);
    d = fgetc(f);
    printf("[%c%c]\n", c, d);
    fclose(f);

    /* fread and fgets see it too. */
    f = file_of_numbers();
    ungetc('x', f);
    memset(buf, 0, sizeof buf);
    e = (int)fread(buf, 1, 3, f);
    printf("fread %d [%s]\n", e, buf);
    ungetc('y', f);
    fgets(buf, sizeof buf, f);
    printf("fgets [%s]\n", buf);

    /* ungetc clears the end-of-file indicator, and the next read past the end sets it. */
    printf("eof %d\n", fgetc(f));
    printf("feof %d\n", feof(f) != 0);
    ungetc('k', f);
    printf("feof %d\n", feof(f) != 0);
    c = fgetc(f);
    printf("%c feof %d\n", c, feof(f) != 0);
    c = fgetc(f);
    printf("%d feof %d\n", c, feof(f) != 0);

    /* EOF cannot be pushed, and nothing changes. */
    c = ungetc(EOF, f);
    printf("ungetc EOF %d feof %d\n", c, feof(f) != 0);

    /* A zero byte and a high one come back as they were. */
    rewind(f);
    c = ungetc(0, f);
    d = fgetc(f);
    printf("%d %d\n", c, d);
    c = ungetc(0xE9, f);
    d = fgetc(f);
    printf("%d %d\n", c, d);
    fclose(f);

    /* rewind drops the byte, as fseek does. */
    f = file_of_numbers();
    ungetc('9', f);
    rewind(f);
    printf("%c\n", fgetc(f));
    fclose(f);
    return 0;
}
