using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace ShortcutFinder.Interop;

internal static class ShellLinkInterop
{
    public const uint SLGP_SHORTPATH = 0x1;
    public const uint SLGP_UNCPRIORITY = 0x2;
    public const uint SLGP_RAWPATH = 0x4;

    public const int STGM_READ = 0x00000000;
    public const int STGM_READWRITE = 0x00000002;

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLinkCoClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);

        [PreserveSig]
        int GetIDList(out IntPtr ppidl);

        [PreserveSig]
        int SetIDList(IntPtr pidl);

        [PreserveSig]
        int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);

        [PreserveSig]
        int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

        [PreserveSig]
        int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);

        [PreserveSig]
        int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

        [PreserveSig]
        int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);

        [PreserveSig]
        int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

        [PreserveSig]
        int GetHotkey(out ushort pwHotkey);

        [PreserveSig]
        int SetHotkey(ushort wHotkey);

        [PreserveSig]
        int GetShowCmd(out int piShowCmd);

        [PreserveSig]
        int SetShowCmd(int iShowCmd);

        [PreserveSig]
        int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);

        [PreserveSig]
        int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

        [PreserveSig]
        int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);

        [PreserveSig]
        int Resolve(IntPtr hwnd, uint fFlags);

        [PreserveSig]
        int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetShortcutTargetW(
        string szShortcutTarget,
        StringBuilder szProductCode,
        StringBuilder szFeatureId,
        StringBuilder szComponentCode);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetComponentPathW(
        string szProduct,
        string szComponent,
        StringBuilder lpPathBuf,
        ref int pcchBuf);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW_64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct SHFILEOPSTRUCTW_32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation64(ref SHFILEOPSTRUCTW_64 lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation32(ref SHFILEOPSTRUCTW_32 lpFileOp);

    public static bool IsValidMsiAdvertisedShortcut(string shortcutPath)
    {
        try
        {
            var productCode = new StringBuilder(64);
            var featureId = new StringBuilder(256);
            var componentCode = new StringBuilder(64);

            uint result = MsiGetShortcutTargetW(shortcutPath, productCode, featureId, componentCode);
            if (result != 0)
                return false;

            // If product exists without component code, treat as valid MSI feature shortcut
            if (componentCode.Length == 0)
                return true;

            int cch = 1024;
            var pathBuf = new StringBuilder(cch);
            int installState = MsiGetComponentPathW(productCode.ToString(), componentCode.ToString(), pathBuf, ref cch);

            // INSTALLSTATE_ADVERTISED (1), INSTALLSTATE_LOCAL (3), INSTALLSTATE_SOURCE (4)
            if (installState == 1)
                return true;

            if (installState is 3 or 4)
            {
                string compPath = pathBuf.ToString();
                return string.IsNullOrWhiteSpace(compPath) || File.Exists(compPath) || Directory.Exists(compPath);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool SendToRecycleBin(IEnumerable<string> paths, out string? errorMessage)
    {
        errorMessage = null;
        var existingPaths = paths.Where(File.Exists).ToList();
        if (existingPaths.Count == 0)
            return true;

        // SHFileOperation expects double-null-terminated string list
        string pFrom = string.Join('\0', existingPaths) + "\0\0";
        ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;

        int rc;
        bool aborted;
        if (IntPtr.Size == 8)
        {
            var op = new SHFILEOPSTRUCTW_64
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                fFlags = flags
            };
            rc = SHFileOperation64(ref op);
            aborted = op.fAnyOperationsAborted;
        }
        else
        {
            var op = new SHFILEOPSTRUCTW_32
            {
                wFunc = FO_DELETE,
                pFrom = pFrom,
                fFlags = flags
            };
            rc = SHFileOperation32(ref op);
            aborted = op.fAnyOperationsAborted;
        }

        if (rc != 0 || aborted)
        {
            errorMessage = $"Silme işlemi tamamlanamadı (Hata kodu: 0x{rc:X}).";
            return false;
        }

        return true;
    }

    public static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (File.Exists(path) || Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        else
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
        }
    }
}
