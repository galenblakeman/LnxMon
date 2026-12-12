using Avalonia.Threading;
using Tmds.DBus.Protocol;

namespace LnxMon;

internal sealed class GlobalShortcutPortal : IDisposable
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Desktop = "/org/freedesktop/portal/desktop";
    private const string Interface = "org.freedesktop.portal.GlobalShortcuts";
    private const string ShortcutId = "show-hide";
    private readonly DBusConnection _connection;
    private readonly CancellationToken _stopping;
    private string? _binding;

    internal GlobalShortcutPortal(string address, Action toggle, CancellationToken stopping)
    {
        _connection = new DBusConnection(address);
        _stopping = stopping;
        _ = RegisterAsync(toggle);
    }

    internal string? Binding => Volatile.Read(ref _binding);

    private async Task RegisterAsync(Action toggle)
    {
        try
        {
            await _connection.ConnectAsync().ConfigureAwait(false);
            await RegisterApplicationAsync().ConfigureAwait(false);
            var path = await CreateShortcutSessionAsync().ConfigureAwait(false);
            if (path is null) return;

            using var subscription = await WatchActivationAsync(path, toggle).ConfigureAwait(false);
            var bound = await RequestAsync("BindShortcuts", path).ConfigureAwait(false);
            if (bound is null) return;
            Volatile.Write(ref _binding, ShortcutDescription(bound));
            await Task.Delay(Timeout.Infinite, _stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsPortalError(ex))
        {
            TracePortalError(ex);
        }
        finally
        {
            Volatile.Write(ref _binding, null);
            _connection.Dispose();
        }
    }

    private async Task RegisterApplicationAsync()
    {
        try { await _connection.CallMethodAsync(WriteRegistration()).ConfigureAwait(false); }
        catch (DBusErrorReplyException ex) when (IsOptionalRegistryError(ex)) { }
    }

    private static bool IsOptionalRegistryError(DBusErrorReplyException error) =>
        error.ErrorName is "org.freedesktop.DBus.Error.UnknownMethod" or "org.freedesktop.DBus.Error.UnknownInterface";

    private async Task<string?> CreateShortcutSessionAsync()
    {
        var response = await RequestAsync("CreateSession", null).ConfigureAwait(false);
        return SessionPath(response);
    }

    private static string? SessionPath(Dictionary<string, VariantValue>? session)
    {
        if (session is null || !session.TryGetValue("session_handle", out var handle)) return null;
        // The portal can return the handle as a string for compatibility.
        return handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
    }

    private async Task<IDisposable> WatchActivationAsync(string path, Action toggle) =>
        await _connection.AddMatchAsync(
            new MatchRule { Type = MessageType.Signal, Sender = Service, Path = Desktop, Interface = Interface, Member = "Activated" },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return (reader.ReadObjectPathAsString(), reader.ReadString());
            },
            notification =>
            {
                if (notification.HasValue && notification.Value == (path, ShortcutId))
                    Dispatcher.UIThread.Post(() => { if (!_stopping.IsCancellationRequested) toggle(); });
            }, emitOnCapturedContext: false).ConfigureAwait(false);

    private static string ShortcutDescription(Dictionary<string, VariantValue> bound)
    {
        const string fallback = "Desktop portal shortcut";
        if (!bound.TryGetValue("shortcuts", out var shortcuts) || shortcuts.Count == 0) return fallback;

        var properties = shortcuts.GetItem(0).GetItem(1).GetDictionary<string, VariantValue>();
        return properties.TryGetValue("trigger_description", out var trigger) ? trigger.GetString() : fallback;
    }

    private static bool IsPortalError(Exception error) =>
        IsConnectionError(error) || IsLocalPortalError(error);

    private static bool IsConnectionError(Exception error) =>
        error is DBusConnectionException or DBusErrorReplyException or DBusMessageException or IOException;

    private static bool IsLocalPortalError(Exception error) =>
        error is OperationCanceledException or ObjectDisposedException or InvalidOperationException;

    private void TracePortalError(Exception error)
    {
        if (!_stopping.IsCancellationRequested)
            System.Diagnostics.Trace.WriteLine($"Global Shortcuts portal unavailable: {error.Message}");
    }

    private async Task<Dictionary<string, VariantValue>?> RequestAsync(string method, string? session)
    {
        var token = $"lnxmon_{Guid.NewGuid():N}";
        var sender = _connection.UniqueName![1..].Replace('.', '_');
        var request = $"/org/freedesktop/portal/desktop/request/{sender}/{token}";
        var completion = new TaskCompletionSource<Dictionary<string, VariantValue>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = await _connection.AddMatchAsync(
            new MatchRule
            {
                Type = MessageType.Signal, Sender = Service, Path = request,
                Interface = "org.freedesktop.portal.Request", Member = "Response"
            },
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                return reader.ReadUInt32() == 0 ? reader.ReadDictionaryOfStringToVariantValue() : null;
            },
            notification =>
            {
                if (notification.HasValue) completion.TrySetResult(notification.Value);
                else if (notification.Exception is { } error) completion.TrySetException(error);
            }, emitOnCapturedContext: false).ConfigureAwait(false);

        await _connection.CallMethodAsync(WriteRequest(method, session, token)).ConfigureAwait(false);
        return await completion.Task.WaitAsync(_stopping).ConfigureAwait(false);
    }

    private MessageBuffer WriteRegistration()
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Desktop, @interface: "org.freedesktop.host.portal.Registry",
            member: "Register", signature: "sa{sv}");
        writer.WriteString("io.github.galenblakeman.LnxMon");
        writer.WriteDictionary(Array.Empty<KeyValuePair<string, VariantValue>>());
        return writer.CreateMessage();
    }

    private MessageBuffer WriteRequest(string method, string? session, string token)
    {
        using var writer = _connection.GetMessageWriter();
        writer.WriteMethodCallHeader(destination: Service, path: Desktop, @interface: Interface, member: method,
            signature: session is null ? "a{sv}" : "oa(sa{sv})sa{sv}");
        if (session is not null)
        {
            writer.WriteObjectPath(session);
            var array = writer.WriteArrayStart(DBusType.Struct);
            writer.WriteStructureStart();
            writer.WriteString(ShortcutId);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["description"] = "Show or hide LnxMon",
                ["preferred_trigger"] = "CTRL+SHIFT+m"
            });
            writer.WriteArrayEnd(array);
            writer.WriteString("");
        }
        var options = new Dictionary<string, VariantValue> { ["handle_token"] = token };
        if (session is null) options["session_handle_token"] = token;
        writer.WriteDictionary(options);
        return writer.CreateMessage();
    }

    public void Dispose() => _connection.Dispose();
}
