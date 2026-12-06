using System.Collections.Concurrent;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Porthole.Core.Clipboard;
using Porthole.Core.Wire;

namespace Porthole.Desktop;

/// <summary>
/// Tests reading, writing and watching the Windows clipboard without touching the clipboard
/// the person is using.
///
/// Windows keeps one clipboard per "window station". Programs you can see all share the
/// interactive one. This check creates a private window station, moves the process into it,
/// and does its copying and pasting there. Web browsers use the same mechanism to keep
/// sandboxed pages away from the clipboard.
///
/// Because a process can only make this move before it has created any windows, the check
/// must run in a process of its own, started just for it.
/// </summary>
public static partial class ClipboardSelfCheck
{
    private const uint WindowStationAllAccess = 0x37F;
    private const uint GenericAll = 0x10000000;

    public static (bool Ok, string Detail) RunIsolated()
    {
        var station = CreateWindowStationW(null, 0, WindowStationAllAccess, 0);
        if (station == 0 || !SetProcessWindowStation(station))
        {
            return (false, $"could not set up an isolated clipboard (Windows error {Marshal.GetLastPInvokeError()}); your clipboard was not touched");
        }

        var desktop = CreateDesktopW("Default", null, 0, 0, GenericAll, 0);
        if (desktop == 0)
        {
            return (false, $"could not set up an isolated desktop (Windows error {Marshal.GetLastPInvokeError()}); your clipboard was not touched");
        }

        // Every thread that will touch a clipboard must first be moved to the private desktop.
        // If the move fails the thread would still be on the real desktop, with the real
        // clipboard, so that is treated as fatal: nothing after it runs.
        void Attach()
        {
            if (!SetThreadDesktop(desktop))
            {
                throw new InvalidOperationException(
                    $"could not move to the isolated desktop (Windows error {Marshal.GetLastPInvokeError()}); your clipboard was not touched");
            }
        }

        try
        {
            Attach();
            using var mine = new WindowsClipboard(Attach);
            using var other = new WindowsClipboard(Attach); // plays the part of another program
            using var seen = new BlockingCollection<ClipboardContent>();
            mine.Changed += seen.Add;

            // 1. Text copied by another program is noticed and arrives intact, accents and emoji included.
            var text = ClipboardContent.FromText("Porthole clipboard check: café 你好 🙂\r\nsecond line")!;
            other.Set(text);
            if (!seen.TryTake(out var got, 3000))
            {
                return (false, "text copied by another program was not noticed");
            }

            if (got.Fingerprint != text.Fingerprint)
            {
                return (false, "text copied by another program arrived altered");
            }

            // 2. What this object writes itself must not come back as a change, or two PCs would echo forever.
            var own = ClipboardContent.FromText("written by Porthole itself")!;
            mine.Set(own);
            if (seen.TryTake(out _, 600))
            {
                return (false, "its own clipboard write was reported back as a change");
            }

            if (mine.Read()?.Fingerprint != own.Fingerprint)
            {
                return (false, "text written to the clipboard did not read back");
            }

            // 3. A picture that comes with a PNG copy arrives byte for byte.
            var picture = TestPicture(64, 48);
            other.Set(picture);
            if (!seen.TryTake(out got, 3000) || got.Fingerprint != picture.Fingerprint)
            {
                return (false, "a picture with a PNG copy did not arrive intact");
            }

            // 4. A picture offered only as a plain bitmap, the way most screenshots arrive, is converted without loss.
            other.SetAsPlainBitmap(TestPicture(80, 40));
            if (!seen.TryTake(out got, 3000) || got.Format != ClipboardFormat.Png)
            {
                return (false, "a plain bitmap picture was not noticed");
            }

            if ((got.Width, got.Height) != (80, 40) || !SamePixels(got, TestPicture(80, 40)))
            {
                return (false, $"a plain bitmap picture arrived altered ({got.Width}x{got.Height})");
            }

            return (true, "text and pictures were copied, noticed and read back in an isolated test area; your clipboard was not touched");
        }
        catch (Exception e) when (e is InvalidOperationException or ExternalException)
        {
            return (false, $"the clipboard could not be used: {e.Message}");
        }
    }

    private static ClipboardContent TestPicture(int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, PatternColour(x, y, width, height));
            }
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return ClipboardContent.FromPng(stream.ToArray())!;
    }

    private static Color PatternColour(int x, int y, int width, int height) =>
        Color.FromArgb(255 * x / (width - 1), 255 * y / (height - 1), (x * 7 + y * 13) % 256);

    private static bool SamePixels(ClipboardContent a, ClipboardContent b)
    {
        using var first = new Bitmap(new MemoryStream(a.Data.ToArray()));
        using var second = new Bitmap(new MemoryStream(b.Data.ToArray()));
        if (first.Size != second.Size)
        {
            return false;
        }

        for (var y = 0; y < first.Height; y += 3)
        {
            for (var x = 0; x < first.Width; x += 3)
            {
                if (first.GetPixel(x, y).ToArgb() != second.GetPixel(x, y).ToArgb())
                {
                    return false;
                }
            }
        }

        return true;
    }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowStationW(string? name, uint flags, uint access, nint security);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWindowStation(nint station);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateDesktopW(string name, string? device, nint mode, uint flags, uint access, nint security);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetThreadDesktop(nint desktop);
}
