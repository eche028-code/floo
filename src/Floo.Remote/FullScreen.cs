namespace Floo.Remote;

/// <summary>
/// Switches a window between covering its whole monitor, taskbar included, and an ordinary
/// window, and puts it back where it was. While the window covers the monitor, the
/// <see cref="ConnectionBar"/> at the top of the screen is the way back out.
/// </summary>
internal sealed partial class FullScreen
{
    private const int SwRestore = 9;

    private readonly Form _window;
    private readonly ConnectionBar _bar;
    private Rectangle _windowedBounds;
    private bool _windowedMaximized;

    public FullScreen(Form window, ConnectionBar bar)
    {
        _window = window;
        _bar = bar;
    }

    /// <summary>True while the window covers its monitor (including while it is minimised from there).</summary>
    public bool IsOn { get; private set; }

    /// <summary>Raised after the window has gone full screen or come back to a window.</summary>
    public event Action? Changed;

    public void Toggle() => Set(!IsOn);

    public void Set(bool on)
    {
        if (on == IsOn || _window.IsDisposed)
        {
            return;
        }

        if (on)
        {
            _windowedMaximized = _window.WindowState == FormWindowState.Maximized;
            _windowedBounds = _window.WindowState == FormWindowState.Normal ? _window.Bounds : _window.RestoreBounds;
            IsOn = true;

            // Maximising a window with no border covers the whole monitor. A window that is
            // already maximised would keep the space the taskbar uses, so it goes through normal first.
            _window.WindowState = FormWindowState.Normal;
            _window.FormBorderStyle = FormBorderStyle.None;
            _window.WindowState = FormWindowState.Maximized;
            _bar.Start();
        }
        else
        {
            IsOn = false;
            _bar.Stop();
            _window.WindowState = FormWindowState.Normal;
            _window.FormBorderStyle = FormBorderStyle.Sizable;
            _window.Bounds = _windowedBounds;
            if (_windowedMaximized)
            {
                _window.WindowState = FormWindowState.Maximized;
            }
        }

        Changed?.Invoke();
    }

    /// <summary>Shows a minimised window again as it was before: full screen, maximised or normal.</summary>
    public void Restore()
    {
        if (_window.WindowState == FormWindowState.Minimized && _window.IsHandleCreated)
        {
            ShowWindow(_window.Handle, SwRestore);
        }
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);
}
