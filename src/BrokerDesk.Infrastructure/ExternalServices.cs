using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Net.Mail;
using BrokerDesk.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BrokerDesk.Infrastructure;

public sealed class SmtpOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string FromAddress { get; set; } = "no-reply@brokerdesk.local";
    public string FromName { get; set; } = "BrokerDesk";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool EnableSsl { get; set; }
}

/// <summary>SMTP sender used with Mailpit in development. Delivery is only reported after the SMTP server accepts the message.</summary>
public sealed class SmtpEmailSender(IOptions<SmtpOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        using var message = new MailMessage
        {
            From = new MailAddress(o.FromAddress, o.FromName),
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        message.To.Add(toEmail);
        using var client = new SmtpClient(o.Host, o.Port)
        {
            EnableSsl = o.EnableSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(o.Username))
            client.Credentials = new NetworkCredential(o.Username, o.Password);
        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Email accepted by SMTP server."); // recipient intentionally not logged (PII)
    }
}

public sealed class DocumentStorageOptions
{
    public string RootPath { get; set; } = "/data/documents";
}

/// <summary>
/// Filesystem document storage on a Docker volume, outside the web root. The IDocumentStorage
/// boundary allows swapping this for S3/MinIO later without touching business services.
/// </summary>
/// <summary>
/// Filesystem document storage with kernel-enforced containment (Round 36).
///
/// All opens go through <c>openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS)</c>
/// relative to a directory fd for the storage root, and directory creation uses <c>mkdirat</c> per
/// component. The kernel re-validates the entire resolution at open time, so intermediate or
/// nested symlinks (whether pre-existing, dangling, or swapped in concurrently) cannot redirect
/// a read/write/delete outside the root — there is no check-then-open race to exploit. Symlinks
/// below the root are rejected outright (this layout never creates legitimate links); the root
/// path itself may be a symlink (operator mount choice) and is opened once per operation.
///
/// Platform boundary: Linux (containers) with openat2 support (kernel ≥ 5.11). On any other
/// platform/syscall absence the storage fails closed with PlatformNotSupportedException rather
/// than degrading to lexical-only checks. Lexical validation (.. segments, rooted paths) is kept
/// as a cheap first gate.
 /// </summary>
public sealed class LocalDocumentStorage(IOptions<DocumentStorageOptions> options) : IDocumentStorage
{
    /// <summary>Deterministic race-injection seams for adversarial deletion tests (internal,
    /// set only by tests; null in production). Hooks receive (originalName, trashName).</summary>
    internal static Func<string, string, Task>? BeforeRenameForTests;
    internal static Func<string, string, Task>? BeforeRestoreForTests;
    internal static Func<string, string, Task>? BeforeUnlinkForTests;

    private const int AT_FDCWD = -100;
    private const int O_RDONLY = 0;
    private const int O_WRONLY = 1;
    private const int O_CREAT = 64;
    private const int O_TRUNC = 512;
    private const int O_CLOEXEC = 524288;
    private const int O_DIRECTORY = 65536;
    private const int O_NONBLOCK = 2048; // never block opening special files (FIFO/device)
    private const ulong ResolveBeneathNoSymlinksNoMagic = 0x08 | 0x04 | 0x02; // RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags; public ulong Mode; public ulong Resolve; }

    // openat2 syscall numbers differ by ABI: x86-64 = 437, aarch64 (asm-generic) = 427.
    // (Using 437 on aarch64 invokes memfd_secret and fails EINVAL - found by the native
    // ARM64 CI diagnostic in Round 45; both numbers verified against kernel uapi tables.)
    private static readonly long Openat2SyscallNumber = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 437,
        Architecture.Arm64 => 427,
        var arch => throw new PlatformNotSupportedException($"LocalDocumentStorage requires Linux openat2 on x86_64/aarch64 (this host: {arch}); refusing fallback to lexical-only checks.")
    };

    // Native calls go through function pointers obtained via NativeLibrary (Round 45):
    // P/Invoke directly to variadic libc functions (open/syscall) mis-marshals on aarch64
    // (proven by the native ARM64 CI job). Prefer the glibc openat2/renameat2 wrappers when
    // exported; otherwise fall back to libc syscall() invoked through a FIXED-prototype
    // delegate (integer/pointer args occupy the same registers on SysV x86-64 and AAPCS64).
    private delegate int Openat2Delegate(int dirfd, byte[] path, ref OpenHow how, ulong size);
    private delegate int Renameat2Delegate(int olddirfd, byte[] oldpath, int newdirfd, byte[] newpath, uint flags);
    private delegate long SyscallOpenat2Delegate(long number, int dirfd, byte[] path, ref OpenHow how, ulong size);
    private delegate long SyscallOpenatDelegate(long number, int dirfd, byte[] path, int flags, int mode);

    // openat syscall numbers: x86-64 = 257, aarch64 = 56. Used ONLY for opening the storage
    // root by absolute path: native ARM64 CI proved openat2 with an absolute pathname returns
    // EINVAL there while openat works (relative openat2 beneath-opening is unaffected).
    private static readonly long OpenatSyscallNumber = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 257,
        Architecture.Arm64 => 56,
        var arch => throw new PlatformNotSupportedException($"LocalDocumentStorage requires Linux openat on x86_64/aarch64 (this host: {arch}).")
    };

    private delegate long SyscallRenameat2Delegate(long number, int olddirfd, byte[] oldpath, int newdirfd, byte[] newpath, uint flags);

    private static readonly IntPtr LibcHandle = NativeLibrary.Load("libc.so.6");
    private static readonly Openat2Delegate? GlibcOpenat2 =
        NativeLibrary.TryGetExport(LibcHandle, "openat2", out var openat2Ptr)
            ? Marshal.GetDelegateForFunctionPointer<Openat2Delegate>(openat2Ptr) : null;
    private static readonly Renameat2Delegate? GlibcRenameat2 =
        NativeLibrary.TryGetExport(LibcHandle, "renameat2", out var renameat2Ptr)
            ? Marshal.GetDelegateForFunctionPointer<Renameat2Delegate>(renameat2Ptr) : null;
    private static readonly SyscallOpenat2Delegate LibcSyscallOpenat2 =
        Marshal.GetDelegateForFunctionPointer<SyscallOpenat2Delegate>(NativeLibrary.GetExport(LibcHandle, "syscall"));
    private static readonly SyscallRenameat2Delegate LibcSyscallRenameat2 =
        Marshal.GetDelegateForFunctionPointer<SyscallRenameat2Delegate>(NativeLibrary.GetExport(LibcHandle, "syscall"));
    private static readonly SyscallOpenatDelegate LibcSyscallOpenat =
        Marshal.GetDelegateForFunctionPointer<SyscallOpenatDelegate>(NativeLibrary.GetExport(LibcHandle, "syscall"));

    private static int Openat2Beneath(int dirFd, string relativePath, int flags, uint mode)
    {
        // O_DIRECTORY is intentionally NOT passed to the kernel: the native ARM64 CI kernel
        // rejects that flag bit with EINVAL even for genuine directories (Round 45 diag v7),
        // while plain opens + fstat verification work everywhere. Directory-ness is therefore
        // verified from the opened descriptor below, not requested from the syscall.
        var how = new OpenHow { Flags = (ulong)((flags & ~O_DIRECTORY) | O_NONBLOCK), Mode = mode, Resolve = ResolveBeneathNoSymlinksNoMagic };
        var pathBytes = new byte[System.Text.Encoding.UTF8.GetByteCount(relativePath) + 1];
        System.Text.Encoding.UTF8.GetBytes(relativePath, pathBytes);
        pathBytes[^1] = 0;
        return GlibcOpenat2 is not null
            ? GlibcOpenat2(dirFd, pathBytes, ref how, (ulong)Marshal.SizeOf<OpenHow>())
            : (int)LibcSyscallOpenat2(Openat2SyscallNumber, dirFd, pathBytes, ref how, (ulong)Marshal.SizeOf<OpenHow>());
    }
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int mkdirat(int dirfd, string pathname, uint mode);
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int unlinkat(int dirfd, string pathname, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)]
    private static extern int dup(int oldfd);

    /// <summary>Duplicates a descriptor so traversal helpers ALWAYS return a caller-owned fd,
    /// even for an empty segment chain (where the naive implementation returned the caller's
    /// startFd itself — closing both then double-closed the same descriptor, a Round-44 find).</summary>
    private static int DupOrThrow(int fd)
    {
        var dupFd = dup(fd);
        if (dupFd < 0)
            throw new IOException($"dup() failed (errno {Marshal.GetLastWin32Error()}).", new Win32Exception(Marshal.GetLastWin32Error()));
        return dupFd;
    }
    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    /// <summary>Flushes directory metadata so a preceding create/rename in this directory is
    /// durable across power loss. Throws IOException on failure — callers treat that as a failed
    /// publication/cleanup trigger, never as success-without-durability.</summary>
    internal static void FsyncDirectory(int dirFd)
    {
        if (fsync(dirFd) < 0)
            throw new IOException($"fsync of storage directory failed (errno {Marshal.GetLastWin32Error()}).", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    private static void EnsureLinuxOpenat2()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            throw new PlatformNotSupportedException("LocalDocumentStorage requires Linux openat2 containment (production containers are Linux); refusing fallback to lexical-only checks.");
    }

    private int OpenRootFd()
    {
        EnsureLinuxOpenat2();
        Directory.CreateDirectory(options.Value.RootPath);
        // NOTE: do not P/Invoke libc open() here — it is variadic and mis-marshals on aarch64
        // (found by the native ARM64 CI job, Round 45). The raw openat2 syscall with
        // AT_FDCWD + absolute path + resolve=0 follows the root itself if it is an operator
        // symlink (intended), which is exactly the documented root contract.
        var fdLong = LibcSyscallOpenat(OpenatSyscallNumber, AT_FDCWD, NullTerminated(Path.GetFullPath(options.Value.RootPath)), O_RDONLY | O_CLOEXEC, 0);
        if (fdLong < 0)
            throw new IOException($"Cannot open document storage root '{options.Value.RootPath}'.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (!IsDirectoryFd((int)fdLong))
        {
            close((int)fdLong);
            throw new IOException($"Cannot open document storage root '{options.Value.RootPath}': path exists but is not a directory.");
        }
        return (int)fdLong;
    }

    /// <summary>Lexical first gate: stored paths are always relative, forward-slash separated,
    /// and contain no "." or ".." segments. Kernel containment (below) is the real guarantee;
    /// this keeps obviously-malformed metadata out early.</summary>
    private static string[] SplitAndValidate(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("Invalid storage path.");
        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(seg => seg is "." or ".."))
            throw new InvalidOperationException("Invalid storage path.");
        return segments;
    }

    private const int O_EXCL = 128;

    private static readonly long Renameat2SyscallNumber = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 316,
        Architecture.Arm64 => 276,
        var arch => throw new PlatformNotSupportedException($"LocalDocumentStorage requires Linux renameat2 on x86_64/aarch64 (this host: {arch}).")
    };

    private static byte[] NullTerminated(string value)
    {
        var bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(value) + 1];
        System.Text.Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    /// <summary>Atomic rename within <paramref name="dirFd"/> that fails instead of overwriting
    /// when the destination exists (RENAME_NOREPLACE=1). Returns false on EEXIST (caller retries
    /// with a fresh name); other failures throw.</summary>
    private static bool TryRenameNoReplace(int dirFd, string oldName, string newName)
    {
        var ret = GlibcRenameat2 is not null
            ? GlibcRenameat2(dirFd, NullTerminated(oldName), dirFd, NullTerminated(newName), 1)
            : (int)LibcSyscallRenameat2(Renameat2SyscallNumber, dirFd, NullTerminated(oldName), dirFd, NullTerminated(newName), 1);
        if (ret == 0) return true;
        var errno = Marshal.GetLastWin32Error();
        if (errno == 17) return false; // EEXIST
        if (errno is 18 or 40 or 20 or 22 or 36)
            throw new InvalidOperationException("Invalid storage path.");
        throw new IOException($"Publishing stored document failed (errno {errno}).", new Win32Exception(errno));
    }

    private sealed class StorageObjectExistsException : IOException
    {
        public StorageObjectExistsException() : base("storage object already exists") { }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int fstat(int fd, byte[] buf);
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int fstatat(int dirfd, string path, byte[] buf, int flags);

    // Linux struct stat ABI (kernel uapi asm-generic/stat.h + x86-64 asm/stat.h):
    //   st_dev@0, st_ino@8, st_mode@16 (aarch64) / @24 (x86-64), st_rdev@32/40,
    //   st_size@48 (both), st_atime@72, st_mtim.tv_sec@88, st_mtim.tv_nsec@96 (both).
    // Verified empirically on x86-64 (exact-value tests) and by the native ARM64 CI job.
    private static int ModeOffset => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => 16,
        Architecture.X64 => 24,
        var arch => throw new PlatformNotSupportedException($"Unsupported architecture {arch} for struct stat parsing (supported: X64, Arm64 Linux).")
    };

    private static bool ModeIsRegularFile(byte[] statBuf) =>
        statBuf.Length > ModeOffset + 3 && (BitConverter.ToUInt32(statBuf, ModeOffset) & 0xF000) == 0x8000;

    private static bool IsRegularFileFd(int fd)
    {
        if (!OperatingSystem.IsLinux()) return false; // unreachable in practice: storage ops are Linux-gated
        var buf = new byte[144];
        return fstat(fd, buf) == 0 && ModeIsRegularFile(buf);
    }

    // struct stat layout: x86_64 st_mtim.tv_sec at 88 (atime 72/80, mtime 88/96); aarch64 at 80 (atime 64/72, mtime 80/88).
    private static int MtimeOffset => 88; // st_mtim.tv_sec — identical on x86-64 and aarch64 (Round-45 correction)

    /// <summary>lstat-equivalent via fstatat(AT_SYMLINK_NOFOLLOW): mode + mtime of the entry
    /// itself (never its target). Returns false if the entry cannot be stat'ed.</summary>
    private static int SizeOffset => 48; // st_size — identical on x86-64 and aarch64 (Round-45 correction)

    /// <summary>Single fstatat observation (mode, size, mtime) of one entry — classification and
    /// metadata come from the SAME no-follow stat, never a second path-based lookup that could
    /// follow a swapped-in symlink (Round 44).</summary>
    private static bool TryStatEntry(int dirFd, string name, out uint mode, out long size, out DateTime lastWriteUtc)
    {
        var buf = new byte[144];
        mode = 0; size = 0; lastWriteUtc = DateTime.UnixEpoch;
        if (fstatat(dirFd, name, buf, 0x100) != 0) return false; // AT_SYMLINK_NOFOLLOW
        mode = BitConverter.ToUInt32(buf, ModeOffset);
        size = BitConverter.ToInt64(buf, SizeOffset);
        var sec = BitConverter.ToInt64(buf, MtimeOffset);
        var nsec = BitConverter.ToInt64(buf, MtimeOffset + 8);
        try { lastWriteUtc = DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime.AddTicks(nsec / 100); } catch { /* out-of-range timestamps clamp to epoch */ }
        return true;
    }

    private static int OpenBeneath(int dirFd, string relative, int flags, uint mode = 0)
    {
        var fd = Openat2Beneath(dirFd, relative, flags, mode);
        if (fd < 0)
        {
            var errno = Marshal.GetLastWin32Error();
            if (errno == 17) // EEXIST — caller (SaveAsync) retries with a fresh name
                throw new StorageObjectExistsException();
            // EXDEV (18, escaped beneath), ELOOP (40, symlink), ENOTDIR (20), EINVAL (22): containment/format refusal.
            if (errno is 18 or 40 or 20 or 22 or 36 /*ENAMETOOLONG*/)
                throw new InvalidOperationException("Invalid storage path.");
            if (errno == 2) // ENOENT
                throw new FileNotFoundException("Stored document was not found.", relative);
            throw new IOException($"Opening stored document failed (errno {errno}).", new Win32Exception(errno));
        }
        if ((flags & O_DIRECTORY) != 0 && !IsDirectoryFd(fd))
        {
            close(fd);
            throw new InvalidOperationException("Invalid storage path.");
        }
        return fd;
    }

    private static bool IsDirectoryFd(int fd)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var buf = new byte[144];
        return fstat(fd, buf) == 0 && (BitConverter.ToUInt32(buf, ModeOffset) & 0xF000) == 0x4000;
    }

    /// <summary>Creates (0755) and opens each directory component beneath <paramref name="startFd"/>
    /// via mkdirat + openat2(no-symlinks): a pre-planted symlink component fails ELOOP instead of
    /// being followed. Caller owns and must close the returned fd.</summary>
    private static int OpenOrCreateDirectoryFd(int startFd, IEnumerable<string> segments)
    {
        var current = DupOrThrow(startFd);
        var ownsCurrent = true;
        try
        {
            foreach (var segment in segments)
            {
                // EEXIST is fine (concurrent creator); any other mkdirat failure surfaces on open below.
                if (mkdirat(current, segment, 493) == 0) // 0755, actually created by us
                    FsyncDirectory(current); // persist the new directory entry before descending
                else if (Marshal.GetLastWin32Error() is not (17 /*EEXIST*/))
                {
                    // Creation failed for another reason; let openat2 below produce the precise error.
                }
                var next = OpenBeneath(current, segment, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
                if (ownsCurrent) close(current);
                current = next;
                ownsCurrent = true;
            }
            ownsCurrent = false; // ownership transferred to caller
            return current;
        }
        finally
        {
            if (ownsCurrent) close(current);
        }
    }

    public async Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default)
    {
        // Collision-resistant physical naming (Round 37): the on-disk name is a fresh GUID and
        // NEVER derived from the user-supplied fileName (kept only as DB display metadata by the
        // caller). Publication is atomic: bytes go to a GUID temp object in the tenant directory
        // (O_CREAT|O_EXCL), are flushed to disk, then renameat2(RENAME_NOREPLACE) publishes them
        // under the final GUID name. A failed/cancelled write unlinks only its own temp object;
        // a process kill mid-write can orphan a ".tmp-*" file (recognisable, inert — see runbook
        // orphan strategy) but can never produce a partial or overwritten final document.
        _ = fileName; // intentionally unused for the physical path
        var tenantSegment = tenantId.ToString("D");
        var rootFd = OpenRootFd();
        try
        {
            var dirFd = OpenOrCreateDirectoryFd(rootFd, [tenantSegment]);
            try
            {
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var storedName = Guid.NewGuid().ToString("N");
                    var tempName = ".tmp-" + Guid.NewGuid().ToString("N");
                    int fd;
                    try { fd = OpenBeneath(dirFd, tempName, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 420); } // 0644
                    catch (StorageObjectExistsException) { continue; }
                    try
                    {
                        using (var file = new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Write))
                        {
                            await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                            file.Flush(flushToDisk: true);
                        }
                        if (!TryRenameNoReplace(dirFd, tempName, storedName))
                            continue; // EEXIST on final name (astronomically unlikely): temp cleanup below via finally-like path
                        try
                        {
                            FsyncDirectory(dirFd); // persist the rename itself before anyone can reference the file
                        }
                        catch
                        {
                            _ = unlinkat(dirFd, storedName, 0); // durability unproven: withdraw our own publication
                            throw;
                        }
                        return $"{tenantSegment}/{storedName}";
                    }
                    catch
                    {
                        // Remove ONLY this attempt's temp object; never touches any final document.
                        _ = unlinkat(dirFd, tempName, 0);
                        throw;
                    }
                    finally
                    {
                        // Rename consumed the temp name on success; on EEXIST-retry the temp file
                        // still exists and must not linger.
                        _ = unlinkat(dirFd, tempName, 0);
                    }
                }
                throw new IOException("Could not allocate a unique storage name after repeated attempts.");
            }
            finally { close(dirFd); }
        }
        finally { close(rootFd); }
    }

    public Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        var segments = SplitAndValidate(storagePath);
        var rootFd = OpenRootFd();
        try
        {
            var fd = OpenBeneath(rootFd, string.Join("/", segments), O_RDONLY | O_CLOEXEC);
            if (!IsRegularFileFd(fd))
            {
                close(fd);
                throw new InvalidOperationException("Invalid storage path.");
            }
            return Task.FromResult<Stream>(new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Read));
        }
        finally { close(rootFd); }
    }

    /// <summary>
    /// Descriptor-verified deletion (Round 43): opens the candidate dirfd-relative with
    /// NO_SYMLINKS + O_NONBLOCK, verifies it is a regular file and records its (dev,ino),
    /// renames it to a private GUID trash name, re-verifies the renamed object's identity from
    /// the still-open descriptor, then unlinks the trash name and fsyncs the directory.
    /// A swap between check and unlink can therefore at worst move a foreign regular file to the
    /// trash name — identity mismatch restores it under its original name and reports
    /// NotRegular instead of deleting it. (A privileged volume writer who can also replace the
    /// trash name in the tiny window after rename is outside the defended threat model;
    /// see report §53.)
    /// </summary>
    public async Task<DocumentDeleteOutcome> DeleteRegularFileAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var segments = SplitAndValidate(storagePath);
        var rootFd = OpenRootFd();
        try
        {
            int dirFd;
            try { dirFd = OpenOrCreateDirectoryFdReadOnly(rootFd, segments[..^1]); }
            catch (FileNotFoundException) { return DocumentDeleteOutcome.Missing; }
            try
            {
                var fileName = segments[^1];
                int fd;
                try { fd = OpenBeneath(dirFd, fileName, O_RDONLY | O_CLOEXEC); }
                catch (FileNotFoundException) { return DocumentDeleteOutcome.Missing; }
                catch (InvalidOperationException) { return DocumentDeleteOutcome.NotRegular; } // symlink/special/containment refusal at open: preserve, never delete
                try
                {
                    if (!IsRegularFileFd(fd))
                        return DocumentDeleteOutcome.NotRegular;
                    var before = new byte[144];
                    if (fstat(fd, before) != 0)
                        throw new IOException("fstat of deletion candidate failed.", new Win32Exception(Marshal.GetLastWin32Error()));
                    var devBefore = BitConverter.ToUInt64(before, 0);
                    var inoBefore = BitConverter.ToUInt64(before, 8);
                    var trashName = ".del-" + Guid.NewGuid().ToString("N");
                    if (BeforeRenameForTests is not null) await BeforeRenameForTests(fileName, trashName);
                    if (!TryRenameNoReplace(dirFd, fileName, trashName))
                        throw new IOException("Renaming deletion candidate to trash name failed (destination exists).");
                    try
                    {
                        var renamedOk = TryStatEntry(dirFd, trashName, out var mode, out _, out _)
                            && (mode & 0xF000) == 0x8000;
                        var after = new byte[144];
                        var identityOk = renamedOk && fstatat(dirFd, trashName, after, 0x100) == 0
                            && BitConverter.ToUInt64(after, 0) == devBefore
                            && BitConverter.ToUInt64(after, 8) == inoBefore;
                        if (!identityOk)
                        {
                            // Object was swapped between open and rename: put it back, delete nothing.
                            if (BeforeRestoreForTests is not null) await BeforeRestoreForTests(fileName, trashName);
                            _ = TryRenameNoReplace(dirFd, trashName, fileName);
                            return DocumentDeleteOutcome.NotRegular;
                        }
                        if (BeforeUnlinkForTests is not null) await BeforeUnlinkForTests(fileName, trashName);
                        if (unlinkat(dirFd, trashName, 0) < 0)
                        {
                            var errno = Marshal.GetLastWin32Error();
                            if (errno == 2) return DocumentDeleteOutcome.Missing;
                            throw new IOException($"Deleting stored document failed (errno {errno}).", new Win32Exception(errno));
                        }
                        FsyncDirectory(dirFd);
                        return DocumentDeleteOutcome.Deleted;
                    }
                    catch (InvalidOperationException)
                    {
                        // Containment refusal during rename/stat: leave the (possibly renamed)
                        // object where it is for operator inspection rather than guessing.
                        throw;
                    }
                }
                finally { close(fd); }
            }
            finally { close(dirFd); }
        }
        finally { close(rootFd); }
    }

    public Task<TenantFileListing> ListTenantFilesAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var tenantSegment = tenantId.ToString("D");
        var rootFd = OpenRootFd();
        try
        {
            int dirFd;
            try { dirFd = OpenBeneath(rootFd, tenantSegment, O_RDONLY | O_DIRECTORY | O_CLOEXEC); }
            catch (FileNotFoundException) { return Task.FromResult(new TenantFileListing([], 0)); }
            try
            {
                // Enumerate through the opened directory fd (/proc/self/fd): names come from the
                // pinned directory, so a concurrently swapped path component cannot redirect us.
                // Per-entry isolation (Round 42): an entry that vanishes or cannot be stat'ed
                // mid-enumeration is counted as an inspection failure and skipped — it is never
                // treated as a candidate, and it does not abort the listing. Directory-level
                // failures (open/enumerate) still throw: an incomplete listing must never be
                // mistaken for a complete one.
                var fdPath = $"/proc/self/fd/{dirFd}";
                var entries = new List<StoredFileEntry>();
                var inspectionFailures = 0;
                // Enumerate ALL entry types (Round 43): directories/symlinks/special files are
                // discovered and counted, never traversed into and never deleted.
                foreach (var path in Directory.EnumerateFileSystemEntries(fdPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var name = Path.GetFileName(path);
                        if (!TryStatEntry(dirFd, name, out var mode, out var statSize, out var mtimeUtc))
                        {
                            inspectionFailures++; // vanished or unstat-able mid-enumeration: retained, never a candidate
                            continue;
                        }
                        var kind = (mode & 0xF000) switch
                        {
                            0x8000 => StoredEntryKind.RegularFile,
                            0x4000 => StoredEntryKind.Directory,
                            0xA000 => StoredEntryKind.Symlink,
                            _ => StoredEntryKind.Special
                        };
                        var isSymlink = kind == StoredEntryKind.Symlink;
                        var length = kind == StoredEntryKind.RegularFile ? statSize : 0L;
                        entries.Add(new StoredFileEntry(
                            $"{tenantSegment}/{name}", length, mtimeUtc, isSymlink, kind == StoredEntryKind.RegularFile, kind));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { inspectionFailures++; }
                }
                entries.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
                return Task.FromResult(new TenantFileListing(entries, inspectionFailures));
            }
            finally { close(dirFd); }
        }
        finally { close(rootFd); }
    }

    /// <summary>True iff a <b>regular file</b> exists at the contained path. Missing → false.
    /// Non-regular objects (FIFO/device/socket/directory/symlink-resolved types) throw
    /// InvalidOperationException so callers can classify them as suspicious rather than
    /// "absent" — and never block: opens use O_NONBLOCK (see OpenBeneath).</summary>
    public Task<bool> ExistsAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var segments = SplitAndValidate(storagePath);
        var rootFd = OpenRootFd();
        try
        {
            try
            {
                var fd = OpenBeneath(rootFd, string.Join("/", segments), O_RDONLY | O_CLOEXEC);
                try
                {
                    if (!IsRegularFileFd(fd))
                        throw new InvalidOperationException("Invalid storage path.");
                    return Task.FromResult(true);
                }
                finally { close(fd); }
            }
            catch (FileNotFoundException) { return Task.FromResult(false); }
        }
        finally { close(rootFd); }
    }

    public Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        var segments = SplitAndValidate(storagePath);
        var rootFd = OpenRootFd();
        try
        {
            var dirFd = OpenOrCreateDirectoryFdReadOnly(rootFd, segments[..^1]);
            try
            {
                if (unlinkat(dirFd, segments[^1], 0) < 0)
                {
                    var errno = Marshal.GetLastWin32Error();
                    // ENOENT (already gone) and ENOTDIR (parent component not a directory) are no-ops,
                    // matching best-effort legacy semantics; containment refusals (EXDEV/ELOOP from the
                    // directory open) already threw above.
                    if (errno is 2 or 20) return Task.CompletedTask;
                    throw new IOException($"Deleting stored document failed (errno {errno}).", new Win32Exception(errno));
                }
            }
            finally { close(dirFd); }
        }
        finally { close(rootFd); }
        return Task.CompletedTask;
    }

    /// <summary>Opens an existing directory chain beneath the root without creating anything;
    /// a missing component yields FileNotFoundException from OpenBeneath.</summary>
    private static int OpenOrCreateDirectoryFdReadOnly(int startFd, string[] segments)
    {
        var current = DupOrThrow(startFd);
        var ownsCurrent = true;
        try
        {
            foreach (var segment in segments)
            {
                var next = OpenBeneath(current, segment, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
                if (ownsCurrent) close(current);
                current = next;
                ownsCurrent = true;
            }
            ownsCurrent = false;
            return current;
        }
        finally
        {
            if (ownsCurrent) close(current);
        }
    }
}

public sealed class DocumentScannerOptions
{
    /// <summary>False (default) = scanning not configured; uploads proceed after signature/size
    /// validation only. This is an operator safety decision (see runbook) — never claim scanning
    /// exists unless Enabled with a working Command.</summary>
    public bool Enabled { get; set; }
    /// <summary>Executable invoked with the file bytes on stdin (no shell). Exit 0 = clean,
    /// 1 = infected, anything else = unavailable. E.g. clamdscan --stream.</summary>
    public string? Command { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// Provider-neutral external-command scanner. Fails closed: missing command, spawn failure,
/// timeout (process tree killed), or unexpected exit code all yield Unavailable, which the
/// upload path rejects. When disabled it returns Clean immediately (operator opted out —
/// documented as no scanning, never as protection).
/// </summary>
public sealed class ExternalCommandDocumentScanner(IOptions<DocumentScannerOptions> options, ILogger<ExternalCommandDocumentScanner> logger) : IDocumentScanner
{
    private const int DiagnosticCapBytes = 8192;

    public async Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        // Caller cancellation always propagates (never converted to a verdict), even when
        // scanning is disabled — a cancelled upload must abort, not proceed unscanned.
        cancellationToken.ThrowIfCancellationRequested();
        if (!o.Enabled)
            return new DocumentScanResult(DocumentScanVerdict.Clean, "scanner disabled by configuration");
        if (string.IsNullOrWhiteSpace(o.Command))
        {
            logger.LogWarning("Document scanner enabled but no command configured; rejecting upload");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "no scanner command configured");
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(o.TimeoutSeconds <= 0 ? 30 : o.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        Process? proc = null;
        var drainOut = Task.FromResult(string.Empty);
        var drainErr = Task.FromResult(string.Empty);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = o.Command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            proc = Process.Start(psi) ?? throw new InvalidOperationException("scanner process did not start");
            // Drain BOTH streams concurrently from the start, keeping only a bounded diagnostic
            // prefix. Without draining, a scanner emitting >pipe-buffer output blocks forever.
            drainOut = DrainBoundedAsync(proc.StandardOutput.BaseStream);
            drainErr = DrainBoundedAsync(proc.StandardError.BaseStream);
            await proc.StandardInput.BaseStream.WriteAsync(content, linked.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(linked.Token);
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            return proc.ExitCode switch
            {
                0 => new DocumentScanResult(DocumentScanVerdict.Clean, null),
                1 => new DocumentScanResult(DocumentScanVerdict.Infected, "scanner reported malware"),
                var code => new DocumentScanResult(DocumentScanVerdict.Unavailable, $"scanner exit code {code}")
            };
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            // Observe drain completion before disposing (no unobserved background tasks).
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            if (cancellationToken.IsCancellationRequested)
                throw; // caller/request cancellation propagates — never converted to a verdict
            logger.LogWarning("Document scanner timed out; rejecting upload fail-closed");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "scanner timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryKillTree(proc);
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            logger.LogWarning(ex, "Document scanner unavailable");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, ex.GetType().Name);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void TryKillTree(Process? proc)
    {
        try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); }
        catch { /* process already gone */ }
    }

    private static async Task DrainQuietlyAsync(Task drain)
    {
        try { await drain.ConfigureAwait(false); } catch { /* torn down on process kill; diagnostic only */ }
    }

    /// <summary>Drains a stream to EOF (so the writer never blocks on a full pipe) while retaining
    /// only the first <see cref="DiagnosticCapBytes"/> bytes for diagnostics. Document contents
    /// are never retained beyond that bounded prefix and are never logged by this class.</summary>
    private async Task<string> DrainBoundedAsync(Stream stream)
    {
        var buffer = new byte[4096];
        using var kept = new MemoryStream();
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (kept.Length < DiagnosticCapBytes)
                {
                    var take = (int)Math.Min(buffer.Length, DiagnosticCapBytes - kept.Length);
                    if (take > 0) kept.Write(buffer, 0, take);
                }
            }
        }
        catch { /* stream torn down (process killed); partial diagnostic retained */ }
        return System.Text.Encoding.UTF8.GetString(kept.ToArray());
    }
}
