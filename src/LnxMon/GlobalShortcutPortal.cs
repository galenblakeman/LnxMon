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
            try { await _connection.CallMethodAsync(WriteRegistration()).ConfigureAwait(false); }
            catch (DBusErrorReplyException ex) when (ex.ErrorName is "org.freedesktop.DBus.Error.UnknownMethod" or
                                                     "org.freedesktop.DBus.Error.UnknownInterface") { }
            var session = await RequestAsync("CreateSession", null).ConfigureAwait(false);
            if (session is null || !session.TryGetValue("session_handle", out var handle)) return;
            // The portal returns this handle as a string for compatibility.
            var path = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
            using var subscription = await _connection.AddMatchAsync(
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
            var bound = await RequestAsync("BindShortcuts", path).ConfigureAwait(false);
            if (bound is null) return;
            var description = "Desktop portal shortcut";
            if (bound.TryGetValue("shortcuts", out var shortcuts) && shortcuts.Count > 0)
            {
                var properties = shortcuts.GetItem(0).GetItem(1);
                if (properties.GetDictionary<string, VariantValue>().TryGetValue("trigger_description", out var trigger))
                    description = trigger.GetString();
            }
            Volatile.Write(ref _binding, description);
            await Task.Delay(Timeout.Infinite, _stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusConnectionException or DBusErrorReplyException or DBusMessageException or IOException or
                                   OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            if (!_stopping.IsCancellationRequested)
                System.Diagnostics.Trace.WriteLine($"Global Shortcuts portal unavailable: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _binding, null);
            _connection.Dispose();
        }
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
