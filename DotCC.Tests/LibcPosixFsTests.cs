#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Shouldly;
using Xunit;
using static DotCC.Libc.Libc;

namespace DotCC.Tests;

/// <summary>
/// Unit tests for the POSIX filesystem surface (<see cref="DotCC.Libc"/>'s
/// PosixFsLib): directory iteration (<c>opendir</c>/<c>readdir</c>/<c>closedir</c>)
/// and the path operations (<c>mkdir</c>/<c>rmdir</c>/<c>unlink</c>/<c>getcwd</c>/
/// <c>access</c>) over <see cref="System.IO"/>. These are what chibi-scheme's
/// <c>(chibi filesystem)</c> binds to.
/// </summary>
[Collection("Runtime")]
public sealed unsafe class LibcPosixFsTests
{
    private static byte* C(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s + "\0");
        var p = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)bytes.Length);
        bytes.AsSpan().CopyTo(new Span<byte>(p, bytes.Length));
        return p;
    }

    [Fact]
    public void mkdir_opendir_readdir_unlink_rmdir_roundtrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotcc-fs-" + Guid.NewGuid().ToString("N"));
        mkdir(C(dir), 0x1FF).ShouldBe(0);          // 0777
        Directory.Exists(dir).ShouldBeTrue();
        File.WriteAllText(Path.Combine(dir, "a.txt"), "hi");

        // opendir + readdir enumerates "." ".." and the real entry.
        var d = opendir(C(dir));
        ((nint)d).ShouldNotBe((nint)0);
        var seen = new System.Collections.Generic.List<string>();
        for (var e = readdir(d); e != null; e = readdir(d))
        {
            // d_name is at offset 0 of struct dirent (see include/dirent.h).
            seen.Add(Encoding.UTF8.GetString((byte*)e, (int)strlen((byte*)e)));
        }
        closedir(d).ShouldBe(0);
        seen.ShouldContain(".");
        seen.ShouldContain("..");
        seen.ShouldContain("a.txt");

        unlink(C(Path.Combine(dir, "a.txt"))).ShouldBe(0);
        File.Exists(Path.Combine(dir, "a.txt")).ShouldBeFalse();
        rmdir(C(dir)).ShouldBe(0);
        Directory.Exists(dir).ShouldBeFalse();
    }

    [Fact]
    public void getcwd_reports_a_path_and_chdir_changes_it()
    {
        var saved = Directory.GetCurrentDirectory();
        byte* buf = stackalloc byte[1024];
        ((nint)getcwd(buf, 1024)).ShouldNotBe((nint)0);
        Encoding.UTF8.GetString(buf, (int)strlen(buf)).ShouldNotBeNullOrEmpty();

        var tmp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            chdir(C(tmp)).ShouldBe(0);
            // The new cwd should resolve to the temp dir (normalize for symlinks).
            Path.GetFullPath(Directory.GetCurrentDirectory()).ShouldBe(Path.GetFullPath(tmp));
        }
        finally { Directory.SetCurrentDirectory(saved); }
    }

    [Fact]
    public void access_reports_existence()
    {
        var f = Path.GetTempFileName();
        try
        {
            access(C(f), 0).ShouldBe(0);                 // F_OK on an existing file
            access(C(f + ".nope"), 0).ShouldBe(-1);      // missing -> -1
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void unlink_missing_file_fails()
    {
        var missing = Path.Combine(Path.GetTempPath(), "dotcc-fs-missing-" + Guid.NewGuid().ToString("N"));
        unlink(C(missing)).ShouldBe(-1);
    }

    // link() forwards to the real OS hard-link primitive (link(2) / CreateHardLinkW)
    // behind an OperatingSystem switch — these exercise that on the host directly.

    [Fact]
    public void link_creates_a_real_hard_link_sharing_one_inode()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotcc-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var a = Path.Combine(dir, "a.txt");
        var b = Path.Combine(dir, "b.txt");
        try
        {
            File.WriteAllText(a, "hello");

            link(C(a), C(b)).ShouldBe(0);
            File.Exists(b).ShouldBeTrue();
            File.ReadAllText(b).ShouldBe("hello");

            // The defining property of a hard link (vs a copy): both names are
            // ONE file. Rewriting through `a` is visible through `b`.
            File.WriteAllText(a, "world");
            File.ReadAllText(b).ShouldBe("world");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void link_to_an_existing_target_fails_EEXIST()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotcc-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var a = Path.Combine(dir, "a.txt");
        var b = Path.Combine(dir, "b.txt");
        try
        {
            File.WriteAllText(a, "x");
            File.WriteAllText(b, "y");          // target already exists
            link(C(a), C(b)).ShouldBe(-1);
            errno.ShouldBe(EEXIST);             // errno is [ThreadStatic] — safe to read here
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void link_with_missing_source_fails_ENOENT()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotcc-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            link(C(Path.Combine(dir, "nope.txt")), C(Path.Combine(dir, "b.txt"))).ShouldBe(-1);
            errno.ShouldBe(ENOENT);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // chown forwards to chown(2) on Unix; on Windows (no uid/gid model) it's a
    // no-op success on an existing path. getuid/getgid are the raw OS calls used
    // only to chown a file to ITS OWN owner — the one chown a non-root user is
    // always allowed, so the test needs no privilege.
    [DllImport("libc", EntryPoint = "getuid")] private static extern uint OsGetuid();
    [DllImport("libc", EntryPoint = "getgid")] private static extern uint OsGetgid();

    [Fact]
    public void chown_to_self_succeeds_and_missing_path_fails()
    {
        var f = Path.GetTempFileName();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                chown(C(f), 0, 0).ShouldBe(0);                  // no-op success on existing path
            }
            else
            {
                chown(C(f), OsGetuid(), OsGetgid()).ShouldBe(0); // chown to self is always permitted
            }
            chown(C(f + ".does-not-exist"), 0, 0).ShouldBe(-1);  // missing -> ENOENT
            errno.ShouldBe(ENOENT);
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void mkfifo_creates_a_fifo_on_unix_else_EPERM()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotcc-fifo-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            mkfifo(C(path), 0x1B6).ShouldBe(-1);   // 0666 -> EPERM (no FS FIFOs on Windows)
            errno.ShouldBe(EPERM);
            return;
        }
        try
        {
            mkfifo(C(path), 0x1B6).ShouldBe(0);    // 0666: created
            mkfifo(C(path), 0x1B6).ShouldBe(-1);   // second time -> EEXIST (an object exists there)
            errno.ShouldBe(EEXIST);
        }
        finally { unlink(C(path)); }
    }

    // ---- realpath: the walk over a fake tree (Unix rules, on any host) ------

    /// <summary>One name of a fake tree: a directory, a file, or a link with its target.</summary>
    private static (bool IsDirectory, string? Target) Dir => (true, null);

    /// <inheritdoc cref="Dir"/>
    private static (bool IsDirectory, string? Target) Plain => (false, null);

    /// <inheritdoc cref="Dir"/>
    private static (bool IsDirectory, string? Target) To(string target) => (false, target);

    /// <summary>The fake tree under <c>/t</c>, with a chain <c>l1</c> to <c>s</c>, <c>l2</c> to
    /// <c>l1</c> and so on up to <c>l41</c>.</summary>
    private static System.Collections.Generic.Dictionary<string, (bool IsDirectory, string? Target)> FakeTree()
    {
        var tree = new System.Collections.Generic.Dictionary<string, (bool IsDirectory, string? Target)>
        {
            ["/"] = Dir, ["/t"] = Dir, ["/t/a"] = Dir, ["/t/a/b"] = Dir, ["/t/c"] = Dir,
            ["/t/a/b/f"] = Plain, ["/t/a/s"] = Plain, ["/t/s"] = Plain,
            ["/t/c-link"] = To("a/b"), ["/t/c/up"] = To("../a/b"), ["/t/chain"] = To("c/up"),
            ["/t/a/flink"] = To("b/f"), ["/t/abs"] = To("/t/a"),
            ["/t/loop1"] = To("loop2"), ["/t/loop2"] = To("loop1"), ["/t/dangling"] = To("nowhere"),
            ["/t/l1"] = To("s"),
        };
        for (var i = 2; i <= 41; i++) { tree["/t/l" + i] = To("l" + (i - 1)); }
        return tree;
    }

    /// <summary>Resolve <paramref name="path"/> from <c>/t</c> over <see cref="FakeTree"/>.</summary>
    private static (string? Path, int Error) WalkFake(string path)
    {
        var tree = FakeTree();
        var result = ResolveLinks(path, "/t", windows: false,
            name => tree.TryGetValue(name, out var e) ? (0, e.IsDirectory, e.Target) : (ENOENT, false, null),
            out var error);
        return (result, error);
    }

    [Theory]
    [InlineData("c-link", "/t/a/b")]
    [InlineData("c-link/f", "/t/a/b/f")]
    [InlineData("c/up/f", "/t/a/b/f")]
    [InlineData("chain/f", "/t/a/b/f")]
    [InlineData("a/flink", "/t/a/b/f")]
    [InlineData("abs/flink", "/t/a/b/f")]
    [InlineData("/t/abs/flink", "/t/a/b/f")]
    [InlineData("c-link/..", "/t/a")]
    [InlineData("c-link/../s", "/t/a/s")]
    [InlineData("a/", "/t/a")]
    [InlineData("a//b/./", "/t/a/b")]
    [InlineData("/", "/")]
    [InlineData("/..", "/")]
    [InlineData("..", "/")]
    [InlineData("l40", "/t/s")]
    public void realpath_walk_resolves_every_link(string path, string expected)
        => WalkFake(path).ShouldBe((expected, 0));

    [Theory]
    [InlineData("loop1", nameof(ELOOP))]
    [InlineData("loop1/x", nameof(ELOOP))]
    [InlineData("l41", nameof(ELOOP))]
    [InlineData("dangling", nameof(ENOENT))]
    [InlineData("dangling/..", nameof(ENOENT))]
    [InlineData("missing", nameof(ENOENT))]
    [InlineData("missing/..", nameof(ENOENT))]
    [InlineData("s/", nameof(ENOTDIR))]
    [InlineData("s/.", nameof(ENOTDIR))]
    [InlineData("s/..", nameof(ENOTDIR))]
    [InlineData("s/x", nameof(ENOTDIR))]
    public void realpath_walk_reports_the_errno(string path, string errnoName)
    {
        var expected = errnoName switch { nameof(ELOOP) => ELOOP, nameof(ENOENT) => ENOENT, _ => ENOTDIR };
        WalkFake(path).ShouldBe((null, expected));
    }

    [Fact]
    public void realpath_walk_passes_on_a_lookup_failure()
    {
        ResolveLinks("/locked/x", "", windows: false,
            name => name == "/locked" ? (0, true, null) : (EACCES, false, null), out var error).ShouldBeNull();
        error.ShouldBe(EACCES);
    }

    [Fact]
    public void realpath_of_null_is_EINVAL_and_of_empty_is_ENOENT()
    {
        ((nint)realpath(null, null)).ShouldBe((nint)0);
        errno.ShouldBe(EINVAL);
        RealPath("").ShouldBe((null, ENOENT));
    }

    // ---- realpath: the walk with the Windows rules --------------------------

    private const string Volume = "Volume{01234567-89ab-cdef-0123-456789abcdef}";

    [Theory]
    [InlineData(Volume, true)]
    [InlineData(Volume + @"\dir\", true)]
    [InlineData(@"\\?\" + Volume + @"\dir", true)]
    [InlineData(@"\??\" + Volume, true)]
    [InlineData("Volume", false)]
    [InlineData(@"Volume{x}\dir", false)]
    [InlineData(@"..\" + Volume, false)]
    [InlineData(@"C:\dir", false)]
    [InlineData(@"\\?\C:\dir", false)]
    public void realpath_tells_a_volume_name_target(string target, bool expected)
        => IsVolumeNameTarget(target).ShouldBe(expected);

    [Theory]
    [InlineData(@"C:\t\a\..\s", @"C:\t\s")]
    [InlineData(@"C:\t\c-link\f", @"C:\t\a\b\f")]
    // ".." in a target leaves the text before "c-link" is followed.
    [InlineData(@"C:\t\t-link", @"C:\t\s")]
    [InlineData(@"C:\t\m-link", @"C:\t\s")]
    [InlineData(@"C:\t\rooted\f", @"C:\t\a\b\f")]
    [InlineData(@"C:\t\mount\f", @"C:\t\mount\f")]
    [InlineData(@"C:\..", @"C:\")]
    public void realpath_walk_follows_the_windows_rules(string path, string expected)
    {
        // Path.GetPathRoot and Path.GetFullPath read a Windows path only on Windows.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the Windows path rules need a Windows host");
        var tree = new System.Collections.Generic.Dictionary<string, (bool IsDirectory, string? Target)>
        {
            [@"C:\"] = Dir, [@"C:\t"] = Dir, [@"C:\t\a"] = Dir, [@"C:\t\a\b"] = Dir,
            [@"C:\t\a\b\f"] = Plain, [@"C:\t\s"] = Plain,
            [@"C:\t\c-link"] = To(@"a\b"), [@"C:\t\t-link"] = To(@"c-link\..\s"),
            [@"C:\t\m-link"] = To(@"missing\..\s"), [@"C:\t\rooted"] = To(@"\t\a\b"),
            [@"C:\t\mount"] = (true, Volume + @"\real"), [@"C:\t\mount\f"] = Plain,
        };

        var result = ResolveLinks(path, "", windows: true,
            name => tree.TryGetValue(name, out var e) ? (0, e.IsDirectory, e.Target) : (ENOENT, false, null),
            out var error);

        (result, error).ShouldBe((expected, 0));
    }

    // ---- realpath: real links on the host -----------------------------------

    /// <summary><c>realpath</c> with an allocated result: the path, or the errno.</summary>
    private static (string? Path, int Error) RealPath(string path)
    {
        var input = C(path);
        var result = realpath(input, null);
        var error = result == null ? errno : 0;
        NativeMemory.Free(input);
        if (result == null) { return (null, error); }
        var text = Encoding.UTF8.GetString(result, (int)strlen(result));
        NativeMemory.Free(result);
        return (text, 0);
    }

    /// <summary>A fresh temp directory holding <c>a/b/f</c>, <c>a/s</c>, <c>c</c> and <c>s</c>,
    /// given to <paramref name="test"/> and deleted afterwards.</summary>
    private static void InLinkTree(Action<string> test)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotcc-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        Directory.CreateDirectory(Path.Combine(root, "c"));
        try
        {
            File.WriteAllText(Path.Combine(root, "a", "b", "f"), "f");
            File.WriteAllText(Path.Combine(root, "a", "s"), "as");
            File.WriteAllText(Path.Combine(root, "s"), "s");
            test(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>Make a symbolic link, or skip the test where the host refuses to (Windows
    /// without developer mode or administrator rights). Windows tells a link to a directory
    /// from a link to a file, so the caller says which.</summary>
    private static void Link(string path, string target, bool toDirectory = false)
    {
        try
        {
            if (toDirectory) { Directory.CreateSymbolicLink(path, target); }
            else { File.CreateSymbolicLink(path, target); }
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this host refuses to create a symbolic link: " + e.Message);
        }
    }

    [Fact]
    public void realpath_of_a_path_without_links_is_that_path() => InLinkTree(root =>
    {
        var (real, error) = RealPath(Path.Combine(root, "a", ".", "b", "..", "s"));
        error.ShouldBe(0);
        real.ShouldBe(RealPath(Path.Combine(root, "a", "s")).Path);
        real.ShouldNotBeNull().ShouldEndWith(Path.Combine("a", "s"));
    });

    [Fact]
    public void realpath_resolves_linked_directories_files_and_chains() => InLinkTree(root =>
    {
        Link(Path.Combine(root, "c-link"), Path.Combine("a", "b"), toDirectory: true);
        Link(Path.Combine(root, "c", "up"), Path.Combine("..", "a", "b"), toDirectory: true);
        Link(Path.Combine(root, "chain"), Path.Combine("c", "up"), toDirectory: true);
        Link(Path.Combine(root, "a", "flink"), Path.Combine("b", "f"));
        Link(Path.Combine(root, "abs"), Path.Combine(root, "a"), toDirectory: true);
        var f = RealPath(Path.Combine(root, "a", "b", "f")).Path.ShouldNotBeNull();
        var b = RealPath(Path.Combine(root, "a", "b")).Path.ShouldNotBeNull();

        RealPath(Path.Combine(root, "c-link")).ShouldBe((b, 0));
        RealPath(Path.Combine(root, "c-link", "f")).ShouldBe((f, 0));
        RealPath(Path.Combine(root, "c", "up", "f")).ShouldBe((f, 0));
        RealPath(Path.Combine(root, "chain", "f")).ShouldBe((f, 0));
        RealPath(Path.Combine(root, "a", "flink")).ShouldBe((f, 0));
        RealPath(Path.Combine(root, "abs", "flink")).ShouldBe((f, 0));

        // ".." after a link: POSIX goes up from the target, Windows drops it from the text first.
        var up = OperatingSystem.IsWindows() ? root : Path.Combine(root, "a");
        RealPath(Path.Combine(root, "c-link") + "/..").ShouldBe((RealPath(up).Path, 0));
        RealPath(Path.Combine(root, "c-link") + "/../s")
            .ShouldBe((RealPath(Path.Combine(up, "s")).Path, 0));
    });

    [Fact]
    public void realpath_of_dot_dot_in_a_link_target_names_the_file_that_opens() => InLinkTree(root =>
    {
        Link(Path.Combine(root, "c-link"), Path.Combine("a", "b"), toDirectory: true);
        Link(Path.Combine(root, "t-link"), Path.Combine("c-link", "..", "s"));

        // Windows drops "c-link\.." from the target's text; POSIX goes up from where c-link leads.
        var (expected, content) = OperatingSystem.IsWindows()
            ? (Path.Combine(root, "s"), "s")
            : (Path.Combine(root, "a", "s"), "as");

        File.ReadAllText(Path.Combine(root, "t-link")).ShouldBe(content);
        RealPath(Path.Combine(root, "t-link")).ShouldBe((RealPath(expected).Path, 0));
    });

    [Fact]
    public void realpath_of_a_loop_or_a_dangling_link_fails() => InLinkTree(root =>
    {
        Link(Path.Combine(root, "loop1"), "loop2");
        Link(Path.Combine(root, "loop2"), "loop1");
        Link(Path.Combine(root, "dangling"), "nowhere");

        RealPath(Path.Combine(root, "loop1")).ShouldBe((null, ELOOP));
        RealPath(Path.Combine(root, "loop1", "x")).ShouldBe((null, ELOOP));
        RealPath(Path.Combine(root, "dangling")).ShouldBe((null, ENOENT));
        RealPath(Path.Combine(root, "missing")).ShouldBe((null, ENOENT));
    });

    [Fact]
    public void realpath_follows_40_links_and_no_more() => InLinkTree(root =>
    {
        for (var i = 1; i <= 41; i++) { Link(Path.Combine(root, "l" + i), i == 1 ? "s" : "l" + (i - 1)); }

        RealPath(Path.Combine(root, "l40")).ShouldBe((RealPath(Path.Combine(root, "s")).Path, 0));
        RealPath(Path.Combine(root, "l41")).ShouldBe((null, ELOOP));
    });

    [Fact]
    public void realpath_of_a_file_used_as_a_directory_is_ENOTDIR() => InLinkTree(root =>
    {
        var s = Path.Combine(root, "s");
        RealPath(s + "/").ShouldBe((null, ENOTDIR));
        RealPath(s + "/x").ShouldBe((null, ENOTDIR));
        // Windows removes "s/." and "s/.." from the text, so only Unix refuses them.
        if (!OperatingSystem.IsWindows())
        {
            RealPath(s + "/.").ShouldBe((null, ENOTDIR));
            RealPath(s + "/..").ShouldBe((null, ENOTDIR));
        }
    });

    // ---- open and fcntl behind a pointer (#462) -------------------------

    [Fact]
    public void open_and_fcntl_behind_a_pointer_take_their_variadic_argument()
    {
        delegate*<byte*, int, VaArg[], int> opened = &open;
        delegate*<int, int, VaArg[], int> control = &fcntl;
        var path = Path.Combine(Path.GetTempPath(), "dotcc-open-" + Guid.NewGuid().ToString("N"));
        const int write = 1, create = 0x40;
        var fd = opened(C(path), write | create, [420]);
        fd.ShouldBeGreaterThanOrEqualTo(0);
        control(fd, 1, []).ShouldBe(0);
        close(fd).ShouldBe(0);
        fd = opened(C(path), 0, []);
        fd.ShouldBeGreaterThanOrEqualTo(0);
        close(fd).ShouldBe(0);
        File.Delete(path);
    }

    /// <summary>The variadic forms must not make a direct call ambiguous: an <c>int</c> flags with a mode of any of the
    /// types a program passes (chibi passes <c>long</c>s, and <c>mode_t</c> is <c>unsigned int</c>).</summary>
    [Fact]
    public void A_direct_open_or_fcntl_still_picks_one_overload()
    {
        var path = C(Path.Combine(Path.GetTempPath(), "dotcc-open-" + Guid.NewGuid().ToString("N")));
        int flags = 1 | 0x40;
        int signedMode = 420;
        uint mode = 420;
        long longMode = 420, longFlags = flags;
        ulong hugeMode = 420;
        int[] opened =
        [
            open(path, flags), open(path, flags, signedMode), open(path, flags, mode), open(path, flags, longMode),
            open(path, flags, hugeMode), open(path, longFlags, longMode), open(path, longFlags, signedMode),
        ];
        foreach (var fd in opened)
        {
            fd.ShouldBeGreaterThanOrEqualTo(0);
            close(fd).ShouldBe(0);
        }
        (fcntl(0, 1) + fcntl(0, 2, signedMode) + fcntl(0, 2, mode) + fcntl(0, 2, longMode) + fcntl(0, 2, hugeMode)).ShouldBe(0);
        File.Delete(Encoding.UTF8.GetString(path, (int)strlen(path)));
    }
}
