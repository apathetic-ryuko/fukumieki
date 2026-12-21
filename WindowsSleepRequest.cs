using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fukumieki;

internal enum WindowsPowerRequestType
{
    DisplayRequired = 0,
    SystemRequired = 1
}

internal sealed class WindowsSleepRequest : IDisposable
{
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 1;
    private readonly SafeFileHandle _handle;

    private readonly WindowsPowerRequestType _type;

    private WindowsSleepRequest(SafeFileHandle handle, WindowsPowerRequestType type)
    {
        _handle = handle;
        _type = type;
    }

    internal static WindowsSleepRequest? TryCreate(WindowsPowerRequestType type)
    {
        var context = new ReasonContext
        {
            Version = PowerRequestContextVersion,
            Flags = PowerRequestContextSimpleString,
            SimpleReasonString = type == WindowsPowerRequestType.DisplayRequired
                ? "Fukumieki удерживает экран включённым."
                : "Fukumieki предотвращает сон, пока приложение открыто."
        };
        var handle = PowerCreateRequest(ref context);
        if (!handle.IsInvalid && PowerSetRequest(handle, type))
        {
            return new WindowsSleepRequest(handle, type);
        }

        handle.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (_handle.IsClosed) return;
        PowerClearRequest(_handle, _type);
        _handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;

        // The native union is sized for its detailed variant. The simple string occupies only its first slot.
        public uint ReservedReasonId;
        public uint ReservedReasonCount;
        public IntPtr ReservedReasonStrings;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle request, WindowsPowerRequestType requestType);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle request, WindowsPowerRequestType requestType);
}
