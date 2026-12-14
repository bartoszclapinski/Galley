using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Galley.Desktop.Services;

/// <summary>
/// Getting the owner's attention without taking the screen from him: the taskbar button flashes until the window is
/// brought to the front, and Windows plays its notification sound. Nothing happens on other systems.
/// </summary>
internal static class Attention
{
    public static void Flash(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } handle || handle == IntPtr.Zero)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = FlashTray | FlashUntilForeground, Count = uint.MaxValue, Timeout = 0,
        };
        FlashWindowEx(ref info);
    }

    public static void Sound()
    {
        if (OperatingSystem.IsWindows())
        {
            MessageBeep(Asterisk);
        }
    }

    private const uint FlashTray = 0x2;
    private const uint FlashUntilForeground = 0xC;
    private const uint Asterisk = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint type);
}
