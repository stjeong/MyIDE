using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyIDE;

public static class ShellIcons
{
    public static ImageSource? Folder { get; } = LoadFolderIcon();

    private static readonly Dictionary<string, ImageSource?> files = new(StringComparer.OrdinalIgnoreCase);

    // The small icon the shell shows for files of this extension. Read once for an extension, by the
    // name alone: the file is not opened, so it need not be there.
    public static ImageSource? OfFile(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        if (CppIcons.Of(extension) is { } drawn)
            return drawn;
        lock (files)
        {
            if (!files.TryGetValue(extension, out var image))
                files[extension] = image = LoadFileIcon(extension);
            return image;
        }
    }

    private static ImageSource? LoadFileIcon(string extension)
    {
        const uint normalFile = 0x80;
        const uint icon = 0x100, smallIcon = 0x1, useFileAttributes = 0x10;
        var info = new FileInfo();
        try
        {
            if (SHGetFileInfo("file" + extension, normalFile, ref info, (uint)Marshal.SizeOf<FileInfo>(),
                    icon | smallIcon | useFileAttributes) == IntPtr.Zero || info.Icon == IntPtr.Zero)
                return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (info.Icon != IntPtr.Zero)
                DestroyIcon(info.Icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref FileInfo info, uint size, uint flags);

    private static ImageSource? LoadFolderIcon()
    {
        const uint folder = 3;
        const uint smallIconHandle = 0x101;
        var info = new StockIconInfo { Size = (uint)Marshal.SizeOf<StockIconInfo>() };
        if (SHGetStockIconInfo(folder, smallIconHandle, ref info) < 0 || info.Icon == IntPtr.Zero)
            return null;

        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        finally
        {
            DestroyIcon(info.Icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint Size;
        public IntPtr Icon;
        public int SystemImageIndex;
        public int IconIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Path;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetStockIconInfo(uint identifier, uint flags, ref StockIconInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
