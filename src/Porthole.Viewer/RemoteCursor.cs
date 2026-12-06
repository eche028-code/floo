using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Porthole.Core.Wire;

namespace Porthole.Viewer;

/// <summary>
/// A Windows mouse pointer built from the picture the host sent, so the pointer over the
/// viewer window looks the way it does on the remote PC: I-beam over text, arrows on a
/// window edge, and so on.
/// </summary>
internal sealed partial class RemoteCursor : IDisposable
{
    private nint _handle;

    private RemoteCursor(nint handle)
    {
        _handle = handle;
        Cursor = new Cursor(handle);
    }

    public Cursor Cursor { get; }

    public static RemoteCursor? Create(CursorShape shape)
    {
        using var bitmap = new Bitmap(shape.Width, shape.Height, PixelFormat.Format32bppArgb);
        var locked = bitmap.LockBits(
            new Rectangle(0, 0, shape.Width, shape.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < shape.Height; y++)
            {
                Marshal.Copy(shape.Bgra, y * shape.Width * 4, locked.Scan0 + y * locked.Stride, shape.Width * 4);
            }
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }

        // Windows only lets a hot spot be set by rebuilding the icon as a cursor.
        var icon = bitmap.GetHicon();
        try
        {
            if (!GetIconInfo(icon, out var info))
            {
                return null;
            }

            try
            {
                info.IsIcon = 0;
                info.HotX = shape.HotX;
                info.HotY = shape.HotY;
                var handle = CreateIconIndirect(in info);
                return handle == 0 ? null : new RemoteCursor(handle);
            }
            finally
            {
                DeleteObject(info.Mask);
                DeleteObject(info.Color);
            }
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            Cursor.Dispose();
            DestroyIcon(_handle);
            _handle = 0;
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetIconInfo(nint icon, out ICONINFO info);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconIndirect(in ICONINFO info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int IsIcon;
        public uint HotX;
        public uint HotY;
        public nint Mask;
        public nint Color;
    }
}
