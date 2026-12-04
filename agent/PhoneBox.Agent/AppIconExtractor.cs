#if WINDOWS
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Extracts 256px PNG app icons on Windows for both classic shortcuts/executables (SHDefExtractIconW)
/// and packaged Store/MSIX apps (IShellItemImageFactory with 32-bit DIB alpha preservation).
/// </summary>
internal static class AppIconExtractor
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHDefExtractIconW(string file, int index, uint flags,
        out IntPtr large, IntPtr small, uint size);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Width, Height; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr value, int size, out DibSection bitmap);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DibSection
    {
        public NativeBitmap Bitmap;
        public BitmapInfoHeader Header;
        public uint RedMask, GreenMask, BlueMask;
        public IntPtr Section;
        public uint Offset;
    }

    public static byte[]? ExtractClassic(string target, string? iconLocation)
    {
        if (!string.IsNullOrWhiteSpace(iconLocation))
        {
            var resource = Environment.ExpandEnvironmentVariables(iconLocation.Trim());
            var index = 0;
            var comma = resource.LastIndexOf(',');
            if (comma >= 0 && int.TryParse(resource[(comma + 1)..], out var parsed))
            {
                index = parsed;
                resource = resource[..comma];
            }
            var bytes = ReadClassic(resource.Trim().Trim('"'), index);
            if (bytes is not null) return bytes;
        }
        return ReadClassic(Environment.ExpandEnvironmentVariables(target), 0);
    }

    private static byte[]? ReadClassic(string file, int index)
    {
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file)
            || file.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(file))
            return null;
        var handle = IntPtr.Zero;
        try
        {
            if (SHDefExtractIconW(file, index, 0, out handle, IntPtr.Zero, 256) != 0 || handle == IntPtr.Zero)
                return null;
            using var icon = Icon.FromHandle(handle);
            using var bitmap = icon.ToBitmap();
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        catch { return null; }
        finally { if (handle != IntPtr.Zero) DestroyIcon(handle); }
    }

    public static byte[]? ExtractPackaged(string aumid)
    {
        if (!AppCatalog.IsValidAumid(aumid)) return null;
        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        var handle = IntPtr.Zero;
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(@"shell:AppsFolder\" + aumid, IntPtr.Zero, ref iid, out factory) < 0)
                return null;
            // SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK | SIIGBF_SCALEUP
            if (factory.GetImage(new NativeSize { Width = 256, Height = 256 }, 0x105, out handle) < 0 || handle == IntPtr.Zero)
                return null;
            using var bitmap = CopyDibPreservingAlpha(handle);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        catch { return null; }
        finally
        {
            if (handle != IntPtr.Zero) DeleteObject(handle);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (initialized >= 0) CoUninitialize();
        }
    }

    private static Bitmap CopyDibPreservingAlpha(IntPtr handle)
    {
        if (GetObject(handle, Marshal.SizeOf<DibSection>(), out var data) != 0
            && data.Bitmap.BitsPixel == 32 && data.Bitmap.Bits != IntPtr.Zero)
        {
            var pixels = data.Bitmap;
            using var view = new Bitmap(pixels.Width, Math.Abs(pixels.Height), pixels.WidthBytes,
                PixelFormat.Format32bppPArgb, pixels.Bits);
            var copy = view.Clone(new Rectangle(0, 0, view.Width, view.Height), PixelFormat.Format32bppArgb);
            if (data.Header.Height > 0) copy.RotateFlip(RotateFlipType.RotateNoneFlipY);
            return copy;
        }
        return Image.FromHbitmap(handle);
    }
}
#endif
