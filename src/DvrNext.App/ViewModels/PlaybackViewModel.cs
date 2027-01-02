using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;
using DvrNext.Media.Recording;

namespace DvrNext.App.ViewModels;

public sealed partial class ChannelOption : ObservableObject
{
    private readonly Action<ChannelOption, bool> _changed;
    public ChannelOption(ushort number, string name, Action<ChannelOption, bool> changed)
    {
        Number = number; Name = name; _changed = changed;
    }
    public ushort Number { get; }
    public string Name { get; }
    [ObservableProperty] private bool _isChecked;
    partial void OnIsCheckedChanged(bool value) => _changed(this, value);
}

/// <summary>Controlador da página Reprodução: busca, linha do tempo, velocidades, pausa, seek e exportação.</summary>
public sealed partial class PlaybackViewModel : ObservableObject, IAsyncDisposable
{
    private sealed record SearchData(Device Device, ushort Channel, Stamp Start, Stamp End, ArchiveOrigin Origin)
    {
        /// <summary>Arquivos encontrados, quando a gravação não está no DVR.</summary>
        public IReadOnlyList<ArchivePiece> Pieces { get; init; } = [];
        /// <summary>Horários com movimento que o servidor marcou.</summary>
        public IReadOnlyList<(DateTime Start, DateTime End)> Movement { get; init; } = [];
    }
    private readonly Func<long, string?> _passwordProvider;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly Func<string, string?, Task<string?>> _pickSave;
    private readonly Func<bool> _gpuEnabled;
    private readonly int _rtspPort;
    private readonly Func<(string Folder, TimeSpan Segment)> _computerArchive;
    private readonly DecoderCache? _decoderCache;

    private List<Device> _devices = [];
    private bool _updatingChannels;
    private bool _updatingSelection;
    private SearchData? _search;
    private List<Recording> _records = [];
    private CancellationTokenSource? _searchCts, _playCts, _exportCts;
    private long? _searchingDeviceId;
    private long _searchToken, _playToken, _exportToken;
    private int _startSecond;
    private List<RecordingFile> _localFiles = [];
    /// <summary>Trechos gravados dentro do período pesquisado, em segundos do dia.</summary>
    private List<(int Start, int End)> _intervals = [];
    private int _second;
    /// <summary>Destino dos cliques em voltar e avançar, enquanto a nova posição não abre.</summary>
    private int? _skipTo;
    private long _skipToken;
    private RtspVideoPlayer? _player;
    private VideoFrameBuffer? _frames;
    private readonly FrameBitmap _picture = new();
    private string _startNotice = "";

    public ObservableCollection<string> DeviceNames { get; } = [];
    public ObservableCollection<ChannelOption> Channels { get; } = [];
    public IReadOnlyList<string> SpeedOptions { get; } = ["1×", "2×", "4×", "8×", "16×"];
    public CalendarViewModel Calendar { get; }
    public ExportViewModel Export { get; }

    public IReadOnlyList<string> SourceOptions { get; } = ["No DVR", "Neste computador"];
    /// <summary>0 = gravação do DVR; 1 = arquivos que este computador gravou.</summary>
    [ObservableProperty] private int _sourceIndex;
    /// <summary>Um servidor DvrNext só tem as gravações dele: não há o que escolher.</summary>
    [ObservableProperty] private bool _canChooseSource = true;
    [ObservableProperty] private int _selectedDeviceIndex = -1;
    [ObservableProperty] private string _date = "";
    [ObservableProperty] private string _dateLabel = "";
    [ObservableProperty] private string _searchFrom = "00:00:00";
    [ObservableProperty] private string _searchTo = "23:59:59";
    [ObservableProperty] private string _message = "Selecione um DVR para pesquisar gravações.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isBuffering;
    [ObservableProperty] private bool _isOldFrame;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private int _speedIndex;
    [ObservableProperty] private double _cursor;
    [ObservableProperty] private string _clock = "00:00:00";
    [ObservableProperty] private int _rangeStart;
    [ObservableProperty] private int _rangeEnd = 86400;
    [ObservableProperty] private IReadOnlyList<string> _names = [];
    [ObservableProperty] private IReadOnlyList<TimelineSegment> _segments = [];
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _tileTitle = "";
    [ObservableProperty] private string _tileStatus = "";
    /// <summary>A placa desenha NV12 com as cores certas; vale a partir do próximo vídeo.</summary>
    public bool CompactFrames { get; set; }
    [ObservableProperty] private IImage? _bitmap;

    public PlaybackViewModel(Func<long, string?> passwordProvider, string ffmpegPath, string ffprobePath, Func<string, string?, Task<string?>> pickSave, Func<bool> gpuEnabled, Func<(string Folder, TimeSpan Segment)> computerArchive, int rtspPort = 554, DecoderCache? decoderCache = null)
    {
        _passwordProvider = passwordProvider; _ffmpegPath = ffmpegPath; _ffprobePath = ffprobePath; _pickSave = pickSave; _gpuEnabled = gpuEnabled;
        _rtspPort = rtspPort; _computerArchive = computerArchive; _decoderCache = decoderCache;
        var today = DateOnly.FromDateTime(DateTime.Today);
        Date = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateLabel = today.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        Calendar = new CalendarViewModel(ChooseDate);
        Export = new ExportViewModel(this);
    }

    public string SearchButtonText => IsBusy ? "Buscando / abrindo…" : "Buscar gravações";
    public string PlayPauseLabel => IsRunning && !IsPaused ? "Pausar" : "Reproduzir";
    public string BufferingLabel => IsBuffering ? "Carregando vídeo…" : Message;
    public bool CanPlayPause => IsReady && !IsBusy;
    public bool CanSkip => IsReady;
    public bool CanStop => IsRunning || IsBusy;
    public bool CanExport => IsReady && !Export.IsBusy;
    /// <summary>Há gravações deste computador no período pesquisado para proteger da limpeza.</summary>
    [ObservableProperty][NotifyPropertyChangedFor(nameof(LocalProtectionLabel))] private bool _canProtectLocal;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(LocalProtectionLabel))] private bool _isLocalProtected;
    public string LocalProtectionLabel => IsLocalProtected ? "Desproteger" : "Proteger";
    /// <summary>Durante um pulo a imagem anterior continua na tela com o relógio já no horário novo: a foto espera o vídeo chegar.</summary>
    public bool CanSavePhoto => Bitmap is not null && _search is not null && !IsOldFrame;
    public string TileText => TileTitle.Length == 0 ? "Escolha a câmera e o dia ao lado\ne clique em Buscar gravações" : IsPlaying ? "" : TileStatus;

    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(BufferingLabel));
    partial void OnIsBusyChanged(bool value) { OnPropertyChanged(nameof(SearchButtonText)); OnPropertyChanged(nameof(CanPlayPause)); OnPropertyChanged(nameof(CanStop)); }
    partial void OnIsReadyChanged(bool value) { OnPropertyChanged(nameof(CanSkip)); OnPropertyChanged(nameof(CanPlayPause)); OnPropertyChanged(nameof(CanExport)); }
    partial void OnIsRunningChanged(bool value) { OnPropertyChanged(nameof(PlayPauseLabel)); OnPropertyChanged(nameof(CanStop)); }
    partial void OnIsPausedChanged(bool value) { OnPropertyChanged(nameof(PlayPauseLabel)); OnPropertyChanged(nameof(BufferingLabel)); }
    partial void OnIsBufferingChanged(bool value) => OnPropertyChanged(nameof(BufferingLabel));
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(TileText));
    partial void OnIsOldFrameChanged(bool value) => OnPropertyChanged(nameof(CanSavePhoto));
    partial void OnBitmapChanged(IImage? value) => OnPropertyChanged(nameof(CanSavePhoto));
    partial void OnTileTitleChanged(string value) => OnPropertyChanged(nameof(TileText));
    partial void OnTileStatusChanged(string value) => OnPropertyChanged(nameof(TileText));

    partial void OnSelectedDeviceIndexChanged(int value)
    {
        if (_updatingSelection) return;
        if (value >= 0 && value < _devices.Count) SelectDevice(value);
    }

    partial void OnSpeedIndexChanged(int value)
    {
        if (IsRunning || (IsBusy && IsReady))
        {
            var paused = IsPaused;
            SeekInternal(Cursor, paused);
        }
    }

    public void UpdateDevices(IReadOnlyList<Device> devices)
    {
        var previousId = SelectedDeviceIndex >= 0 && SelectedDeviceIndex < _devices.Count ? _devices[SelectedDeviceIndex].Id : (long?)null;
        var oldIndex = SelectedDeviceIndex;
        _devices = devices.ToList();
        _updatingSelection = true;
        try
        {
            DeviceNames.Clear();
            foreach (var device in _devices) DeviceNames.Add(device.Config.Name);
            var index = previousId is { } id ? _devices.FindIndex(d => d.Id == id) : -1;
            if (index < 0 && _devices.Count > 0) index = 0;
            SelectedDeviceIndex = index;
            _updatingSelection = false;
            if (index >= 0 && (index != oldIndex || Channels.Count == 0)) SelectDevice(index);
        }
        finally { _updatingSelection = false; }
    }

    private void SelectDevice(int index)
    {
        if (index < 0 || index >= _devices.Count) { Channels.Clear(); return; }
        CanChooseSource = !_devices[index].Config.IsServer;
        _updatingChannels = true;
        try
        {
            Channels.Clear();
            foreach (var channel in _devices[index].Config.Channels)
                Channels.Add(new ChannelOption(channel.Number, channel.Name, OnChannelOptionChanged));
        }
        finally { _updatingChannels = false; }
        Message = "Selecione uma câmera e o período da busca.";
    }

    private void OnChannelOptionChanged(ChannelOption option, bool isChecked)
    {
        if (_updatingChannels || !isChecked) return;
        _updatingChannels = true;
        try
        {
            foreach (var other in Channels) if (!ReferenceEquals(other, option)) other.IsChecked = false;
        }
        finally { _updatingChannels = false; }
    }

    private void ChooseDate(DateOnly date)
    {
        if (date.Year is < 2000 or > 2099) { Message = "Selecione uma data válida entre 2000 e 2099."; return; }
        Date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateLabel = date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private void OpenCalendar()
    {
        if (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) date = DateOnly.FromDateTime(DateTime.Today);
        Calendar.Open(date);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (IsBusy) return;
        await SearchInternalAsync(null);
    }

    /// <summary>Prepara a Reprodução para a câmera e busca o dia inteiro, começando 5 min antes de localNow.</summary>
    public async Task OpenRecordingAsync(Device device, ushort channel, DateTime? localNow = null)
    {
        var now = localNow ?? DateTime.Now;
        var index = _devices.FindIndex(d => d.Id == device.Id);
        if (index < 0) { Message = "Equipamento não encontrado no cadastro."; return; }
        SelectedDeviceIndex = index;
        var option = Channels.FirstOrDefault(c => c.Number == channel);
        if (option is null) { Message = "Câmera não encontrada no cadastro."; return; }
        foreach (var item in Channels) item.IsChecked = ReferenceEquals(item, option);
        // Deste programa só dá para ler o DVR Intelbras/Dahua por endereço; nos outros, resta o que este computador gravou.
        if (!device.Config.IsServer) SourceIndex = device.Config is { Manufacturer: Manufacturer.Dahua, Connection: ConnectionMode.Address } ? 0 : 1;
        Date = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateLabel = now.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        SearchFrom = "00:00:00";
        SearchTo = "23:59:59";
        Calendar.Close();
        var preferred = Math.Max(0, (int)now.TimeOfDay.TotalSeconds - 300);
        await SearchInternalAsync(preferred);
    }

    private async Task SearchInternalAsync(int? initialSecond)
    {
        SearchData search;
        try
        {
            if (SelectedDeviceIndex < 0 || SelectedDeviceIndex >= _devices.Count) { Message = "Cadastre e selecione um DVR."; return; }
            var device = _devices[SelectedDeviceIndex];
            var selected = Channels.Where(c => c.IsChecked).ToList();
            if (selected.Count != 1) { Message = "Selecione uma câmera para buscar gravações."; return; }
            var (start, end) = RecordingPeriod.Parse($"{Date.Trim()} {SearchFrom.Trim()}", $"{Date.Trim()} {SearchTo.Trim()}");
            var origin = device.Config.IsServer ? ArchiveOrigin.Server : SourceIndex == 1 ? ArchiveOrigin.Computer : ArchiveOrigin.Dvr;
            search = new SearchData(device, selected[0].Number, start, end, origin);
        }
        catch (RecordingFormatException ex) { Message = ex.Message; return; }

        if (_searchCts is { } previousSearch) { previousSearch.Cancel(); previousSearch.Dispose(); _searchCts = null; }
        var token = ++_searchToken;
        ResetPlaybackView();
        _searchingDeviceId = search.Device.Id;
        IsBusy = true; Message = search.Origin switch { ArchiveOrigin.Computer => "Buscando gravações neste computador…", ArchiveOrigin.Server => "Buscando gravações no servidor…", _ => "Buscando gravações no DVR…" };
        var cts = new CancellationTokenSource(); _searchCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                var (found, records) = await FindAsync(search, cts.Token).ConfigureAwait(false);
                await UiDispatch.InvokeAsync(() => { if (token == _searchToken) { _searchingDeviceId = null; HandleFound(found, records, initialSecond); } });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn("Falha ao buscar gravações.", ex);
                var message = ex is ProtocolException or InvalidOperationException ? FriendlyError.Text(ex) : $"Não foi possível buscar gravações: {ex.Message}";
                await UiDispatch.InvokeAsync(() =>
                {
                    if (token != _searchToken) return;
                    _searchingDeviceId = null;
                    IsBusy = false; IsRunning = false; IsBuffering = false;
                    Message = message;
                });
            }
        });
    }

    private async Task<(SearchData Search, List<Recording> Records)> FindAsync(SearchData search, CancellationToken ct)
    {
        string Password() => _passwordProvider(search.Device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
        if (search.Origin == ArchiveOrigin.Dvr)
            return (search, await ArchiveGateway.SearchAsync(search.Device, Password(), search.Channel, search.Start, search.End, 0, ct).ConfigureAwait(false));
        DateTime from = RecordedArchive.Time(search.Start), to = RecordedArchive.Time(search.End);
        List<ArchivePiece> pieces;
        if (search.Origin == ArchiveOrigin.Server)
        {
            var server = ServerClient.For(search.Device.Config, Password());
            pieces = [.. (await server.RecordingsAsync(search.Channel, search.Start.Date, ct).ConfigureAwait(false))
                .Where(f => f.End > from && f.Start < to).Select(f => new ArchivePiece(f.Start, f.End))];
            if (pieces.Count > 0) search = search with { Movement = await server.MovementAsync(search.Channel, search.Start.Date, ct).ConfigureAwait(false) };
        }
        else
        {
            var (folder, segment) = _computerArchive();
            try { pieces = [.. RecordingLibrary.SpansBetween(folder, search.Device.Id, search.Channel, from, to, segment).Select(s => new ArchivePiece(s.File.Start, s.End, s.File))]; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new InvalidOperationException("Não foi possível ler a pasta das gravações deste computador. Confira se o disco está conectado.", ex); }
        }
        search = search with { Pieces = [.. pieces.OrderBy(p => p.Start)] };
        return (search, RecordedArchive.Timeline(search.Channel, search.Pieces, search.Start, search.End));
    }

    private void ResetPlaybackView()
    {
        StopPlaybackInternal();
        if (_searchCts is { } cts) { cts.Cancel(); cts.Dispose(); _searchCts = null; }
        _searchingDeviceId = null;
        _search = null; _records = []; _intervals = [];
        IsReady = false; IsPlaying = false; Bitmap = null; _picture.Reset();
        _localFiles = []; UpdateLocalProtection();
        Cursor = 0; Segments = []; Names = []; TileTitle = ""; TileStatus = ""; Clock = "00:00:00";
        _startNotice = "";
        _startSecond = _second = 0;
    }

    /// <summary>Descarta busca, reprodução e exportação que dependam de um dispositivo alterado ou excluído.</summary>
    public void StopForDevice(long deviceId)
    {
        var affected = _search?.Device.Id == deviceId || _searchingDeviceId == deviceId;
        if (!affected) return;
        _searchToken++;
        if (_searchCts is { } cts) { cts.Cancel(); cts.Dispose(); _searchCts = null; }
        if (Export.IsBusy) CancelExport();
        Export.IsOpen = false;
        ResetPlaybackView();
        Message = "Equipamento alterado ou excluído. Busque gravações de novo.";
    }

    private static bool IsKept(RecordingFile file) => File.Exists(Path.ChangeExtension(file.Path, ".keep"));

    private void UpdateLocalProtection()
    {
        var eligible = _search?.Origin == ArchiveOrigin.Computer && _localFiles.Count > 0;
        CanProtectLocal = eligible;
        IsLocalProtected = eligible && _localFiles.All(IsKept);
    }

    /// <summary>Protege ou libera da limpeza automática os arquivos gravados neste computador no período pesquisado.</summary>
    [RelayCommand]
    private void ToggleLocalProtection()
    {
        if (!CanProtectLocal || _search is null) return;
        var protect = !IsLocalProtected;
        try
        {
            foreach (var file in _localFiles) RecordingLibrary.SetProtected(file, protect);
            UpdateLocalProtection();
            Message = protect
                ? $"Proteção ativada para {_localFiles.Count} arquivo(s) deste período. A limpeza automática não vai apagá-los."
                : $"Proteção removida de {_localFiles.Count} arquivo(s) deste período.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Não foi possível alterar a proteção das gravações locais.", ex);
            UpdateLocalProtection();
            Message = $"Não foi possível alterar a proteção das gravações: {ex.Message}";
        }
    }

    private void HandleFound(SearchData search, List<Recording> records, int? initialSecond = null)
    {
        _search = search; _records = records;
        var startSecond = search.Start.Second(); var endSecond = search.End.Second(); var span = Math.Max(1, endSecond - startSecond);
        var clipped = records
            .Select(record =>
            {
                var start = record.Start < search.Start ? search.Start : record.Start;
                var end = record.End > search.End ? search.End : record.End;
                return (Record: record, Start: start, End: end);
            })
            .Where(interval => interval.Start < interval.End)
            .ToList();
        var segments = new List<TimelineSegment>();
        foreach (var interval in clipped)
        {
            var relStart = (interval.Start.Second() - startSecond) / (double)span;
            var relEnd = (interval.End.Second() - startSecond) / (double)span;
            var kind = interval.Record.Kind.Contains("Motion", StringComparison.Ordinal) ? 2 : interval.Record.Kind.Contains("Alarm", StringComparison.Ordinal) ? 1 : 0;
            segments.Add(new TimelineSegment(relStart, relEnd, kind, 0));
        }
        // Só onde há vídeo: a marca pode ser de um momento em que a câmera não estava gravando.
        var origin = RecordedArchive.Time(search.Start);
        foreach (var (from, to) in search.Movement)
            foreach (var interval in clipped)
            {
                DateTime left = RecordedArchive.Time(interval.Start), right = RecordedArchive.Time(interval.End);
                if (from > left) left = from;
                if (to < right) right = to;
                if (left < right) segments.Add(new TimelineSegment((left - origin).TotalSeconds / span, (right - origin).TotalSeconds / span, 2, 0));
            }
        Segments = segments;
        Names = [FindChannelName(search.Device, search.Channel)];
        _intervals = [.. clipped.Select(interval => (interval.Start.Second(), interval.End.Second()))];
        RangeStart = startSecond; RangeEnd = endSecond;
        IsBusy = false; IsReady = clipped.Count > 0;
        _localFiles = search.Origin == ArchiveOrigin.Computer && clipped.Count > 0
            ? [.. search.Pieces.Where(p => p.File is not null).Select(p => p.File!).GroupBy(f => f.Path).Select(g => g.First())]
            : [];
        UpdateLocalProtection();
        if (clipped.Count == 0)
        {
            Message = search.Origin == ArchiveOrigin.Computer ? "Este computador não gravou esta câmera neste período. Para gravar aqui, use a página Gravar." : "Nenhuma gravação neste período.";
            return;
        }
        if (initialSecond is not { } preferred)
        {
            Message = $"{clipped.Count} intervalos encontrados. Abrindo gravação…";
            SeekInternal(0, false);
            return;
        }
        var target = Math.Clamp(preferred, startSecond, endSecond);
        var notice = "";
        int seekSecond;
        if (clipped.Any(interval => interval.Start.Second() <= target && interval.End.Second() > target)) seekSecond = target;
        else
        {
            var next = clipped.Where(interval => interval.Start.Second() > target).OrderBy(interval => interval.Start.Second()).FirstOrDefault();
            if (next.Record is not null)
            {
                seekSecond = next.Start.Second();
                notice = "Sem gravação nesse horário. Abrindo a próxima gravação do dia.";
            }
            else
            {
                var last = clipped.OrderBy(interval => interval.End.Second()).ThenBy(interval => interval.Start.Second()).Last();
                seekSecond = Math.Max(last.Start.Second(), last.End.Second() - 300);
                notice = "Sem gravação nesse horário. Abrindo o final da última gravação do dia.";
            }
        }
        seekSecond = Math.Clamp(seekSecond, startSecond, endSecond);
        SeekInternal((seekSecond - startSecond) / (double)span, false, seekSecond, notice);
    }

    private string FindChannelName(Device device, ushort channel)
    {
        var current = _devices.FirstOrDefault(d => d.Id == device.Id) ?? device;
        return current.Config.Channels.FirstOrDefault(c => c.Number == channel)?.Name ?? $"Canal {channel + 1}";
    }

    public void Seek(double fraction) => SeekInternal(fraction, false);
    public void SelectTimelineSlot(int slot) { /* Há apenas uma posição de reprodução, como no SIMNeo. */ }

    private void SeekInternal(double fraction, bool preservePaused, int? initialSecond = null, string notice = "", bool keepPicture = false)
    {
        if (_search is not { } search) return;
        var startSecond = search.Start.Second(); var endSecond = search.End.Second(); var span = Math.Max(1, endSecond - startSecond);
        var second = initialSecond ?? startSecond + (int)(span * Math.Clamp(fraction, 0, 0.99999));
        var target = search.Start.AtSecond(second);
        if (!_records.Any(r => r.Start <= target && r.End > target))
        {
            var next = _records.Where(r => r.Start > target).Select(r => (int?)r.Start.Second()).Min();
            if (next is null) { Message = "Não há gravação a partir deste horário."; return; }
            second = next.Value;
        }
        StopPlaybackInternal();
        _startSecond = _second = second;
        _startNotice = notice;
        // Num pulo a imagem anterior fica na tela (marcada como antiga) até o quadro novo chegar; só então é descartada.
        if (keepPicture && Bitmap is not null) IsOldFrame = true;
        else { Bitmap = null; IsPlaying = false; _picture.Reset(); }
        IsPaused = preservePaused; TileStatus = "Abrindo gravação…";
        TileTitle = $"{search.Device.Config.Name} · {FindChannelName(search.Device, search.Channel)}";
        ShowPosition(search, second);
        Message = notice.Length > 0 ? notice : "Conectando à gravação…";
        IsBusy = true;
        var token = ++_playToken;
        var cts = new CancellationTokenSource(); _playCts = cts;
        var speed = 1 << Math.Clamp(SpeedIndex, 0, 4);
        var gpu = _gpuEnabled();
        _ = Task.Run(() => search.Origin == ArchiveOrigin.Dvr ? PlaybackLoopAsync(token, cts, search, second, speed, preservePaused, gpu)
            : FilesLoopAsync(token, cts, search, second, speed, preservePaused, gpu));
    }

    private async Task PlaybackLoopAsync(long token, CancellationTokenSource cts, SearchData search, int startSecond, int speed, bool startPaused, bool gpu)
    {
        var ct = cts.Token;
        RtspSpeedProxy? proxy = null;
        RtspVideoPlayer? player = null;
        try
        {
            var password = _passwordProvider(search.Device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
            var ip = await DeviceEndpoints.ResolveAsync(search.Device.Config, ct).ConfigureAwait(false);
            var upstream = new IPEndPoint(ip, _rtspPort);
            proxy = RtspSpeedProxy.Start(upstream, speed, search.Device.Config.Username, password);
            var start = search.Start.AtSecond(startSecond);
            var url = RtspUrls.Playback(proxy.LocalEndpoint, search.Channel, start, search.End);
            player = new RtspVideoPlayer(_ffmpegPath, url, gpu, playback: true, generation: token, nv12: CompactFrames, decoderCache: _decoderCache);
            if (startPaused) player.Pause();
            var created = player;
            var frames = created.Frames;
            await UiDispatch.InvokeAsync(() =>
            {
                if (token != _playToken) return;
                _player = created; _frames = frames;
                IsBusy = false; IsRunning = true; IsPaused = startPaused; IsBuffering = true;
                Message = _startNotice.Length > 0 ? $"{_startNotice} · Reprodução · {speed}×" : $"Reprodução · {speed}×";
            });
            if (token != _playToken) return;
            await created.RunAsync(ct).ConfigureAwait(false);
            await PlaybackEndedAsync(token, search.End).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await PlaybackFailedAsync(token, ex).ConfigureAwait(false); }
        finally
        {
            if (player is not null) await player.DisposeAsync().ConfigureAwait(false);
            if (proxy is not null) await proxy.DisposeAsync().ConfigureAwait(false);
            await UiDispatch.InvokeAsync(() =>
            {
                if (token != _playToken) return;
                _player = null; _frames = null;
                if (ReferenceEquals(_playCts, cts)) _playCts = null;
                cts.Dispose();
            });
        }
    }

    private Task PlaybackEndedAsync(long token, Stamp end) => UiDispatch.InvokeAsync(() =>
    {
        if (token != _playToken) return;
        IsRunning = false; IsBusy = false; IsPaused = false; IsBuffering = false;
        if (IsOldFrame) { Bitmap = null; IsPlaying = false; IsOldFrame = false; _frames = null; _picture.Reset(); }
        Message = "Fim do período de reprodução.";
        Cursor = 1.0;
        if (end.Second() > 0) Clock = end.Value[11..];
    });

    private Task PlaybackFailedAsync(long token, Exception ex)
    {
        AppLog.Warn("Falha ao reproduzir a gravação.", ex);
        var message = ex is ProtocolException ? FriendlyError.Text(ex) : ex is VideoPipelineException or MediaException or InvalidOperationException ? ex.Message : "Falha ao reproduzir a gravação.";
        return UiDispatch.InvokeAsync(() =>
        {
            if (token != _playToken) return;
            IsRunning = false; IsBusy = false; IsPaused = false; IsBuffering = false; IsPlaying = false; Bitmap = null; IsOldFrame = false; _player = null; _frames = null; _picture.Reset(); TileStatus = $"Não foi possível abrir a gravação: {message}";
            Message = $"Não foi possível abrir a gravação: {message}";
        });
    }

    /// <summary>Toca os arquivos em sequência, a partir do horário pedido. Um arquivo com defeito não interrompe os seguintes.</summary>
    private async Task FilesLoopAsync(long token, CancellationTokenSource cts, SearchData search, int startSecond, int speed, bool startPaused, bool gpu)
    {
        var ct = cts.Token;
        RtspVideoPlayer? player = null;
        try
        {
            DateTime day = RecordedArchive.Time(search.Start).Date, at = day.AddSeconds(startSecond), last = RecordedArchive.Time(search.End);
            Exception? failure = null; var shown = false;
            foreach (var piece in search.Pieces.Where(p => p.End > at && p.Start < last))
            {
                ct.ThrowIfCancellationRequested();
                var from = piece.Start > at ? piece.Start : at;
                var window = new FileWindow((from - piece.Start).TotalSeconds, piece.End > last ? (last - from).TotalSeconds : 0, speed);
                ServerFileRelay? relay = null;
                try
                {
                    if (piece.File is null) relay = new ServerFileRelay(search.Device.Config, _passwordProvider(search.Device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro."), search.Channel, piece.Start);
                    var current = player = new RtspVideoPlayer(_ffmpegPath, relay?.Url ?? piece.File!.Path, gpu, playback: true, generation: token, rtspInput: false, nv12: CompactFrames, file: window, decoderCache: _decoderCache);
                    var first = !shown;
                    await UiDispatch.InvokeAsync(() =>
                    {
                        if (token != _playToken) return;
                        // Entre um arquivo e outro, a pausa escolhida e a última imagem continuam valendo.
                        var paused = first ? startPaused : IsPaused;
                        if (paused) current.Pause();
                        _player = current; _frames = current.Frames; _startSecond = (int)Math.Max(0, (from - day).TotalSeconds);
                        IsBusy = false; IsRunning = true; IsPaused = paused;
                        if (first) { IsBuffering = true; Message = _startNotice.Length > 0 ? $"{_startNotice} · Reprodução · {speed}×" : $"Reprodução · {speed}×"; }
                    });
                    try { await current.RunAsync(ct).ConfigureAwait(false); }
                    catch (VideoPipelineException ex)
                    {
                        // Senha, conta ou servidor fora do ar valem para todos os arquivos; só um arquivo apagado agora não.
                        if (relay?.Failure is { Code: not 404 } refused) throw refused;
                        failure = ex;
                        AppLog.Warn($"A gravação de {piece.Start:dd/MM/yyyy HH:mm:ss} não pôde ser reproduzida: {ex.Message}");
                    }
                    shown |= current.DecodedFrames > 0;
                }
                finally
                {
                    if (player is not null) await player.DisposeAsync().ConfigureAwait(false);
                    if (relay is not null) await relay.DisposeAsync().ConfigureAwait(false);
                }
            }
            if (!shown && failure is not null) throw failure;
            await PlaybackEndedAsync(token, search.End).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await PlaybackFailedAsync(token, ex).ConfigureAwait(false); }
        finally
        {
            await UiDispatch.InvokeAsync(() =>
            {
                if (token != _playToken) return;
                _player = null; _frames = null;
                if (ReferenceEquals(_playCts, cts)) _playCts = null;
                cts.Dispose();
            });
        }
    }

    private void StopPlaybackInternal()
    {
        _skipToken++; _skipTo = null; IsOldFrame = false;
        _playToken++;
        if (_playCts is { } cts) { cts.Cancel(); cts.Dispose(); _playCts = null; }
        _player = null; _frames = null;
        IsRunning = false; IsBusy = false; IsPaused = false; IsBuffering = false;
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (!IsRunning) { SeekInternal(Cursor, false); return; }
        if (_player is not { } player) return;
        var paused = !IsPaused;
        if (paused) player.Pause(); else player.Resume();
        IsPaused = paused;
    }

    /// <summary>Tempo de espera antes de reabrir: vários cliques seguidos viram uma conexão só com o DVR.</summary>
    internal static TimeSpan SkipDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    [RelayCommand] private void SkipBack() => Skip(-10);
    [RelayCommand] private void SkipForward() => Skip(10);

    private void Skip(int delta)
    {
        if (!IsReady || _search is not { } search) return;
        if (SkipTarget(_intervals, _skipTo ?? _second, delta) is not { } target) { Message = "Não há gravação depois deste horário."; return; }
        ShowPosition(search, target);
        _skipTo = target;
        IsOldFrame = Bitmap is not null;
        var token = ++_skipToken;
        _ = Task.Run(async () =>
        {
            await Task.Delay(SkipDelay).ConfigureAwait(false);
            UiDispatch.Post(() => { if (token == _skipToken) SeekInternal(0, IsPaused, target, keepPicture: true); });
        });
    }

    /// <summary>Onde cai o pulo. Num intervalo sem vídeo, vai para o trecho gravado mais próximo na direção pedida.</summary>
    internal static int? SkipTarget(IReadOnlyList<(int Start, int End)> intervals, int from, int delta)
    {
        if (intervals.Count == 0) return null;
        var target = from + delta;
        if (intervals.Any(i => i.Start <= target && i.End > target)) return target;
        if (delta > 0) return intervals.Where(i => i.Start > target).Select(i => (int?)i.Start).Min();
        var before = intervals.Where(i => i.End <= target).ToList();
        if (before.Count == 0) return intervals.Min(i => i.Start);
        var last = before.MaxBy(i => i.End);
        return Math.Max(last.Start, last.End + delta);
    }

    private void ShowPosition(SearchData search, int second)
    {
        var start = search.Start.Second();
        Cursor = Math.Clamp((second - start) / (double)Math.Max(1, search.End.Second() - start), 0, 1);
        Clock = search.Start.AtSecond(second).Value[11..];
    }

    [RelayCommand]
    private void Stop()
    {
        _searchToken++;
        if (_searchCts is { } cts) { cts.Cancel(); cts.Dispose(); _searchCts = null; }
        StopPlaybackInternal();
    }

    /// <summary>Chamado pelo timer da janela: copia o quadro mais recente e atualiza o cursor pelo progresso do FFmpeg. Devolve true quando há quadro novo.</summary>
    public bool PullFrame()
    {
        var drawn = false;
        var frames = _frames;
        if (frames is not null)
        {
            if (_picture.Pull(frames) is { } shown)
            {
                drawn = true;
                if (!ReferenceEquals(Bitmap, _picture.Bitmap)) Bitmap = _picture.Bitmap;
                if (_skipTo is null) IsOldFrame = false;
                if (!IsPlaying) IsPlaying = true;
                if (IsBuffering) IsBuffering = false;
                if (IsRunning && _skipTo is null && _search is { } search)
                {
                    var second = _startSecond + (int)(Math.Max(0, shown.PositionMs) / 1000);
                    second = Math.Clamp(second, search.Start.Second(), search.End.Second());
                    _second = second;
                    ShowPosition(search, second);
                }
            }
        }
        return drawn;
    }

    /// <summary>Horário exibido na reprodução: data e relógio da gravação, nunca a hora do computador.</summary>
    public bool TryGetPhotoTimestamp(out DateTime timestamp)
    {
        timestamp = default;
        return _search is { } search && DateTime.TryParseExact($"{search.Start.Value[..10]} {Clock.Trim()}", "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);
    }

    /// <summary>Copia o quadro atual na thread da interface e o associa ao dispositivo, câmera e horário exibidos.</summary>
    public CapturedPhoto? CapturePhoto()
    {
        if (_search is not { } search || Bitmap is null || IsOldFrame) return null;
        if (!TryGetPhotoTimestamp(out var takenAt)) return null;
        var frame = PhotoCapture.Copy(Bitmap);
        if (frame is null) return null;
        var device = _devices.FirstOrDefault(d => d.Id == search.Device.Id) ?? search.Device;
        return new CapturedPhoto(frame, device.Config.Name, ChannelNameForExport(search), takenAt);
    }

    private string ChannelNameForExport(SearchData search)
    {
        var current = _devices.FirstOrDefault(d => d.Id == search.Device.Id) ?? search.Device;
        return current.Config.Channels.FirstOrDefault(c => c.Number == search.Channel)?.Name ?? $"Canal {search.Channel + 1}";
    }

    [RelayCommand]
    private void PrepareExport()
    {
        if (_search is not { } search || !IsReady) return;
        var start = Math.Clamp(_startSecond, search.Start.Second(), Math.Max(search.Start.Second(), search.End.Second() - 1));
        var export = Export;
        export.SetFields(() =>
        {
            export.ChannelName = ChannelNameForExport(search);
            export.From = search.Start.AtSecond(start).Value[11..];
            export.To = search.Start.AtSecond(Math.Min(start + 300, search.End.Second())).Value[11..];
            export.QualityIndex = 0; export.IsBusy = false; export.Message = ""; export.IsOpen = true;
        });
        RefreshExportName(export, true);
        export.HasQuality = search.Origin == ArchiveOrigin.Dvr;
        export.Message = !export.HasQuality ? "O vídeo sai como foi gravado, sem áudio. Pode começar um ou dois segundos antes do horário." : "HD: principal. SD: extra gravado no DVR. O MP4 preserva a resolução original, sem áudio.";
    }

    public void RefreshExportName(ExportViewModel export, bool reset)
    {
        if (_search is not { } search) return;
        var datePart = search.Start.Value[..10];
        Stamp start, end;
        try { (start, end) = RecordingPeriod.Parse($"{datePart} {export.From.Trim()}", $"{datePart} {export.To.Trim()}"); }
        catch (RecordingFormatException) { return; }
        var device = _devices.FirstOrDefault(d => d.Id == search.Device.Id) ?? search.Device;
        var name = ExportName.Filename(device.Config.Name, ChannelNameForExport(search), start, end);
        var previous = export.ExportFileName;
        var current = export.ExportPath;
        var fileName = ""; var directory = "";
        try { fileName = Path.GetFileName(current); directory = Path.GetDirectoryName(current) ?? ""; } catch (ArgumentException) { }
        if (reset || string.IsNullOrWhiteSpace(current) || (previous.Length > 0 && fileName == previous))
        {
            if (Path.IsPathFullyQualified(current) && directory.Length > 0) export.ExportPath = Path.Combine(directory, name);
            else export.ExportPath = name;
        }
        export.ExportFileName = name;
    }

    public async Task BrowseExportAsync(ExportViewModel export)
    {
        if (export.IsBusy) return;
        try
        {
            var picked = await _pickSave(export.ExportFileName, export.ExportPath);
            if (!string.IsNullOrWhiteSpace(picked)) export.ExportPath = picked;
        }
        catch (Exception ex) { export.Message = $"Não foi possível escolher o arquivo: {ex.Message}"; }
    }

    public async Task StartExportAsync(ExportViewModel export)
    {
        if (export.IsBusy || _search is not { } search) return;
        RefreshExportName(export, false);
        var datePart = search.Start.Value[..10];
        Stamp start, end;
        try { (start, end) = RecordingPeriod.Parse($"{datePart} {export.From.Trim()}", $"{datePart} {export.To.Trim()}"); }
        catch (RecordingFormatException ex) { export.Message = ex.Message; return; }
        if (start < search.Start || end > search.End) { export.Message = "Escolha um trecho dentro do período pesquisado."; return; }
        var path = export.ExportPath;
        string normalized;
        try { normalized = Path.GetFullPath(path); } catch { export.Message = "Escolha o arquivo MP4 de destino."; return; }
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !normalized.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            export.Message = "Escolha o arquivo MP4 de destino."; return;
        }
        bool hd;
        if (export.QualityIndex == 0) hd = true;
        else if (export.QualityIndex == 1) hd = false;
        else { export.Message = "Selecione HD ou SD."; return; }
        if (search.Origin != ArchiveOrigin.Dvr) { await SaveFilesAsync(export, search, RecordedArchive.Time(start), RecordedArchive.Time(end), normalized); return; }
        var label = hd ? "HD" : "SD";
        var channel = search.Channel;
        if (_exportCts is { } old) { old.Cancel(); old.Dispose(); }
        var cts = new CancellationTokenSource(); _exportCts = cts;
        var token = ++_exportToken;
        export.IsBusy = true; export.Message = $"Preparando exportação {label}…"; OnPropertyChanged(nameof(CanExport));
        var device = _devices.FirstOrDefault(d => d.Id == search.Device.Id) ?? search.Device;
        try
        {
            await Task.Run(async () =>
            {
                try
                {
                    var password = _passwordProvider(device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
                    var records = await ArchiveGateway.SearchAsync(device, password, channel, start, end, hd ? (byte)0 : (byte)1, cts.Token).ConfigureAwait(false);
                    if (records.Count == 0)
                        throw new ExportException($"Não há gravações {label} neste canal e período. Essa qualidade precisa estar gravada no DVR.");
                    var ip = await DeviceEndpoints.ResolveAsync(device.Config, cts.Token).ConfigureAwait(false);
                    await using var exportProxy = RtspSpeedProxy.Start(new IPEndPoint(ip, _rtspPort), 1, device.Config.Username, password);
                    var url = RtspUrls.Export(exportProxy.LocalEndpoint, channel, start, end, hd);
                    var progress = new CallbackProgress(value =>
                    {
                        UiDispatch.Post(() => { if (token == _exportToken) export.Message = $"Exportando MP4… {value}%"; });
                    });
                    await Mp4Exporter.ExportAsync(_ffmpegPath, _ffprobePath, url, normalized, end.Second() - start.Second(), progress, cts.Token, rtspInput: true).ConfigureAwait(false);
                    await UiDispatch.InvokeAsync(() =>
                    {
                        if (token != _exportToken) return;
                        export.IsBusy = false; export.Message = $"MP4 salvo: {normalized}"; OnPropertyChanged(nameof(CanExport));
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AppLog.Warn("Falha ao exportar MP4.", ex);
                    var message = ex is ProtocolException ? FriendlyError.Text(ex) : ex is ExportException or InvalidOperationException or MediaException ? ex.Message : $"Exportação não concluída: {ex.Message}";
                    await UiDispatch.InvokeAsync(() =>
                    {
                        if (token != _exportToken) return;
                        export.IsBusy = false; export.Message = message; OnPropertyChanged(nameof(CanExport));
                    });
                }
            });
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts)) { _exportCts = null; cts.Dispose(); }
        }
    }

    /// <summary>Salva um trecho de gravações em arquivo. O destino só aparece depois de pronto e nunca substitui outro vídeo.</summary>
    private async Task SaveFilesAsync(ExportViewModel export, SearchData search, DateTime from, DateTime to, string destination)
    {
        if (File.Exists(destination)) { export.Message = "O arquivo já existe. Escolha outro nome."; return; }
        if (_exportCts is { } old) { old.Cancel(); old.Dispose(); }
        var cts = new CancellationTokenSource(); _exportCts = cts;
        var ct = cts.Token; var token = ++_exportToken;
        export.IsBusy = true; export.Message = "Preparando o vídeo…"; OnPropertyChanged(nameof(CanExport));
        string? message;
        try
        {
            message = await Task.Run(async () =>
            {
                var partial = $"{destination}.partial-{Guid.NewGuid():N}";
                try
                {
                    if (search.Origin == ArchiveOrigin.Computer)
                    {
                        // Busca de novo: o arquivo que estava em gravação na hora da pesquisa já cresceu.
                        var (folder, segment) = _computerArchive();
                        await ClipExporter.ExportAsync(_ffmpegPath, RecordingLibrary.SpansBetween(folder, search.Device.Id, search.Channel, from, to, segment), from, to, partial, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var password = _passwordProvider(search.Device.Id) ?? throw new InvalidOperationException("Equipamento não encontrado no cadastro.");
                        using var response = await ServerClient.For(search.Device.Config, password).OpenClipAsync(search.Channel, from, to, ct).ConfigureAwait(false);
                        await using var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    File.Move(partial, destination, overwrite: false);
                    return $"MP4 salvo: {destination}";
                }
                catch (OperationCanceledException) { return null; }
                catch (Exception ex)
                {
                    AppLog.Warn("Falha ao salvar o trecho.", ex);
                    return ex switch
                    {
                        ProtocolException => FriendlyError.Text(ex),
                        MediaException or InvalidOperationException => ex.Message,
                        HttpRequestException => "A conexão com o servidor caiu antes de o vídeo terminar. Tente de novo.",
                        _ => "Não foi possível salvar o vídeo. Confira a pasta e o espaço em disco.",
                    };
                }
                finally { ClipExporter.TryDelete(partial); }
            });
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts)) { _exportCts = null; cts.Dispose(); }
        }
        if (message is null || token != _exportToken) return;
        export.IsBusy = false; export.Message = message; OnPropertyChanged(nameof(CanExport));
    }

    public void CancelExport()
    {
        _exportToken++;
        if (_exportCts is { } cts) { cts.Cancel(); cts.Dispose(); _exportCts = null; }
        Export.IsBusy = false; Export.Message = "Exportação cancelada."; OnPropertyChanged(nameof(CanExport));
    }

    public async ValueTask DisposeAsync()
    {
        _searchToken++; _exportToken++; _playToken++;
        if (_searchCts is { } s) { _searchCts = null; s.Cancel(); s.Dispose(); }
        if (_exportCts is { } e) { _exportCts = null; e.Cancel(); e.Dispose(); }
        if (_playCts is { } p) { _playCts = null; p.Cancel(); p.Dispose(); }
        Bitmap = null;
        _picture.Dispose();
        await Task.CompletedTask;
    }
}

public sealed class CallbackProgress(Action<int> callback) : IProgress<int>
{
    public void Report(int value) => callback(value);
}
