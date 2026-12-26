#ifndef _WCHAR_H
#define _WCHAR_H

/* dotcc's <wchar.h> — C99 7.24 extended multibyte/wide-character utilities.

   wchar_t is dotcc's wide character type. dotcc commits to the MSVC shape: an
   unsigned 16-bit UTF-16 code unit, lowered to C# `char` (also a 16-bit UTF-16
   code unit) exactly like char16_t. So `wchar_t*` arithmetic walks 2 bytes, the
   `L"…"` / `L'…'` literals carry real UTF-16, and a wchar_t string bridges to C#
   `string`/`Span<char>`.

   This is a deliberate, documented ABI choice — the same flavour as dotcc's LP64
   and little-endian commitments (see __SIZEOF_WCHAR_T__ == 2). On gcc/Linux
   wchar_t is instead a 32-bit type, so the same source diverges there; dotcc's
   differential test harness opts the gcc oracle out per fixture (the MSVC oracle,
   whose wchar_t is also 16-bit, validates the snapshot).

   wchar_t needs no typedef here: it is pre-registered as a known type name in
   dotcc's TypeNameRewriter (Compiler.PredefinedTypeNames) and resolves straight
   to the WChar primitive (-> C# char) in IrBuilder. This header exists so that
   `#include <wchar.h>` resolves, declares the wide-string library, and documents
   the support.

   The wide-string library, wide character/line I/O, and wide formatted I/O are all
   provided (see the prototypes below): dotcc's narrow encoding is UTF-8, so wide I/O
   is a UTF-8<->UTF-16 conversion against the same byte streams <stdio.h> uses, and
   the wide printf forms format into wide characters and write a stream as UTF-8; the
   scanf engine reads a wide format and a wide source as they stand.

   NOT provided (out of scope): the explicit multibyte<->wide conversion model
   (mbrtowc / wcrtomb / mbsrtowcs / mbstate_t and the <uchar.h> mbrtoc16/c16rtomb
   family) — dotcc has no locale/multibyte machinery beyond the implicit UTF-8<->UTF-16
   bridge. char32_t stays out too (see <uchar.h>). */

#include <stddef.h>   /* size_t */
#include <stdio.h>    /* FILE (for the wide stream I/O below) */

/* wint_t — an integer type able to hold any wchar_t value plus WEOF. dotcc uses
   a plain (signed) int with WEOF == -1, mirroring how <stdio.h> models EOF, so
   the `c == WEOF` end-of-input idiom works. (MSVC instead makes wint_t a 16-bit
   unsigned short with WEOF == 0xFFFF; the comparison is internally consistent
   either way — only printing WEOF's raw numeric value would diverge.) */
typedef int wint_t;

#define WEOF      (-1)
#ifndef WCHAR_MIN
#define WCHAR_MIN 0
#endif
#ifndef WCHAR_MAX
#define WCHAR_MAX 0xffff
#endif

/* Wide-string library — the 16-bit siblings of the <string.h> str and mem
   functions. Implementations live in DotCC.Libc/WcharLib.cs, spliced into every emitted
   program via the embedded-resource runtime block. As in <string.h>, the signatures are
   C's: lengths are size_t, and what is only read is const. */

/* Length / comparison / copy. */
size_t wcslen(const wchar_t* s);
int wcscmp(const wchar_t* a, const wchar_t* b);
int wcsncmp(const wchar_t* a, const wchar_t* b, size_t n);
int wcscoll(const wchar_t* a, const wchar_t* b);
wchar_t* wcscpy(wchar_t* restrict dst, const wchar_t* restrict src);
wchar_t* wcsncpy(wchar_t* restrict dst, const wchar_t* restrict src, size_t n);

/* Concatenation. */
wchar_t* wcscat(wchar_t* restrict dst, const wchar_t* restrict src);
wchar_t* wcsncat(wchar_t* restrict dst, const wchar_t* restrict src, size_t n);

/* Search. */
wchar_t* wcschr(const wchar_t* s, wchar_t c);
wchar_t* wcsrchr(const wchar_t* s, wchar_t c);
wchar_t* wcsstr(const wchar_t* haystack, const wchar_t* needle);
size_t wcsspn(const wchar_t* s, const wchar_t* accept);
size_t wcscspn(const wchar_t* s, const wchar_t* reject);
wchar_t* wcspbrk(const wchar_t* s, const wchar_t* accept);

/* Tokenize — reentrant by signature (explicit wchar_t** save slot, unlike the
   stateful narrow strtok). */
wchar_t* wcstok(wchar_t* restrict str, const wchar_t* restrict delim, wchar_t** restrict saveptr);

/* Wide memory — counts are in wchar_t units, not bytes. */
wchar_t* wmemcpy(wchar_t* restrict dst, const wchar_t* restrict src, size_t n);
wchar_t* wmemmove(wchar_t* dst, const wchar_t* src, size_t n);
wchar_t* wmemset(wchar_t* dst, wchar_t c, size_t n);
int wmemcmp(const wchar_t* a, const wchar_t* b, size_t n);
wchar_t* wmemchr(const wchar_t* s, wchar_t c, size_t n);

/* Wide -> number (transcode the ASCII run + delegate to the byte cores). */
long wcstol(const wchar_t* restrict nptr, wchar_t** restrict endptr, int base);
long wcstoll(const wchar_t* restrict nptr, wchar_t** restrict endptr, int base);
unsigned long wcstoul(const wchar_t* restrict nptr, wchar_t** restrict endptr, int base);
unsigned long wcstoull(const wchar_t* restrict nptr, wchar_t** restrict endptr, int base);
double wcstod(const wchar_t* restrict nptr, wchar_t** restrict endptr);
float wcstof(const wchar_t* restrict nptr, wchar_t** restrict endptr);
long double wcstold(const wchar_t* restrict nptr, wchar_t** restrict endptr);

/* Wide character / line I/O. dotcc's narrow encoding is UTF-8, so these convert
   UTF-8<->UTF-16 against the same byte streams the <stdio.h> functions use. */
wint_t   fputwc(wchar_t c, FILE* stream);
wint_t   putwc(wchar_t c, FILE* stream);
wint_t   putwchar(wchar_t c);
int      fputws(const wchar_t* restrict s, FILE* restrict stream);
wint_t   fgetwc(FILE* stream);
wint_t   getwc(FILE* stream);
wint_t   getwchar(void);
wint_t   ungetwc(wint_t c, FILE* stream);
wchar_t* fgetws(wchar_t* restrict s, int n, FILE* restrict stream);

/* Wide formatted I/O. The printf forms format into wide characters, so their counts
   are wide characters, and write a stream as UTF-8; the scanf forms read it as it stands, and count widths and %n in
   wide characters. A wide %s/%c argument is a wchar_t*. swprintf bounds the
   write to n wide chars including the NUL (returning negative on overflow, per C —
   unlike snprintf). */
int wprintf(const wchar_t* restrict fmt, ...);
int fwprintf(FILE* restrict stream, const wchar_t* restrict fmt, ...);
int swprintf(wchar_t* restrict s, size_t n, const wchar_t* restrict fmt, ...);
int wscanf(const wchar_t* restrict fmt, ...);
int fwscanf(FILE* restrict stream, const wchar_t* restrict fmt, ...);
int swscanf(const wchar_t* restrict src, const wchar_t* restrict fmt, ...);

#endif
