using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using DxgiResult = Vortice.DXGI.ResultCode;

namespace Porthole.Media.Capture;

public enum CaptureResult
{
    /// <summary>A new desktop image was delivered to the handler.</summary>
    Frame,

    /// <summary>Nothing on screen changed within the timeout.</summary>
    NoChange,

    /// <summary>
    /// Windows took the screen away (resolution change, lock screen, UAC prompt, sign-out).
    /// Call <see cref="DesktopCapture.TryReopen"/> until it succeeds.
    /// </summary>
    Lost,
}

/// <summary>Receives a captured image: BGRA, top row first, <paramref name="pitch"/> bytes per row.</summary>
public unsafe delegate void FrameHandler(byte* bgra, int pitch, int width, int height);

/// <summary>
/// Captures the primary display with DXGI Desktop Duplication. Windows only reports a frame
/// when something on screen changed, so an idle desktop costs nothing.
/// Not thread-safe: use from one thread.
/// </summary>
public sealed unsafe class DesktopCapture : IDisposable
{
    private static readonly FeatureLevel[] FeatureLevels =
    [
        FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0,
    ];

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private CursorImage? _pendingCursor;
    private bool _hasImage;

    private DesktopCapture()
    {
    }

    /// <summary>Capture size, rounded down to even numbers because the video format needs that.</summary>
    public int Width { get; private set; }

    public int Height { get; private set; }

    public string AdapterName { get; private set; } = string.Empty;

    public string OutputName { get; private set; } = string.Empty;

    /// <summary>Opens the primary display. Throws if it cannot be captured right now.</summary>
    public static DesktopCapture OpenPrimary()
    {
        var capture = new DesktopCapture();
        try
        {
            capture.Open();
            return capture;
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    /// <summary>Tries to start capturing again after <see cref="CaptureResult.Lost"/>. The size may have changed.</summary>
    public bool TryReopen()
    {
        Close();
        try
        {
            Open();
            return true;
        }
        catch (Exception e) when (e is SharpGenException or InvalidOperationException)
        {
            Close();
            return false;
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the screen to change and hands the new image to
    /// <paramref name="onFrame"/>. The pointer is only valid during the call.
    /// </summary>
    public CaptureResult TryAcquire(uint timeoutMs, FrameHandler onFrame)
    {
        if (_duplication is null || _context is null || _device is null)
        {
            return CaptureResult.Lost;
        }

        var result = _duplication.AcquireNextFrame(timeoutMs, out var info, out IDXGIResource? resource);
        if (result.Code == DxgiResult.WaitTimeout.Code)
        {
            return CaptureResult.NoChange;
        }

        if (result.Failure)
        {
            // Access lost, device removed, session disconnected: all mean "start over".
            resource?.Dispose();
            return CaptureResult.Lost;
        }

        var imageChanged = false;
        try
        {
            // The pointer is not part of the desktop image. Windows reports its shape separately,
            // and only when the shape changes.
            if (info.PointerShapeBufferSize > 0)
            {
                ReadPointerShape(info.PointerShapeBufferSize);
            }

            using (resource)
            {
                // LastPresentTime of zero means only the mouse pointer moved.
                if (info.LastPresentTime != 0 && resource is not null)
                {
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    EnsureStaging(texture.Description);
                    _context.CopyResource(_staging!, texture);
                    imageChanged = true;
                    _hasImage = true;
                }
            }
        }
        finally
        {
            _duplication.ReleaseFrame();
        }

        if (!imageChanged)
        {
            return CaptureResult.NoChange;
        }

        DeliverStaging(onFrame);
        return CaptureResult.Frame;
    }

    /// <summary>
    /// Hands over the most recent image again, for when a fresh full frame is needed but the
    /// screen has not changed. Returns false if nothing has been captured yet.
    /// </summary>
    public bool TryReadLast(FrameHandler onFrame)
    {
        if (!_hasImage || _staging is null || _context is null)
        {
            return false;
        }

        DeliverStaging(onFrame);
        return true;
    }

    /// <summary>
    /// Returns the mouse pointer's picture if it has changed since the last call, otherwise null.
    /// Check after every <see cref="TryAcquire"/>, whatever it returned: the pointer can change
    /// while the rest of the screen stays the same.
    /// </summary>
    public CursorImage? TakeCursorChange()
    {
        var cursor = _pendingCursor;
        _pendingCursor = null;
        return cursor;
    }

    public void Dispose() => Close();

    private void ReadPointerShape(uint size)
    {
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            var result = _duplication!.GetFramePointerShape(size, (IntPtr)pointer, out _, out var shape);
            if (result.Failure)
            {
                return;
            }

            _pendingCursor = CursorImage.FromWindows(
                shape.Type, (int)shape.Width, (int)shape.Height, (int)shape.Pitch,
                shape.HotSpot.X, shape.HotSpot.Y, buffer) ?? _pendingCursor;
        }
    }

    private void Open()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter is not null; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output is not null; o++)
                {
                    using (output)
                    {
                        var description = output.Description;
                        var bounds = description.DesktopCoordinates;

                        // The primary display is the one whose top-left corner is the desktop origin.
                        if (!description.AttachedToDesktop || bounds.Left != 0 || bounds.Top != 0)
                        {
                            continue;
                        }

                        // The device must be created on the adapter that drives this display.
                        D3D11.D3D11CreateDevice(
                            adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, FeatureLevels,
                            out ID3D11Device? device).CheckError();
                        _device = device!;
                        _context = _device.ImmediateContext;

                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        _duplication = output1.DuplicateOutput(_device);

                        Width = (bounds.Right - bounds.Left) & ~1;
                        Height = (bounds.Bottom - bounds.Top) & ~1;
                        AdapterName = adapter.Description1.Description;
                        OutputName = description.DeviceName;
                        return;
                    }
                }
            }
        }

        throw new InvalidOperationException("No display is attached to the desktop.");
    }

    private void Close()
    {
        _staging?.Dispose();
        _staging = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _hasImage = false;
    }

    private void EnsureStaging(Texture2DDescription source)
    {
        if (_staging is not null)
        {
            var current = _staging.Description;
            if (current.Width == source.Width && current.Height == source.Height && current.Format == source.Format)
            {
                return;
            }

            _staging.Dispose();
            _staging = null;
        }

        var description = new Texture2DDescription(
            source.Format, source.Width, source.Height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _staging = _device!.CreateTexture2D(in description);

        // Rotated displays report swapped sizes; trust what the texture actually is.
        Width = (int)source.Width & ~1;
        Height = (int)source.Height & ~1;
    }

    private void DeliverStaging(FrameHandler onFrame)
    {
        var context = _context!;
        var mapped = context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            onFrame((byte*)mapped.DataPointer, (int)mapped.RowPitch, Width, Height);
        }
        finally
        {
            context.Unmap(_staging!, 0);
        }
    }
}
