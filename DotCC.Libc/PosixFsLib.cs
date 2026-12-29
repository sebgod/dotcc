#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;

namespace DotCC.Libc;

/// <summary>
/// The POSIX filesystem surface beyond <c>&lt;stdio.h&gt;</c> streams:
/// <c>&lt;dirent.h&gt;</c> directory iteration, <c>open</c>, and the
/// <c>&lt;unistd.h&gt;</c>/<c>&lt;sys/stat.h&gt;</c> path operations
/// (<c>mkdir</c>/<c>rmdir</c>/<c>unlink</c>/<c>chdir</c>/<c>getcwd</c>/…). Present
/// so portable Unix C (chibi-scheme's <c>(chibi filesystem)</c>) compiles AND
/// behaves over <see cref="System.IO"/>.
/// </summary>
/// <remarks>
/// Mappings are faithful where .NET has the primitive (directory enumeration,
/// create/delete, cwd, symlinks). Where .NET has no managed API but the OS does,
/// the call forwards to the real primitive behind an <see cref="OperatingSystem"/>
/// switch — <c>link</c> (hard links) routes to <c>link(2)</c> on POSIX and
/// <c>CreateHardLinkW</c> on Windows. These P/Invokes are blittable
/// (pointers + <c>int</c>), so <c>[DllImport]</c> emits a direct AOT-clean call
/// with no marshalling stub, and — unlike <c>[LibraryImport]</c> — needs no
/// source generator, so it survives the runtime-block splice into the functional
/// tests' generator-less Roslyn compilation. <c>flock</c> (advisory locks) is a
/// success no-op — a single managed process never self-contends, and portable
/// code already tolerates the absence of a cross-process guarantee. <c>chmod</c>
/// is best-effort (Unix mode bits via
/// <see cref="File.SetUnixFileMode(string, UnixFileMode)"/> where the host
/// supports it, else a no-op success).
/// </remarks>
public static unsafe partial class Libc
{
    // ---- <dirent.h> --------------------------------------------------------

    /// <summary>Per-open-directory state behind a <c>DIR*</c> token. The token
    /// is a tiny native allocation whose address keys this table; the dirent
    /// buffer is reused across <c>readdir</c> calls (C's "may be overwritten by
    /// the next call" contract).</summary>
    private sealed class DirState
    {
        public required string[] Names;
        /// <summary>Each entry's <c>d_type</c> (a <c>DT_*</c> value), parallel to <see cref="Names"/>.</summary>
        public required byte[] Types;
        public int Pos;
        public byte* Dirent;
    }

    /// <summary><c>&lt;dirent.h&gt;</c>'s <c>d_type</c> values (Linux's) for what .NET's enumeration
    /// tells apart: a symbolic link, a directory, a regular file.</summary>
    private const byte DtDir = 4, DtReg = 8, DtLnk = 10;

    /// <summary>The offset of <c>d_type</c> in <c>struct dirent</c>: after <c>d_name[256]</c> and
    /// <c>unsigned long d_ino</c>.</summary>
    private const int DType = 264;

    private static readonly Dictionary<nint, DirState> _dirs = new();
    private static readonly System.Threading.Lock _dirsLock = new();   // qualified: a user type may be named `Lock`

    // struct dirent (see include/dirent.h): d_name is FIRST, offset 0, 256 bytes.
    private const int DName = 256;

    /// <summary><c>opendir(name)</c> — snapshot the directory's entries (".",
    /// ".." then the real names, like POSIX) and return a <c>DIR*</c> token, or
    /// <c>null</c> (ENOENT/ENOTDIR) if it can't be read.</summary>
    public static void* opendir(byte* name)
    {
        if (name == null) { errno = ENOENT; return null; }
        var path = HostPath(name);
        string[] names;
        byte[] types;
        try
        {
            if (!Directory.Exists(path)) { errno = ENOENT; return null; }
            // The enumeration carries each entry's attributes, so d_type costs no stat.
            var entries = new DirectoryInfo(path).GetFileSystemInfos();
            names = new string[entries.Length + 2];
            types = new byte[entries.Length + 2];
            names[0] = ".";
            names[1] = "..";
            types[0] = types[1] = DtDir;
            for (var i = 0; i < entries.Length; i++)
            {
                var attrs = entries[i].Attributes;
                names[i + 2] = entries[i].Name;
                types[i + 2] = (attrs & FileAttributes.ReparsePoint) != 0 && entries[i].LinkTarget is not null ? DtLnk
                    : (attrs & FileAttributes.Directory) != 0 ? DtDir
                    : DtReg;
            }
        }
        catch (UnauthorizedAccessException) { errno = EACCES; return null; }
        catch (IOException) { errno = EIO; return null; }
        var token = (byte*)NativeMemory.Alloc(8);
        var buf = (byte*)NativeMemory.AllocZeroed((nuint)DName + 16);
        lock (_dirsLock) { _dirs[(nint)token] = new DirState { Names = names, Types = types, Dirent = buf }; }
        return token;
    }

    /// <summary><c>readdir(dirp)</c> — fill and return the reused
    /// <c>struct dirent</c> for the next entry (its <c>d_name</c> at offset 0),
    /// or <c>null</c> at end-of-directory / for an unknown token.</summary>
    public static void* readdir(void* dirp)
    {
        DirState? st;
        lock (_dirsLock) { _dirs.TryGetValue((nint)dirp, out st); }
        if (st == null || st.Pos >= st.Names.Length) { return null; }
        var nm = st.Names[st.Pos];
        new Span<byte>(st.Dirent, DName).Clear();
        var n = Encoding.UTF8.GetBytes(nm, new Span<byte>(st.Dirent, DName - 1));
        st.Dirent[n] = 0;
        st.Dirent[DType] = st.Types[st.Pos++];
        return st.Dirent;
    }

    /// <summary><c>closedir(dirp)</c> — release the token, its dirent buffer and
    /// state. Returns 0, or -1 (EBADF) for an unknown token.</summary>
    public static int closedir(void* dirp)
    {
        DirState? st;
        lock (_dirsLock)
        {
            if (!_dirs.Remove((nint)dirp, out st)) { errno = EBADF; return -1; }
        }
        NativeMemory.Free(st!.Dirent);
        NativeMemory.Free(dirp);
        return 0;
    }

    /// <summary><c>utimes(path, times)</c> (POSIX <c>&lt;sys/time.h&gt;</c>): set the access and
    /// modification times of a file or directory from two <c>struct timeval</c>s (seconds and
    /// microseconds since the epoch), or both to now when <paramref name="times"/> is null.
    /// Returns 0, or -1 with errno ENOENT, EACCES or EIO.</summary>
    public static int utimes(byte* path, void* times)
    {
        if (path == null) { errno = EFAULT; return -1; }
        var p = HostPath(path);
        var now = DateTime.UtcNow;
        var t = (long*)times;
        DateTime At(int i) => DateTime.UnixEpoch.AddTicks(t[2 * i] * TimeSpan.TicksPerSecond + t[2 * i + 1] * 10);
        var atime = t == null ? now : At(0);
        var mtime = t == null ? now : At(1);
        try
        {
            if (Directory.Exists(p))
            {
                Directory.SetLastAccessTimeUtc(p, atime);
                Directory.SetLastWriteTimeUtc(p, mtime);
            }
            else if (File.Exists(p))
            {
                File.SetLastAccessTimeUtc(p, atime);
                File.SetLastWriteTimeUtc(p, mtime);
            }
            else { errno = ENOENT; return -1; }
            return 0;
        }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>rewinddir(dirp)</c> — restart iteration from the first entry
    /// of the snapshot taken at <c>opendir</c>.</summary>
    public static void rewinddir(void* dirp)
    {
        lock (_dirsLock) { if (_dirs.TryGetValue((nint)dirp, out var st)) { st.Pos = 0; } }
    }

    // ---- <fcntl.h> open ----------------------------------------------------

    /// <summary><c>open(path, flags)</c> — see the 3-arg overload; the mode is
    /// only consulted when O_CREAT actually creates the file.</summary>
    public static int open(byte* path, int flags) => open(path, flags, 0);

    /// <summary><c>open</c> as chibi emits it — <c>flags</c>/<c>mode</c> arrive at
    /// the width its <c>sexp_sint_value</c> produced (<c>long</c>). open is
    /// variadic in C; this is the concrete arity dotcc resolves against.</summary>
    public static int open(byte* path, long flags, long mode) => open(path, (int)flags, (int)mode);

    /// <summary><c>open(path, flags, mode)</c> — open/create a file and return a
    /// dotcc fd (a FileSlot index, same space as <c>fileno</c>), or -1. The O_*
    /// access/creation flags (see &lt;fcntl.h&gt;) map to .NET FileMode/Access;
    /// O_CREAT applies <paramref name="mode"/> best-effort via chmod.</summary>
    public static int open(byte* path, int flags, int mode)
    {
        if (path == null) { errno = ENOENT; return -1; }
        var p = HostPath(path);
        const int oCreat = 0x40, oExcl = 0x80, oTrunc = 0x200, oAppend = 0x400;
        var access = (flags & 0x3) switch
        {
            0x1 => FileAccess.Write,
            0x2 => FileAccess.ReadWrite,
            _ => FileAccess.Read,
        };
        FileMode fmode;
        if ((flags & oCreat) != 0 && (flags & oExcl) != 0) { fmode = FileMode.CreateNew; }
        else if ((flags & oCreat) != 0 && (flags & oTrunc) != 0) { fmode = FileMode.Create; }
        else if ((flags & oAppend) != 0) { fmode = (flags & oCreat) != 0 ? FileMode.Append : FileMode.Append; }
        else if ((flags & oTrunc) != 0) { fmode = FileMode.Truncate; }
        else if ((flags & oCreat) != 0) { fmode = FileMode.OpenOrCreate; }
        else { fmode = FileMode.Open; }
        // FileMode.Append demands write-only access in .NET.
        if (fmode == FileMode.Append) { access = FileAccess.Write; }
        try
        {
            var stream = new FileStream(p, fmode, access, FileShare.ReadWrite | FileShare.Delete);
            var fd = RegisterFileSlot(stream);
            if ((flags & oCreat) != 0 && mode != 0) { TrySetUnixMode(p, mode); }
            return fd;
        }
        catch (FileNotFoundException) { errno = ENOENT; return -1; }
        catch (DirectoryNotFoundException) { errno = ENOENT; return -1; }
        catch (IOException) when ((flags & oExcl) != 0 && File.Exists(p)) { errno = EEXIST; return -1; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (ArgumentException) { errno = EINVAL; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    // ---- path operations (<unistd.h> / <sys/stat.h> / <stdlib.h>) ----------

    /// <summary><c>mkdir(path, mode)</c> — create a directory; 0 on success, -1
    /// (EEXIST if it already exists, else EIO/EACCES). <paramref name="mode"/>
    /// is applied best-effort.</summary>
    public static int mkdir(byte* path, uint mode)
    {
        var p = HostPath(path);
        if (Directory.Exists(p) || File.Exists(p)) { errno = EEXIST; return -1; }
        try { Directory.CreateDirectory(p); TrySetUnixMode(p, (int)mode); return 0; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>rmdir(path)</c> — remove an empty directory; 0 on success, -1
    /// (ENOENT/ENOTDIR/EIO; a non-empty directory yields EEXIST, the closest
    /// errno dotcc carries to ENOTEMPTY).</summary>
    public static int rmdir(byte* path)
    {
        var p = HostPath(path);
        if (!Directory.Exists(p)) { errno = File.Exists(p) ? ENOTDIR : ENOENT; return -1; }
        try { Directory.Delete(p, recursive: false); return 0; }
        catch (IOException) { errno = EEXIST; return -1; }   // not empty
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
    }

    /// <summary><c>unlink(path)</c> — remove a file; 0 on success, -1
    /// (ENOENT/EACCES/EIO).</summary>
    public static int unlink(byte* path)
    {
        var p = HostPath(path);
        if (!File.Exists(p)) { errno = ENOENT; return -1; }
        try { File.Delete(p); return 0; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>chdir(path)</c> — change the working directory; 0 on success,
    /// -1 (ENOENT/EACCES).</summary>
    public static int chdir(byte* path)
    {
        var p = HostPath(path);
        if (!Directory.Exists(p)) { errno = ENOENT; return -1; }
        try { Directory.SetCurrentDirectory(p); return 0; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (PathTooLongException) { errno = ENAMETOOLONG; return -1; }   // past MAX_PATH without long-path support
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>getcwd(buf, size)</c> — copy the working directory into
    /// <paramref name="buf"/> (NUL-terminated) and return it, or <c>null</c>
    /// (ERANGE) if it doesn't fit. A <c>null</c> buf allocates a buffer (the GNU
    /// extension chibi relies on); the caller frees it.</summary>
    public static byte* getcwd(byte* buf, ulong size)
    {
        var cwd = ViewPath(Directory.GetCurrentDirectory());
        var need = Encoding.UTF8.GetByteCount(cwd) + 1;
        if (buf == null) { buf = (byte*)NativeMemory.Alloc((nuint)need); size = (ulong)need; }
        else if ((ulong)need > size) { errno = ERANGE; return null; }
        var n = Encoding.UTF8.GetBytes(cwd, new Span<byte>(buf, (int)size));
        buf[n] = 0;
        return buf;
    }

    /// <summary><c>chmod(path, mode)</c> — set Unix permission bits best-effort
    /// (a no-op success where the host doesn't support them). Returns 0, or -1
    /// (ENOENT) if the path doesn't exist.</summary>
    public static int chmod(byte* path, uint mode)
    {
        var p = HostPath(path);
        if (!File.Exists(p) && !Directory.Exists(p)) { errno = ENOENT; return -1; }
        TrySetUnixMode(p, (int)mode);
        return 0;
    }

    /// <summary><c>symlink(target, linkpath)</c> — create a symbolic link; 0 on
    /// success, -1 (EEXIST/EACCES/EIO).</summary>
    public static int symlink(byte* target, byte* linkpath)
    {
        var tgt = HostPath(target);
        var lnk = HostPath(linkpath);
        try { File.CreateSymbolicLink(lnk, tgt); return 0; }
        catch (IOException) when (File.Exists(lnk) || Directory.Exists(lnk)) { errno = EEXIST; return -1; }
        catch (UnauthorizedAccessException) { errno = EACCES; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>readlink(path, buf, bufsiz)</c> — write the symlink target
    /// (NOT NUL-terminated, per POSIX) into <paramref name="buf"/>, truncated to
    /// <paramref name="bufsiz"/>; returns the byte count, or -1 (EINVAL if the
    /// path is not a symlink).</summary>
    public static long readlink(byte* path, byte* buf, ulong bufsiz)
    {
        var p = HostPath(path);
        string? target;
        try { target = (File.Exists(p) ? new FileInfo(p) : (FileSystemInfo)new DirectoryInfo(p)).LinkTarget; }
        catch (IOException) { errno = EIO; return -1; }
        if (target == null) { errno = EINVAL; return -1; }
        var bytes = Encoding.UTF8.GetBytes(ViewPath(target));
        var n = Math.Min(bytes.Length, (int)bufsiz);
        new Span<byte>(bytes, 0, n).CopyTo(new Span<byte>(buf, n));
        return n;
    }

    /// <summary><c>link(oldpath, newpath)</c> — create a hard link
    /// <paramref name="newpath"/> to the existing file <paramref name="oldpath"/>.
    /// .NET has no managed hard-link API, so this forwards to the real OS
    /// primitive: <c>link(2)</c> on POSIX, <c>CreateHardLinkW</c> on Windows.
    /// 0 on success, -1 with <c>errno</c> set (EEXIST/ENOENT/EACCES/EXDEV/…) on
    /// failure.</summary>
    public static int link(byte* oldpath, byte* newpath)
    {
        if (OperatingSystem.IsWindows())
        {
            // CreateHardLinkW(newLink, existingFile, NULL): note the argument
            // order is the reverse of POSIX link(oldpath=existing, newpath=new).
            // `fixed` on a managed string pins its (NUL-terminated) UTF-16
            // buffer, so the W API gets a `char*` with no string marshalling —
            // the signature stays blittable and AOT-clean.
            var existing = HostPath(oldpath);
            var newLink = HostPath(newpath);
            fixed (char* e = existing)
            fixed (char* n = newLink)
            {
                if (CreateHardLinkW(n, e, null) != 0) { return 0; }
            }
            errno = Win32ToErrno(Marshal.GetLastWin32Error());
            return -1;
        }
        // POSIX link(2): the C strings pass straight through — already UTF-8 and
        // NUL-terminated, exactly what the syscall wants.
        if (PosixLink(oldpath, newpath) == 0) { return 0; }
        errno = Marshal.GetLastPInvokeError();
        return -1;
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int PosixLink(byte* oldpath, byte* newpath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true)]
    private static extern int CreateHardLinkW(char* lpFileName, char* lpExistingFileName, void* lpSecurityAttributes);

    /// <summary>Map the handful of Win32 error codes the filesystem primitives
    /// raise onto the matching POSIX <c>errno</c> value, so cross-platform C code
    /// comparing <c>errno</c> against EEXIST/ENOENT/… behaves the same on Windows
    /// as on Unix. Unmapped codes fall back to EPERM ("operation not
    /// permitted").</summary>
    private static int Win32ToErrno(int err) => err switch
    {
        2 or 3 => ENOENT,    // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
        5 => EACCES,         // ERROR_ACCESS_DENIED
        17 => EXDEV,         // ERROR_NOT_SAME_DEVICE
        80 or 183 => EEXIST, // ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS
        _ => EPERM,
    };

    /// <summary>The most symbolic links one <see cref="realpath"/> call follows before it
    /// gives up with ELOOP (glibc's limit).</summary>
    private const int MaxLinksFollowed = 40;

    /// <summary><c>realpath(path, resolved)</c>: the absolute path of an EXISTING file or
    /// directory with every symbolic link resolved, without ".", ".." or doubled separators.
    /// Writes into <paramref name="resolved"/> (or allocates when it's <c>null</c>, the
    /// GNU/POSIX.1-2008 form) and returns it, or <c>null</c> with errno EINVAL (NULL path),
    /// ENOENT (empty path, missing name, dangling link), ENOTDIR (a file used as a directory),
    /// EACCES, ELOOP (more than 40 links), ENAMETOOLONG or EIO.
    /// <para>On Unix each ".." applies after the links before it are followed, as POSIX says.
    /// On Windows ".." is first removed from the text of <paramref name="path"/>
    /// (<see cref="Path.GetFullPath(string)"/>), because Windows does so before it opens a
    /// file: "link\.." names the directory holding the link, the one <c>open</c> and
    /// <c>fopen</c> reach. A link's target is collapsed the same way, against the directory the
    /// link is in, before it is followed. A link or junction to a volume name
    /// (<c>Volume{GUID}</c>, a volume mounted in a folder) is kept by name, as POSIX keeps a
    /// mount point.</para></summary>
    public static byte* realpath(byte* path, byte* resolved)
    {
        if (path == null) { errno = EINVAL; return null; }
        var p = HostPath(path);
        if (p.Length == 0) { errno = ENOENT; return null; }
        var windows = OperatingSystem.IsWindows();
        var start = string.Empty;
        try
        {
            if (windows) { p = Path.GetFullPath(p); }
            else if (p[0] != '/') { start = Directory.GetCurrentDirectory(); }
        }
        catch (ArgumentException) { errno = EINVAL; return null; }
        catch (PathTooLongException) { errno = ENAMETOOLONG; return null; }
        catch (UnauthorizedAccessException) { errno = EACCES; return null; }
        catch (IOException) { errno = ENOENT; return null; }   // the working directory is gone

        var full = ResolveLinks(p, start, windows, LookUpName, out var error);
        if (full == null) { errno = error; return null; }
        var shown = ViewPath(full);
        var need = Encoding.UTF8.GetByteCount(shown) + 1;
        if (resolved == null) { resolved = (byte*)NativeMemory.Alloc((nuint)need); }
        var n = Encoding.UTF8.GetBytes(shown, new Span<byte>(resolved, need));
        resolved[n] = 0;
        return resolved;
    }

    /// <summary>The walk behind <see cref="realpath"/>: take <paramref name="path"/> one
    /// component at a time, putting a link's target in front of what is still to do.
    /// <paramref name="start"/> is the directory a relative path begins at (already free of
    /// links). <paramref name="windows"/> picks the root and separator rules.
    /// <paramref name="lookup"/> says what one name is: an errno (0 when it exists), whether
    /// it is a directory, and the target when it is a symbolic link. Returns the resolved
    /// path, or <c>null</c> with <paramref name="error"/> set to the errno.</summary>
    internal static string? ResolveLinks(
        string path, string start, bool windows,
        Func<string, (int Error, bool IsDirectory, string? Target)> lookup, out int error)
    {
        var separator = windows ? '\\' : '/';
        var todo = new Stack<string>();   // the next component is on top
        var done = start;
        var links = 0;
        Enter(path);

        while (todo.TryPop(out var name))
        {
            if (name.Length == 0 || name == ".") { continue; }
            if (name == "..")
            {
                if (windows) { done = Path.GetDirectoryName(done) ?? done; }
                else { done = done[..Math.Max(done.LastIndexOf('/'), 1)]; }
                continue;
            }
            var next = done.EndsWith(separator) ? done + name : done + separator + name;
            var (failed, isDirectory, target) = lookup(next);
            if (failed != 0) { error = failed; return null; }
            if (target != null && !(windows && IsVolumeNameTarget(target)))
            {
                if (++links > MaxLinksFollowed) { error = ELOOP; return null; }
                // Windows applies a target's ".." to the text, from the link's directory, before
                // it follows any link the text names. This also puts "\x" on that link's drive.
                if (windows) { target = Path.GetFullPath(target, done); }
                Enter(target);   // a relative target goes on from the link's own directory
                continue;
            }
            // Anything left, even the empty name of a trailing slash, needs a directory here.
            if (!isDirectory && todo.Count > 0) { error = ENOTDIR; return null; }
            done = next;
        }

        // A path that ends at its root has had no name looked up (a drive that is not there).
        var bare = windows ? Path.GetPathRoot(done) : "/";
        error = done == bare ? lookup(done).Error : 0;
        return error == 0 ? done : null;

        // Queue the components of a path or link target; an absolute one restarts at its root.
        void Enter(string text)
        {
            var anchor = windows ? Path.GetPathRoot(text) ?? string.Empty
                : text.StartsWith('/') ? "/" : string.Empty;
            if (anchor.Length > 0) { done = anchor; }
            var names = text[anchor.Length..].Split(windows ? new[] { '\\', '/' } : new[] { '/' });
            for (var i = names.Length - 1; i >= 0; i--) { todo.Push(names[i]); }
        }
    }

    /// <summary>Whether a Windows link target names a volume by its GUID
    /// (<c>Volume{GUID}\...</c>, with or without <c>\\?\</c> or <c>\??\</c> in front).
    /// <see cref="FileSystemInfo.LinkTarget"/> drops the prefix of a junction, and what is left
    /// is not a relative path.</summary>
    internal static bool IsVolumeNameTarget(string target)
    {
        var name = target.AsSpan();
        if (name.StartsWith(@"\\?\") || name.StartsWith(@"\??\")) { name = name[4..]; }
        const string prefix = "Volume";
        var end = name.IndexOf('\\');
        if (end >= 0) { name = name[..end]; }
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name[prefix.Length..], "B", out _);
    }

    /// <summary>What one name on the host is, for <see cref="ResolveLinks"/>. The name is a
    /// link only when it has a link target: a Windows cloud placeholder or app alias is a
    /// reparse point but an ordinary file.</summary>
    private static (int Error, bool IsDirectory, string? Target) LookUpName(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            var target = (attributes & FileAttributes.ReparsePoint) != 0 ? new FileInfo(path).LinkTarget : null;
            return (0, (attributes & FileAttributes.Directory) != 0, target);
        }
        catch (FileNotFoundException) { return (ENOENT, false, null); }
        catch (DirectoryNotFoundException) { return (ENOENT, false, null); }
        catch (PathTooLongException) { return (ENAMETOOLONG, false, null); }
        catch (UnauthorizedAccessException) { return (EACCES, false, null); }
        catch (IOException) { return (EIO, false, null); }
    }

    // ---- <sys/file.h> ------------------------------------------------------

    /// <summary><c>flock(fd, operation)</c> — advisory locking; a success no-op
    /// (see the class remarks). Always 0.</summary>
    public static int flock(int fd, int operation) => 0;

    // ---- more <unistd.h> ---------------------------------------------------

    /// <summary><c>access(path, mode)</c> — 0 when the path exists and the
    /// requested access is plausible (W_OK denied on a read-only file), else -1
    /// (ENOENT/EACCES). X_OK/R_OK can't be checked portably, so existence
    /// suffices for them.</summary>
    public static int access(byte* path, int mode)
    {
        var p = HostPath(path);
        var isFile = File.Exists(p);
        if (!isFile && !Directory.Exists(p)) { errno = ENOENT; return -1; }
        const int wOk = 2;
        if ((mode & wOk) != 0 && isFile)
        {
            try { if ((File.GetAttributes(p) & FileAttributes.ReadOnly) != 0) { errno = EACCES; return -1; } }
            catch (IOException) { errno = EIO; return -1; }
        }
        return 0;
    }

    /// <summary><c>chown(path, owner, group)</c> — change file ownership. POSIX
    /// <c>chown(2)</c> on Unix (faithful: a non-root caller can only chown to its
    /// own uid/gid, else EPERM — a real result, not a faked 0). Windows has no
    /// uid/gid model, so it's a no-op success on an existing path (-1 ENOENT if
    /// the path is missing, matching what POSIX would report first).</summary>
    public static int chown(byte* path, uint owner, uint group)
    {
        if (OperatingSystem.IsWindows())
        {
            var p = HostPath(path);
            if (!File.Exists(p) && !Directory.Exists(p)) { errno = ENOENT; return -1; }
            return 0;
        }
        if (PosixChown(path, owner, group) == 0) { return 0; }
        errno = Marshal.GetLastPInvokeError();
        return -1;
    }

    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int PosixChown(byte* path, uint owner, uint group);

    /// <summary><c>ftruncate(fd, length)</c> — resize the fd's backing file to
    /// <paramref name="length"/> bytes; 0 on success, -1 (EBADF/EINVAL).</summary>
    public static int ftruncate(int fd, long length)
    {
        var s = SlotByFd(fd);
        if (s?.Stream is not { CanSeek: true, CanWrite: true } st) { errno = EBADF; return -1; }
        try { st.SetLength(length); return 0; }
        catch (ArgumentOutOfRangeException) { errno = EINVAL; return -1; }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>fsync(fd)</c>: write the descriptor's buffered data through to the storage
    /// device (<see cref="FileStream.Flush(bool)"/> with <c>flushToDisk</c>). A standard stream
    /// has nothing to keep (0); a descriptor not open is EBADF.</summary>
    public static int fsync(int fd)
    {
        var s = SlotByFd(fd);
        if (s is null) { errno = EBADF; return -1; }
        try
        {
            if (s.Stream is FileStream fs) { fs.Flush(flushToDisk: true); }
            else { s.Stream?.Flush(); }
            return 0;
        }
        catch (IOException) { errno = EIO; return -1; }
    }

    /// <summary><c>fdatasync(fd)</c>: <see cref="fsync"/> (the metadata goes with the data).</summary>
    public static int fdatasync(int fd) => fsync(fd);

    /// <summary><c>fchmod(fd, mode)</c>: <see cref="chmod"/> on the file the descriptor has open,
    /// best-effort where the host has no Unix permission bits. EBADF for a descriptor that is no
    /// open file.</summary>
    public static int fchmod(int fd, uint mode)
    {
        if (SlotByFd(fd)?.Stream is not FileStream fs) { errno = EBADF; return -1; }
        TrySetUnixMode(fs.Name, (int)mode);
        return 0;
    }

    /// <summary><c>mkfifo(path, mode)</c> — create a named pipe (FIFO). Forwards
    /// to <c>mkfifo(3)</c> on POSIX. Windows named pipes aren't filesystem
    /// objects (no <c>mkfifo</c> equivalent that a path-based open could reopen),
    /// so on Windows it stays an honest EPERM.</summary>
    public static int mkfifo(byte* path, uint mode)
    {
        if (OperatingSystem.IsWindows()) { errno = EPERM; return -1; }
        if (PosixMkfifo(path, mode) == 0) { return 0; }
        errno = Marshal.GetLastPInvokeError();
        return -1;
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int PosixMkfifo(byte* path, uint mode);

    /// <summary><c>pipe(pipefd)</c> — anonymous pipes aren't modeled in dotcc's
    /// FileSlot fd space; fail with EPERM. Defined so the module links; unused by
    /// the R7RS suite.</summary>
    public static int pipe(int* pipefd)
    {
        errno = EPERM;
        return -1;
    }

    /// <summary><c>dup(fd)</c> — fd duplication isn't modeled (a dotcc fd owns its
    /// backing stream; two fds sharing one stream has no clean close semantics);
    /// fail with EPERM. Defined so the module links; unused by the R7RS suite.</summary>
    public static int dup(int fd)
    {
        errno = EPERM;
        return -1;
    }

    /// <inheritdoc cref="dup(int)"/>
    public static int dup2(int oldfd, int newfd)
    {
        errno = EPERM;
        return -1;
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>Decode a NUL-terminated UTF-8 C string to a managed string
    /// (empty for <c>null</c>).</summary>
    private static string Str(byte* s) => s == null ? string.Empty : Encoding.UTF8.GetString(s, (int)strlen(s));

    /// <summary>Apply Unix permission bits where the host supports them; ignore
    /// failure (a path that vanished) — chmod is best-effort. On Windows there
    /// are no Unix mode bits, so it's a no-op: <see cref="File.SetUnixFileMode(string, UnixFileMode)"/>
    /// is unsupported there (the explicit OS guard both expresses that and
    /// satisfies CA1416, rather than catching the PlatformNotSupportedException).</summary>
    private static void TrySetUnixMode(string path, int mode)
    {
        if (OperatingSystem.IsWindows()) { return; }
        try { File.SetUnixFileMode(path, (UnixFileMode)(mode & 0xFFF)); }
        catch { /* a path that vanished mid-call — best-effort */ }
    }
}
