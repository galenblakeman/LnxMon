using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using MonCore.Linux;

namespace LnxMon;

internal sealed class GlobalShowShortcut : IDisposable
{
    private const byte ToggleSignal = 1, ActivateSignal = 2;
    private static readonly string PipeName = "LnxMon." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(LinuxUsageArchiveStore.StatePath(".desktop.lock")))))[..24];
    private readonly CancellationTokenSource _stopping = new();
    private readonly X11Shortcut? _x11;
    private readonly Task _listener;
    private readonly GlobalShortcutPortal? _portal;

    internal GlobalShowShortcut(Action toggle, Action activate)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            _x11 = X11Shortcut.TryRegister(toggle);

        if (_x11 is null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
            Tmds.DBus.Protocol.DBusAddress.Session is { } address)
            _portal = new GlobalShortcutPortal(address, toggle, _stopping.Token);

        _listener = ListenAsync(toggle, activate, _stopping.Token);
    }

    internal string Status => _x11 is not null ? "Ctrl+Shift+M" :
        _portal?.Binding ?? "Desktop-assigned (lnxmon --toggle)";

    internal static bool TrySignal(bool toggle)
    {
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        try
        {
            client.Connect(2_000);
            client.WriteByte(toggle ? ToggleSignal : ActivateSignal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task ListenAsync(Action toggle, Action activate, CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
                await ListenForSignalAsync(toggle, activate, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsListenerError(ex))
        {
            if (!stopping.IsCancellationRequested)
                System.Diagnostics.Trace.WriteLine($"Show/hide command unavailable: {ex.Message}");
        }
    }

    private static async Task ListenForSignalAsync(Action toggle, Action activate, CancellationToken stopping)
    {
        using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await server.WaitForConnectionAsync(stopping).ConfigureAwait(false);
        var signal = new byte[1];
        if (await server.ReadAsync(signal, stopping).ConfigureAwait(false) != 1) return;
        var action = signal[0] switch
        {
            ToggleSignal => toggle,
            ActivateSignal => activate,
            _ => null
        };
        if (action is not null)
            Dispatcher.UIThread.Post(() => { if (!stopping.IsCancellationRequested) action(); });
    }

    private static bool IsListenerError(Exception error) =>
        error is OperationCanceledException or IOException or UnauthorizedAccessException;

    public void Dispose()
    {
        _x11?.Dispose();
        _stopping.Cancel();
        _portal?.Dispose();
        _ = _listener.ContinueWith(_ => _stopping.Dispose(), TaskScheduler.Default);
    }

    private sealed class X11Shortcut : IDisposable
    {
        private const ushort Shift = 1, CapsLock = 2, Control = 4;
        private readonly nint _display;
        private readonly nint _connection;
        private readonly DispatcherTimer _timer;
        private bool _pressed;

        private X11Shortcut(nint display, nint connection, Action toggle)
        {
            _display = display;
            _connection = connection;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
            _timer.Tick += (_, _) => ReadEvents(toggle);
            _timer.Start();
        }

        internal static X11Shortcut? TryRegister(Action toggle)
        {
            try
            {
                var display = XOpenDisplay(0);
                return display == 0 ? null : RegisterOnDisplay(display, toggle);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        private static X11Shortcut? RegisterOnDisplay(nint display, Action toggle)
        {
            X11Shortcut? shortcut = null;
            try
            {
                var connection = XGetXCBConnection(display);
                if (connection == 0) return null;
                XSetEventQueueOwner(display, 1);
                var code = XKeysymToKeycode(display, 'm');
                if (code == 0) return null;
                XkbSetDetectableAutoRepeat(display, 1, out _);
                if (TryGrabKey(display, connection, code))
                    shortcut = new X11Shortcut(display, connection, toggle);
                return shortcut;
            }
            finally
            {
                if (shortcut is null) XCloseDisplay(display);
            }
        }

        private static bool TryGrabKey(nint display, nint connection, byte code)
        {
            var root = (uint)XDefaultRootWindow(display);
            var numLock = ModifierMask(display, 0xff7f);
            var scrollLock = ModifierMask(display, 0xff14);
            foreach (var modifiers in GrabModifierMasks(numLock, scrollLock))
            {
                var cookie = xcb_grab_key_checked(connection, 0, root, modifiers, code, 1, 1);
                var error = xcb_request_check(connection, cookie);
                if (error == 0) continue;
                Free(error);
                return false;
            }
            return true;
        }

        private static IEnumerable<ushort> GrabModifierMasks(int numLock, int scrollLock)
        {
            int[] locks = [0, CapsLock, numLock, scrollLock, CapsLock | numLock, CapsLock | scrollLock,
                numLock | scrollLock, CapsLock | numLock | scrollLock];
            return locks.Distinct().Select(mask => (ushort)(Control | Shift | mask));
        }

        private static int ModifierMask(nint display, nuint symbol)
        {
            var code = XKeysymToKeycode(display, symbol);
            if (code == 0) return 0;
            var map = XGetModifierMapping(display);
            if (map == 0) return 0;
            try
            {
                return FindModifierMask(Marshal.ReadIntPtr(map, IntPtr.Size), Marshal.ReadInt32(map), code);
            }
            finally { XFreeModifiermap(map); }
        }

        private static int FindModifierMask(nint keys, int keysPerModifier, byte code)
        {
            for (var modifier = 0; modifier < 8; modifier++)
                for (var index = 0; index < keysPerModifier; index++)
                    if (Marshal.ReadByte(keys, modifier * keysPerModifier + index) == code)
                        return 1 << modifier;
            return 0;
        }

        private void ReadEvents(Action toggle)
        {
            while (xcb_poll_for_event(_connection) is var item && item != 0)
            {
                var type = Marshal.ReadByte(item) & 0x7f;
                Free(item);
                if (IsNewKeyPress(type, ref _pressed)) toggle();
            }
        }

        private static bool IsNewKeyPress(int type, ref bool pressed)
        {
            if (type == 3) pressed = false;
            if (type != 2 || pressed) return false;
            pressed = true;
            return true;
        }

        public void Dispose()
        {
            _timer.Stop();
            XCloseDisplay(_display);
        }

        [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
        [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
        [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
        [DllImport("libX11.so.6")] private static extern byte XKeysymToKeycode(nint display, nuint symbol);
        [DllImport("libX11.so.6")] private static extern nint XGetModifierMapping(nint display);
        [DllImport("libX11.so.6")] private static extern int XFreeModifiermap(nint map);
        [DllImport("libX11.so.6")] private static extern int XkbSetDetectableAutoRepeat(nint display, int enabled, out int supported);
        [DllImport("libX11-xcb.so.1")] private static extern nint XGetXCBConnection(nint display);
        [DllImport("libX11-xcb.so.1")] private static extern void XSetEventQueueOwner(nint display, int owner);
        [DllImport("libxcb.so.1")] private static extern uint xcb_grab_key_checked(nint connection, byte ownerEvents,
            uint window, ushort modifiers, byte key, byte pointerMode, byte keyboardMode);
        [DllImport("libxcb.so.1")] private static extern nint xcb_request_check(nint connection, uint cookie);
        [DllImport("libxcb.so.1")] private static extern nint xcb_poll_for_event(nint connection);
        [DllImport("libc", EntryPoint = "free")] private static extern void Free(nint pointer);
    }
}
