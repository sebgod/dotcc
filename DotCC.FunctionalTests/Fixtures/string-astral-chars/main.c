#include <stdio.h>
#include <string.h>
#include <uchar.h>

/* A source character past U+FFFF is one character in every kind of literal: four UTF-8
   bytes, two UTF-16 units, one UTF-32 unit. */

static void bytes(const char *label, const char *s) {
    printf("%s:", label);
    for (; *s; s++) printf(" %02x", (unsigned char)*s);
    puts("");
}

int main(void) {
    char s[] = "😀";
    printf("%d %d %d\n", (int)sizeof "😀", (int)sizeof s, (int)strlen("a😀b"));
    bytes("plain", "a😀b");
    bytes("after a byte escape", "\xff😀");
    bytes("joined", "x" "😀" "é漢");
    char fixed[8] = "😀";
    printf("%d %02x %d\n", (int)strlen(fixed), (unsigned char)fixed[3], fixed[4]);
    printf("🎉 %d %s\n", 3, "😀");

    printf("%x %x\n", (unsigned)U'😀', (unsigned)U'漢');
    char16_t u[] = u"😀"; printf("%d %x %x\n", (int)(sizeof u / sizeof *u), u[0], u[1]);
    char32_t w[] = U"😀x"; printf("%d %x\n", (int)(sizeof w / sizeof *w), (unsigned)w[0]);

    /* A plain constant holds the character's bytes, as gcc has it. */
    printf("%x %x\n", (unsigned)'😀', (unsigned)'é');
    return 0;
}
