using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CsiMcp;

internal static class Junction
{
    /// <summary>
    /// Points an existing junction at another folder in one step, so a client that starts the server at the
    /// same moment always finds one. Deleting and recreating it would leave a gap.
    /// </summary>
    internal static void Retarget(string junction, string target)
    {
        if (!PreloadAssemblies.IsJunction(junction)) throw new IOException("The folder to switch is not a junction.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The new version's folder does not exist.");
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + full), print = Encoding.Unicode.GetBytes(full);
        // REPARSE_DATA_BUFFER for a mount point: header, four offsets and lengths, then both names with a terminating zero.
        int names = substitute.Length + 2 + print.Length + 2;
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(0xA0000003u); // IO_REPARSE_TAG_MOUNT_POINT
            writer.Write((ushort)(8 + names));
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)substitute.Length);
            writer.Write((ushort)(substitute.Length + 2));
            writer.Write((ushort)print.Length);
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
        }
        byte[] data = buffer.ToArray();
        const uint write = 0x40000000, shareAll = 7, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000, setReparsePoint = 0x000900A4;
        using var handle = CreateFile(junction, write, shareAll, 0, openExisting, openReparsePoint | backupSemantics, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!DeviceIoControl(handle, setReparsePoint, data, data.Length, 0, 0, out _, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);
}
