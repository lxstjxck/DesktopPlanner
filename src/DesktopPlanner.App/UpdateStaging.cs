using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DesktopPlanner.App;

internal sealed partial class UpdateStaging : IDisposable
{
    internal const string HelperName = "DesktopPlanner.Update.exe";
    internal const string LogName = "handoff.log";
    internal static string SetupLogName(int attempt) => $"setup-{attempt}.log";
    internal static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopPlanner.Update");

    internal string DirectoryPath { get; }
    private readonly List<SafeFileHandle> pins = [];

    internal UpdateStaging(string root, Guid id, bool create, bool cleanup = false)
    {
        DirectoryPath = DirectoryFor(root, id);
        try
        {
            PinAncestors(Path.GetDirectoryName(root)!);
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new IOException("Missing Windows user SID.");
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm($"O:{owner}D:P(A;OICI;FA;;;{owner})(A;OICI;FA;;;SY)");
            if (create) CreateDirectoryWithAcl(root, security, allowExisting: true);
            pins.Add(PinDirectory(root));
            RequirePrivateDirectory(root, security);
            if (create) CreateDirectoryWithAcl(DirectoryPath, security, allowExisting: false);
            pins.Add(PinDirectory(DirectoryPath, cleanup));
            RequirePrivateDirectory(DirectoryPath, security);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void PinAncestors(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) PinAncestors(parent);
        pins.Add(PinDirectory(path));
    }

    private static void RequirePrivateDirectory(string path, DirectorySecurity expected)
    {
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
        var actual = new DirectoryInfo(path).GetAccessControl(sections);
        if (actual.GetSecurityDescriptorSddlForm(sections) != expected.GetSecurityDescriptorSddlForm(sections))
            throw new IOException("Unsafe update staging permissions.");
    }

    private static void CreateDirectoryWithAcl(string path, DirectorySecurity security, bool allowExisting)
    {
        // Create with the protected DACL in the same operation, and refuse any existing entry.
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pinned.AddrOfPinnedObject()
            };
            if (CreateDirectory(path, ref attributes)) return;
            var error = Marshal.GetLastWin32Error();
            if (!(allowExisting && error == 183)) throw new Win32Exception(error);
        }
        finally { pinned.Free(); }
    }

    internal static string DirectoryFor(string root, Guid id) => Path.Combine(root, id.ToString("N"));

    internal static FileStream OpenVerifiedFile(string path) => new(
        Open(path, 0x80000000, FileShare.Read, directory: false), FileAccess.Read);

    private static SafeFileHandle PinDirectory(string path, bool cleanup = false) => Open(path,
        cleanup ? 0x10080u : 0x80u, cleanup ? FileShare.ReadWrite | FileShare.Delete : FileShare.ReadWrite, directory: true);

    private static SafeFileHandle Open(string path, uint access, FileShare share, bool directory)
    {
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFile(path, access, share, IntPtr.Zero, 3,
            openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var attributes = (FileAttributes)info.Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Device)
                || attributes.HasFlag(FileAttributes.Directory) != directory || (!directory && info.Links != 1))
                throw new IOException("Unsafe update staging entry.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void Sweep(string root, DateTime cutoff, Func<bool>? inUse = null)
    {
        try
        {
            foreach (var path in Directory.EnumerateDirectories(root))
                if (Guid.TryParseExact(Path.GetFileName(path), "N", out var id))
                    Cleanup(root, id, cutoff, inUse);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void Cleanup(string root, Guid id, DateTime? cutoff = null, Func<bool>? inUse = null)
    {
        try
        {
            using var stage = new UpdateStaging(root, id, create: false, cleanup: true);
            if (inUse?.Invoke() == true) return;
            if (cutoff is DateTime limit && Directory.GetLastWriteTimeUtc(stage.DirectoryPath) >= limit) return;
            foreach (var file in Directory.EnumerateFileSystemEntries(stage.DirectoryPath))
            {
                if (Path.GetFileName(file) is not (HelperName or LogName)
                    && !StagedFileName().IsMatch(Path.GetFileName(file))) continue;
                using (OpenVerifiedFile(file)) { }
                File.Delete(file);
            }
            Directory.Delete(stage.DirectoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { }
    }

    public void Dispose()
    {
        for (var i = pins.Count - 1; i >= 0; i--) pins[i].Dispose();
    }

    [GeneratedRegex(@"\A(?:DesktopPlanner-Setup-[0-9]+\.[0-9]+\.[0-9]+-win-x64\.exe|setup-[0-9]+\.log)\z", RegexOptions.CultureInvariant)]
    private static partial Regex StagedFileName();

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes security);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
