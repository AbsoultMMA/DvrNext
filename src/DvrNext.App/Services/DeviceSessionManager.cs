using DvrNext.Core;

namespace DvrNext.App.Services;

public enum DeviceConnectionState { Offline, Connecting, Online, Reconnecting, Error }

/// <param name="Detail">Motivo técnico da falha, para a barra do T.I. e os registros.</param>
public sealed record DeviceStateChange(long Id, DeviceConnectionState State, string Message, string Detail = "");

/// <summary>
/// Mantém uma sessão de canal por dispositivo (login + keep-alive) e publica mudanças de estado.
/// Modelo semelhante ao device_loop do SIMNeo: reconecta com backoff após queda de um dispositivo que já estava online.
/// </summary>
public sealed class DeviceSessionManager : IAsyncDisposable
{
    private sealed class Entry
    {
        public required Device Device { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public Task? Loop { get; set; }
        public DeviceConnectionState State { get; set; }
        public string Message { get; set; } = "";
        public string Detail { get; set; } = "";
        public bool AuthenticationBlocked { get; set; }
        public bool CtsDisposed { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, Entry> _entries = [];
    private readonly Func<long, string?> _passwordProvider;

    public event Action<DeviceStateChange>? StateChanged;
    public event Action<long, IReadOnlyList<Channel>>? ChannelsDiscovered;

    public DeviceSessionManager(Func<long, string?> passwordProvider) => _passwordProvider = passwordProvider;

    /// <summary>Motivo técnico da última falha, e se foi recusa de usuário ou senha: nesse caso ninguém tenta de novo sozinho, para o DVR não bloquear a conta.</summary>
    public (string Detail, bool Refused) GetFailure(long id)
    {
        lock (_gate) return _entries.TryGetValue(id, out var entry) ? (entry.Detail, entry.AuthenticationBlocked) : ("", false);
    }

    public (DeviceConnectionState State, string Message) GetState(long id)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry)) return (entry.State, entry.Message);
            return (DeviceConnectionState.Offline, "Desconectado");
        }
    }

    /// <summary>Idempotente: ignora se a sessão já está conectando, online ou reconectando. Depois de uma recusa de autenticação, só uma ação do usuário (userInitiated) volta a tentar.</summary>
    public void Connect(Device device, bool userInitiated = false)
    {
        DeviceStateChange change;
        Entry entry;
        Entry? previous = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(device.Id, out var existing))
            {
                if (existing.State is DeviceConnectionState.Connecting or DeviceConnectionState.Online or DeviceConnectionState.Reconnecting) return;
                if (existing.AuthenticationBlocked && !userInitiated) return;
                previous = existing;
                CancelCts(existing);
            }
            entry = new Entry { Device = device, Cts = new CancellationTokenSource(), State = DeviceConnectionState.Connecting, Message = "Conectando ao equipamento…" };
            _entries[device.Id] = entry;
            change = new DeviceStateChange(device.Id, entry.State, entry.Message);
        }
        // Se o loop antigo ainda estiver terminando, o finally dele descarta o CTS.
        if (previous is { Loop: null or { IsCompleted: true } }) DisposeCts(previous);
        StateChanged?.Invoke(change);
        entry.Loop = Task.Run(() => RunAsync(entry));
    }

    public async Task DisconnectAsync(long id)
    {
        Entry? entry;
        lock (_gate)
        {
            _entries.Remove(id, out entry);
            if (entry is not null) CancelCts(entry);
        }
        StateChanged?.Invoke(new DeviceStateChange(id, DeviceConnectionState.Offline, "Equipamento desconectado."));
        if (entry?.Loop is { } loop)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        if (entry is not null && entry.Loop is (null or { IsCompleted: true })) DisposeCts(entry);
    }

    private void CancelCts(Entry entry)
    {
        lock (_gate)
        {
            if (entry.CtsDisposed) return;
            try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void DisposeCts(Entry entry)
    {
        lock (_gate)
        {
            if (entry.CtsDisposed) return;
            entry.CtsDisposed = true;
        }
        try { entry.Cts.Dispose(); } catch { }
    }

    private void Publish(Entry entry, DeviceConnectionState state, string message, string detail = "")
    {
        bool current;
        lock (_gate)
        {
            current = _entries.TryGetValue(entry.Device.Id, out var existing) && ReferenceEquals(existing, entry);
            if (current) { entry.State = state; entry.Message = message; entry.Detail = detail; }
        }
        if (current) StateChanged?.Invoke(new DeviceStateChange(entry.Device.Id, state, message, detail));
    }

    private void RemoveEntry(Entry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(entry.Device.Id, out var existing) && ReferenceEquals(existing, entry)) _entries.Remove(entry.Device.Id);
        }
    }

    private async Task RunAsync(Entry entry)
    {
        var ct = entry.Cts.Token;
        var device = entry.Device;
        var everOnline = false;
        uint failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ProtocolSession? session = null;
                try
                {
                    var password = _passwordProvider(device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
                    session = await ProtocolSession.OpenAsync(device.Config, password, ct).ConfigureAwait(false);
                    var channels = await session.ChannelsAsync(ct).ConfigureAwait(false);
                    await session.KeepAliveAsync(ct).ConfigureAwait(false);
                    everOnline = true;
                    failures = 0;
                    ChannelsDiscovered?.Invoke(device.Id, channels);
                    Publish(entry, DeviceConnectionState.Online, device.Config.IsServer ? "Conectado ao servidor DvrNext." : "Conectado por IP / domínio.");
                    var interval = session.KeepAliveInterval / 2;
                    if (interval < TimeSpan.FromSeconds(1)) interval = TimeSpan.FromSeconds(1);
                    while (true)
                    {
                        await Task.Delay(interval, ct).ConfigureAwait(false);
                        await session.KeepAliveAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    var message = FriendlyError.Text(ex);
                    var detail = FriendlyError.Technical(ex);
                    if (ex is ProtocolException { Kind: ProtocolErrorKind.Authentication })
                    {
                        // Credenciais erradas não podem virar uma tempestade de logins: mantém o erro terminal
                        // (sem remover a entrada) até o usuário clicar no dispositivo, verificar canais ou salvar.
                        entry.AuthenticationBlocked = true;
                        Publish(entry, DeviceConnectionState.Error, message, detail);
                        return;
                    }
                    if (!everOnline)
                    {
                        Publish(entry, DeviceConnectionState.Error, message, detail);
                        RemoveEntry(entry);
                        return;
                    }
                    failures++;
                    Publish(entry, DeviceConnectionState.Reconnecting, $"Reconectando… {message}", detail);
                    try { await Task.Delay(Mosaic.RetryDelay(failures), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                finally
                {
                    if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is ProtocolException { Kind: ProtocolErrorKind.Authentication })
            {
                entry.AuthenticationBlocked = true;
                Publish(entry, DeviceConnectionState.Error, FriendlyError.Text(ex), FriendlyError.Technical(ex));
                return;
            }
            Publish(entry, DeviceConnectionState.Error, FriendlyError.Text(ex), FriendlyError.Technical(ex));
            RemoveEntry(entry);
        }
        finally
        {
            DisposeCts(entry);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate)
        {
            entries = [.. _entries.Values];
            _entries.Clear();
        }
        foreach (var entry in entries) CancelCts(entry);
        try { await Task.WhenAll(entries.Where(e => e.Loop is not null).Select(e => e.Loop!)).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        foreach (var entry in entries) if (entry.Loop is (null or { IsCompleted: true })) DisposeCts(entry);
    }
}
