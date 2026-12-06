using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace Porthole.Media.Codec;

/// <summary>Start-up and object creation for Windows Media Foundation, which provides the H.264 codec.</summary>
internal static partial class MediaFoundationRuntime
{
    /// <summary>Microsoft's software H.264 encoder, present on every Windows 10 and 11 install.</summary>
    public static readonly Guid H264EncoderMft = new("6ca50344-051a-4ded-9779-a43305165e35");

    /// <summary>Microsoft's H.264 decoder.</summary>
    public static readonly Guid H264DecoderMft = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");

    private const uint ClsctxInprocServer = 0x1;
    private const uint CoinitMultithreaded = 0x0;
    private static readonly Lock Gate = new();
    private static bool _started;

    /// <summary>Call on any thread before it creates or uses a codec.</summary>
    public static void EnsureReady()
    {
        // COM is per thread. A failure here means the thread already chose an apartment, which is fine.
        _ = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded);

        lock (Gate)
        {
            if (!_started)
            {
                MediaFactory.MFStartup(false).CheckError();
                _started = true;
            }
        }
    }

    public static IMFTransform CreateTransform(Guid clsid)
    {
        var iid = typeof(IMFTransform).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, IntPtr.Zero, ClsctxInprocServer, in iid, out var pointer));
        return new IMFTransform(pointer);
    }

    public static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);
}

/// <summary>
/// ICodecAPI, the interface encoders expose for settings such as bitrate and low-latency mode.
/// Only the first seven methods are declared; nothing past SetValue is called.
/// </summary>
[ComImport]
[Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICodecApi
{
    [PreserveSig]
    int IsSupported(ref Guid api);

    [PreserveSig]
    int IsModifiable(ref Guid api);

    [PreserveSig]
    int GetParameterRange(ref Guid api, out object min, out object max, out object delta);

    [PreserveSig]
    int GetParameterValues(ref Guid api, out IntPtr values, out uint count);

    [PreserveSig]
    int GetDefaultValue(ref Guid api, out object value);

    [PreserveSig]
    int GetValue(ref Guid api, out object value);

    [PreserveSig]
    int SetValue(ref Guid api, [In] ref object value);
}

/// <summary>Property identifiers from the Windows SDK header codecapi.h.</summary>
internal static class CodecProperty
{
    public static readonly Guid LowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid BPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
}

/// <summary>Wraps a transform's ICodecAPI and remembers which settings it refused.</summary>
internal sealed class CodecSettings : IDisposable
{
    private readonly object? _rcw;
    private readonly ICodecApi? _api;

    public CodecSettings(IMFTransform transform)
    {
        try
        {
            _rcw = Marshal.GetObjectForIUnknown(transform.NativePointer);
            _api = _rcw as ICodecApi;
        }
        catch (Exception e) when (e is InvalidCastException or COMException)
        {
            _api = null;
        }
    }

    /// <summary>Names of the settings the codec rejected, for the diagnostics report.</summary>
    public List<string> Rejected { get; } = [];

    public bool Set(Guid property, string name, object value)
    {
        if (_api is null)
        {
            Rejected.Add(name);
            return false;
        }

        var hr = _api.SetValue(ref property, ref value);
        if (hr < 0)
        {
            Rejected.Add($"{name} (0x{hr:X8})");
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_rcw is not null && Marshal.IsComObject(_rcw))
        {
            Marshal.ReleaseComObject(_rcw);
        }
    }
}
