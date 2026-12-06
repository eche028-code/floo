using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Porthole.Core.Clipboard;
using Porthole.Core.Wire;
using Timer = System.Windows.Forms.Timer;

namespace Porthole.Desktop;

/// <summary>
/// The Windows clipboard, for sharing. Notices when something is copied, reads text and
/// pictures from it, and writes them to it.
///
/// Windows ties clipboard notifications to a window, so this owns a hidden window on its own
/// thread. Everything that touches the clipboard happens on that thread.
///
/// What is read: plain text if there is any, otherwise a picture. Copied files, formatted
/// text and other formats are left alone and not shared.
/// </summary>
public sealed unsafe partial class WindowsClipboard : IClipboardDevice
{
    private const int WmClipboardUpdate = 0x031D;
    private const int WmRunQueued = 0x8001; // WM_APP + 1
    private const uint FormatBitmap = 2;
    private const uint FormatDib = 8;
    private const uint FormatUnicodeText = 13;
    private const uint GlobalMoveable = 0x0002;
    private static readonly nint MessageOnlyParent = -3;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly ConcurrentQueue<Action> _queued = new();
    private readonly Action? _onThreadStart;
    private Listener? _window;
    private Timer? _settle;
    private Exception? _startError;
    private nint _handle;
    private uint _pngFormat;
    private uint _ownSequence;
    private volatile bool _stopping;

    public WindowsClipboard()
        : this(null)
    {
    }

    /// <param name="onThreadStart">Runs first on the clipboard thread. Used by the self-check to move the thread to an isolated desktop.</param>
    internal WindowsClipboard(Action? onThreadStart)
    {
        _onThreadStart = onThreadStart;
        // Deliberately not a single-threaded-apartment thread. That setting makes Windows create a
        // hidden COM window as the thread starts, and this class uses the plain clipboard
        // functions, which need no COM.
        _thread = new Thread(Run) { IsBackground = true, Name = "Porthole clipboard" };
        _thread.Start();
        _ready.Wait();
        if (_startError is not null)
        {
            throw new InvalidOperationException($"Could not watch the clipboard: {_startError.Message}", _startError);
        }
    }

    public event Action<ClipboardContent>? Changed;

    public ClipboardContent? Read()
    {
        if (Thread.CurrentThread == _thread)
        {
            return ReadCore();
        }

        var done = new TaskCompletionSource<ClipboardContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => done.TrySetResult(ReadCore()));
        return done.Task.Wait(TimeSpan.FromSeconds(3)) ? done.Task.Result : null;
    }

    public void Set(ClipboardContent content) => Post(() => WriteCore(content, includePng: true));

    /// <summary>
    /// Writes a picture the way most programs do, as a plain bitmap with no PNG copy alongside.
    /// Exists so the self-check can exercise the bitmap reading path.
    /// </summary>
    internal void SetAsPlainBitmap(ClipboardContent picture) => Post(() => WriteCore(picture, includePng: false));

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        Post(Application.ExitThread);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        try
        {
            _onThreadStart?.Invoke();
            _pngFormat = RegisterClipboardFormatW("PNG");
            _window = new Listener(this);
            _window.CreateHandle(new CreateParams { Parent = MessageOnlyParent });
            _handle = _window.Handle;
            if (!AddClipboardFormatListener(_handle))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            // Programs often fill the clipboard in several steps. Wait for it to settle, then read once.
            var settle = new Timer { Interval = 60 };
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                ReportChange();
            };
            _settle = settle;
        }
        catch (Exception e)
        {
            _startError = e;
            _ready.Set();
            return;
        }

        _ready.Set();
        Application.Run();

        RemoveClipboardFormatListener(_handle);
        _settle?.Dispose();
        _window?.DestroyHandle();
    }

    private void Post(Action action)
    {
        _queued.Enqueue(action);
        PostMessageW(_handle, WmRunQueued, 0, 0);
    }

    private void RunQueued()
    {
        while (_queued.TryDequeue(out var action))
        {
            action();
        }
    }

    private void OnClipboardUpdate()
    {
        // A change this object made itself is not news.
        if (_stopping || GetClipboardSequenceNumber() == _ownSequence)
        {
            return;
        }

        _settle!.Stop();
        _settle.Start();
    }

    private void ReportChange()
    {
        if (_stopping || GetClipboardSequenceNumber() == _ownSequence)
        {
            return;
        }

        if (ReadCore() is { } content)
        {
            Changed?.Invoke(content);
        }
    }

    private ClipboardContent? ReadCore()
    {
        if (!Open())
        {
            return null;
        }

        try
        {
            if (IsClipboardFormatAvailable(FormatUnicodeText))
            {
                return ReadText();
            }

            // A PNG copy, when a program offers one, is exact and keeps transparency.
            if (_pngFormat != 0 && IsClipboardFormatAvailable(_pngFormat) &&
                ClipboardContent.FromPng(ReadBytes(_pngFormat)) is { } exact)
            {
                return exact;
            }

            return IsClipboardFormatAvailable(FormatBitmap) ? ReadBitmap() : null;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static ClipboardContent? ReadText()
    {
        var handle = GetClipboardData(FormatUnicodeText);
        if (handle == 0)
        {
            return null;
        }

        var size = (long)GlobalSize(handle);
        var pointer = (char*)GlobalLock(handle);
        if (pointer is null)
        {
            return null;
        }

        try
        {
            // The text ends at the first zero character, or at the end of the block if there is none.
            var limit = (int)Math.Min(size / 2, ClipboardLimits.MaxBytes);
            var length = new ReadOnlySpan<char>(pointer, limit).IndexOf('\0');
            return ClipboardContent.FromText(new string(pointer, 0, length < 0 ? limit : length));
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static byte[]? ReadBytes(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == 0)
        {
            return null;
        }

        var size = (long)GlobalSize(handle);
        if (size <= 0 || size > ClipboardLimits.MaxBytes)
        {
            return null;
        }

        var pointer = (byte*)GlobalLock(handle);
        if (pointer is null)
        {
            return null;
        }

        try
        {
            return new ReadOnlySpan<byte>(pointer, (int)size).ToArray();
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static ClipboardContent? ReadBitmap()
    {
        // Windows converts whatever bitmap format was copied into this one on request.
        var handle = GetClipboardData(FormatBitmap);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            using var image = Image.FromHbitmap(handle);
            if ((long)image.Width * image.Height > ClipboardLimits.MaxImagePixels)
            {
                return null;
            }

            using var png = new MemoryStream();
            image.Save(png, ImageFormat.Png);
            return ClipboardContent.FromPng(png.ToArray());
        }
        catch (Exception e) when (e is ExternalException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    private void WriteCore(ClipboardContent content, bool includePng)
    {
        nint text = 0, png = 0, dib = 0;
        try
        {
            if (content.Format == ClipboardFormat.Text)
            {
                text = AllocateText(content.Text);
            }
            else
            {
                dib = AllocateDib(content.Data);
                png = includePng ? AllocateBytes(content.Data.Span) : 0;
            }

            if ((text | png | dib) == 0 || !Open())
            {
                return;
            }

            try
            {
                EmptyClipboard();

                // Once SetClipboardData succeeds, Windows owns the memory and it must not be freed here.
                if (png != 0 && _pngFormat != 0 && SetClipboardData(_pngFormat, png) != 0)
                {
                    png = 0;
                }

                if (dib != 0 && SetClipboardData(FormatDib, dib) != 0)
                {
                    dib = 0;
                }

                if (text != 0 && SetClipboardData(FormatUnicodeText, text) != 0)
                {
                    text = 0;
                }
            }
            finally
            {
                CloseClipboard();
                _ownSequence = GetClipboardSequenceNumber();
            }
        }
        finally
        {
            Free(text);
            Free(png);
            Free(dib);
        }
    }

    private static nint AllocateText(string text)
    {
        var bytes = (nuint)(text.Length + 1) * sizeof(char);
        var handle = GlobalAlloc(GlobalMoveable, bytes);
        if (handle == 0)
        {
            return 0;
        }

        var pointer = (char*)GlobalLock(handle);
        if (pointer is null)
        {
            GlobalFree(handle);
            return 0;
        }

        text.AsSpan().CopyTo(new Span<char>(pointer, text.Length));
        pointer[text.Length] = '\0';
        GlobalUnlock(handle);
        return handle;
    }

    private static nint AllocateBytes(ReadOnlySpan<byte> data)
    {
        var handle = GlobalAlloc(GlobalMoveable, (nuint)data.Length);
        if (handle == 0)
        {
            return 0;
        }

        var pointer = (byte*)GlobalLock(handle);
        if (pointer is null)
        {
            GlobalFree(handle);
            return 0;
        }

        data.CopyTo(new Span<byte>(pointer, data.Length));
        GlobalUnlock(handle);
        return handle;
    }

    /// <summary>
    /// Turns a PNG into the bitmap layout every Windows program can paste: a 40-byte header,
    /// then 24-bit pixel rows from the bottom of the picture upwards. Transparent areas become white.
    /// Returns 0 if the PNG cannot be decoded.
    /// </summary>
    private static nint AllocateDib(ReadOnlyMemory<byte> pngBytes)
    {
        try
        {
            using var stream = new MemoryStream(pngBytes.ToArray());
            using var decoded = new Bitmap(stream);
            int width = decoded.Width, height = decoded.Height;
            if ((long)width * height > ClipboardLimits.MaxImagePixels)
            {
                return 0;
            }

            using var flat = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(flat))
            {
                graphics.Clear(Color.White);
                graphics.DrawImage(decoded, new Rectangle(0, 0, width, height));
            }

            var bits = flat.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                const int headerSize = 40;
                var stride = Math.Abs(bits.Stride);
                var total = headerSize + (long)stride * height;
                var handle = GlobalAlloc(GlobalMoveable, (nuint)total);
                if (handle == 0)
                {
                    return 0;
                }

                var target = (byte*)GlobalLock(handle);
                if (target is null)
                {
                    GlobalFree(handle);
                    return 0;
                }

                new Span<byte>(target, headerSize).Clear();
                *(int*)target = headerSize;                      // biSize
                *(int*)(target + 4) = width;                     // biWidth
                *(int*)(target + 8) = height;                    // biHeight, positive: bottom row first
                *(short*)(target + 12) = 1;                      // biPlanes
                *(short*)(target + 14) = 24;                     // biBitCount
                *(int*)(target + 20) = stride * height;          // biSizeImage

                var source = (byte*)bits.Scan0;
                for (var row = 0; row < height; row++)
                {
                    Buffer.MemoryCopy(
                        source + (long)(height - 1 - row) * bits.Stride,
                        target + headerSize + (long)row * stride,
                        stride,
                        stride);
                }

                GlobalUnlock(handle);
                return handle;
            }
            finally
            {
                flat.UnlockBits(bits);
            }
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException)
        {
            return 0;
        }
    }

    private bool Open()
    {
        // Only one program can have the clipboard open at a time. Others usually let go within milliseconds.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(_handle))
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return false;
    }

    private static void Free(nint handle)
    {
        if (handle != 0)
        {
            GlobalFree(handle);
        }
    }

    private sealed class Listener(WindowsClipboard owner) : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WmClipboardUpdate:
                    owner.OnClipboardUpdate();
                    break;
                case WmRunQueued:
                    owner.RunQueued();
                    break;
            }

            base.WndProc(ref m);
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, int message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string name);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);
}
