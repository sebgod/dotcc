#ifndef _INTTYPES_H
#define _INTTYPES_H

/* dotcc's <inttypes.h> (C99 7.8) — format-string macros for the
   <stdint.h> fixed-width types, plus greatest-width integer functions
   (DotCC.Libc/InttypesLib.cs). Includes <stdint.h> per the standard.

   Length modifiers below follow dotcc's LP64 model, as glibc and MSVC
   spell them: the 8 and 16-bit types take "hh" and "h" (printf narrows to
   them), the 32-bit ones no modifier, and the 64-bit / MAX / PTR types "ll".

   The d/i/o/u/x/X families all work (dotcc's printf formats %o as unsigned
   octal, including the `#` flag for a leading 0). */

#include <stdint.h>

/* ---- fprintf macros ---- */
#define PRId8   "hhd"
#define PRId16  "hd"
#define PRId32  "d"
#define PRId64  "lld"
#define PRIdMAX "lld"
#define PRIdPTR "lld"

#define PRIi8   "hhi"
#define PRIi16  "hi"
#define PRIi32  "i"
#define PRIi64  "lli"
#define PRIiMAX "lli"
#define PRIiPTR "lli"

#define PRIo8   "hho"
#define PRIo16  "ho"
#define PRIo32  "o"
#define PRIo64  "llo"
#define PRIoMAX "llo"
#define PRIoPTR "llo"

#define PRIu8   "hhu"
#define PRIu16  "hu"
#define PRIu32  "u"
#define PRIu64  "llu"
#define PRIuMAX "llu"
#define PRIuPTR "llu"

#define PRIx8   "hhx"
#define PRIx16  "hx"
#define PRIx32  "x"
#define PRIx64  "llx"
#define PRIxMAX "llx"
#define PRIxPTR "llx"

#define PRIX8   "hhX"
#define PRIX16  "hX"
#define PRIX32  "X"
#define PRIX64  "llX"
#define PRIXMAX "llX"
#define PRIXPTR "llX"

/* ---- fscanf macros ---- */
#define SCNd8   "hhd"
#define SCNd16  "hd"
#define SCNd32  "d"
#define SCNd64  "lld"
#define SCNdMAX "lld"
#define SCNdPTR "lld"

#define SCNi8   "hhi"
#define SCNi16  "hi"
#define SCNi32  "i"
#define SCNi64  "lli"
#define SCNiMAX "lli"
#define SCNiPTR "lli"

#define SCNo8   "hho"
#define SCNo16  "ho"
#define SCNo32  "o"
#define SCNo64  "llo"
#define SCNoMAX "llo"
#define SCNoPTR "llo"

#define SCNu8   "hhu"
#define SCNu16  "hu"
#define SCNu32  "u"
#define SCNu64  "llu"
#define SCNuMAX "llu"
#define SCNuPTR "llu"

#define SCNx8   "hhx"
#define SCNx16  "hx"
#define SCNx32  "x"
#define SCNx64  "llx"
#define SCNxMAX "llx"
#define SCNxPTR "llx"

/* ---- greatest-width integer functions ----
   imaxdiv_t is runtime-owned (Libc.imaxdiv_t); the body is for the IR only
   and must match it (RuntimeOwnedAggregateTests). */
typedef struct imaxdiv_t { intmax_t quot; intmax_t rem; } imaxdiv_t;
intmax_t imaxabs(intmax_t n);
imaxdiv_t imaxdiv(intmax_t num, intmax_t den);
intmax_t strtoimax(const char *nptr, char **endptr, int base);
uintmax_t strtoumax(const char *nptr, char **endptr, int base);

#endif
