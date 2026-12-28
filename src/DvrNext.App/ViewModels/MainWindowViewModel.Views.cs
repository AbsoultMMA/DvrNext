using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public sealed partial class SavedViewItem(SavedView view, Action<SavedViewItem> open, Func<SavedViewItem, Task> delete) : ObservableObject
{
    /// <summary>O primeiro clique pergunta; o segundo exclui.</summary>
    [ObservableProperty] private bool _askDelete;
    public SavedView View { get; } = view;
    public string Name => View.Name;
    public string Detail => View.View.Slots.Count(s => s is not null) is var n && n == 1 ? "1 câmera" : $"{n} câmeras";
    [RelayCommand] private void Open() => open(this);
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Delete()
    {
        if (AskDelete) await delete(this);
        else AskDelete = true;
    }
}

/// <summary>Telas salvas com nome e rodízio de câmeras.</summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan RotationSkipTime = TimeSpan.FromMinutes(5);
    private SavedViewSettings _views = new();
    private Task _viewsWrite = Task.CompletedTask;
    private ViewPreferences? _rotationHome;
    private CancellationTokenSource? _rotationCts;
    private int _rotationPosition;
    private int _rotationElapsed;
    private bool _rotationSawPicture;
    /// <summary>Muda quando outra tela é aberta, para um teste de câmeras em andamento não preencher a tela nova.</summary>
    private int _layoutEpoch;
    private readonly Dictionary<(long Device, ushort Channel), (int Misses, long SkipUntil)> _rotationMisses = [];

    public ObservableCollection<SavedViewItem> SavedViews { get; } = [];
    public IReadOnlyList<string> RotationIntervals { get; } = [.. SavedViewSettings.Intervals.Select(s => s < 60 ? $"{s} segundos" : s == 60 ? "1 minuto" : $"{s / 60} minutos")];
    public IReadOnlyList<string> RotationSources { get; } = ["Todas as câmeras", "Minhas telas"];

    [ObservableProperty] private string _newViewName = "";
    [ObservableProperty] private string _viewsMessage = "";
    [ObservableProperty] private bool _isViewsOpen;
    [ObservableProperty] private bool _isRotating;
    [ObservableProperty] private int _rotationIntervalIndex = 1;
    [ObservableProperty] private int _rotationSourceIndex;

    public bool HasNoSavedViews => SavedViews.Count == 0;
    public bool HasViewsMessage => ViewsMessage.Length > 0;
    public string RotationButtonText => IsRotating ? "Parar rodízio" : "Começar rodízio";
    public string ViewsButtonText => IsRotating ? "Rodízio" : "Telas";
    /// <summary>Com câmera ampliada, janela aberta por cima ou outra tela à frente, o rodízio espera.</summary>
    public bool IsRotationPaused => !IsLiveShown || TileExpanded || HasOpenDialog || Busy || Slots.Any(s => s.IsVisible && s.IsPlaying && s.IsZoomed);
    private bool CanRotate => _views.RotateViews ? _views.Views.Count >= 2 : RotationCameras().Count > LayoutSize;

    partial void OnViewsMessageChanged(string value) => OnPropertyChanged(nameof(HasViewsMessage));
    partial void OnIsRotatingChanged(bool value) { OnPropertyChanged(nameof(RotationButtonText)); OnPropertyChanged(nameof(ViewsButtonText)); }
    partial void OnRotationIntervalIndexChanged(int value)
    {
        if (value < 0 || value >= SavedViewSettings.Intervals.Count || _views.RotateSeconds == SavedViewSettings.Intervals[value]) return;
        _views.RotateSeconds = SavedViewSettings.Intervals[value];
        _ = StoreViewsAsync();
    }
    partial void OnRotationSourceIndexChanged(int value)
    {
        if (value < 0 || _views.RotateViews == (value == 1)) return;
        if (IsRotating) StopRotation(restore: true);
        _views.RotateViews = value == 1;
        _ = StoreViewsAsync();
    }

    private void LoadViews(SavedViewSettings settings)
    {
        _views = settings;
        RotationIntervalIndex = Math.Max(0, SavedViewSettings.Intervals.ToList().IndexOf(settings.RotateSeconds));
        RotationSourceIndex = settings.RotateViews ? 1 : 0;
        RefreshSavedViews();
    }

    private void RefreshSavedViews()
    {
        SavedViews.Clear();
        foreach (var view in _views.Views) SavedViews.Add(new SavedViewItem(view, OpenSavedView, DeleteSavedViewAsync));
        OnPropertyChanged(nameof(HasNoSavedViews));
    }

    /// <summary>Grava as telas em segundo plano, em ordem; o chamador que precisa do resultado aguarda a Task.</summary>
    private Task<bool> StoreViewsAsync()
    {
        var json = _views.Serialize();
        var previous = _viewsWrite;
        var write = PersistViewsAsync(previous, json);
        _viewsWrite = write;
        return write;
    }

    private async Task<bool> PersistViewsAsync(Task previous, string json)
    {
        try { await previous.ConfigureAwait(false); } catch { }
        try
        {
            await Task.Run(() =>
            {
                using var store = DvrNextStore.Open(_options.DatabasePath);
                store.SetSetting(SavedViewSettings.StoreKey, json);
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Não foi possível salvar as telas.", ex);
            UiDispatch.Post(() => ViewsMessage = "Não foi possível salvar.");
            return false;
        }
    }

    // ---------- Telas salvas ----------

    [RelayCommand]
    private void OpenViews()
    {
        if (!IsRotating) ViewsMessage = "";
        foreach (var item in SavedViews) item.AskDelete = false;
        IsViewsOpen = true;
    }

    [RelayCommand] private void CloseViews() => IsViewsOpen = false;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SaveCurrentView()
    {
        var typedName = NewViewName;
        var name = typedName.Trim();
        if (name.Length == 0) { ViewsMessage = "Digite um nome para a tela."; return; }
        if (name.Length > SavedViewSettings.MaxNameLength) name = name[..SavedViewSettings.MaxNameLength].Trim();
        if (ActiveVideos == 0) { ViewsMessage = "Abra pelo menos uma câmera antes de salvar."; return; }
        var view = SnapshotCurrent();
        // Só o que está na tela; câmeras guardadas fora do formato atual não fazem parte dela.
        for (var i = LayoutSize; i < view.Slots.Count; i++) view.Slots[i] = null;
        view.Expanded = false;
        var existing = _views.Views.FirstOrDefault(v => v.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase));
        if (existing is null && _views.Views.Count >= SavedViewSettings.MaxViews) { ViewsMessage = $"O limite é de {SavedViewSettings.MaxViews} telas. Exclua uma antes."; return; }
        if (existing is not null) existing.View = view;
        else _views.Views.Add(new SavedView { Name = name, View = view });
        RefreshSavedViews();
        if (!await StoreViewsAsync()) return;
        if (NewViewName == typedName) NewViewName = "";
        ViewsMessage = existing is null ? $"Tela “{name}” salva." : $"Tela “{name}” atualizada.";
    }

    private void OpenSavedView(SavedViewItem item)
    {
        StopRotation(restore: false);
        ViewsMessage = "";
        if (item.View.View.Slots.All(s => s?.Resolve(_allDevices) is null)) { ViewsMessage = "As câmeras desta tela não estão mais no cadastro."; return; }
        ApplyView(item.View.View);
        IsViewsOpen = false;
    }

    private async Task DeleteSavedViewAsync(SavedViewItem item)
    {
        if (!_views.Views.Remove(item.View)) return;
        if (IsRotating && _views.RotateViews && _views.Views.Count < 2) StopRotation(restore: true);
        RefreshSavedViews();
        if (await StoreViewsAsync()) ViewsMessage = $"Tela “{item.Name}” excluída.";
    }

    /// <summary>Monta uma tela inteira sem reiniciar as câmeras que já estão no lugar certo.</summary>
    private void ApplyView(ViewPreferences view)
    {
        _layoutEpoch++;
        _pendingBulk = null;
        var wanted = new (Device Device, SavedSlot Slot)?[Layouts.Capacity];
        for (var i = 0; i < Math.Min(Layouts.Capacity, view.Slots.Count); i++)
            if (view.Slots[i] is { } saved && saved.Resolve(_allDevices) is { } device) wanted[i] = (device, saved);
        for (var i = 0; i < Layouts.Capacity; i++)
            if (_slotStates[i].Binding is { } old && (wanted[i] is not { } w || w.Device.Id != old.Device || w.Slot.Channel != old.Channel)) CloseSlotInternal(i);
        TileExpanded = false;
        CustomColumns = Math.Clamp(view.CustomColumns, 1, 8);
        CustomRows = Math.Clamp(view.CustomRows, 1, 8);
        GlobalQualityIndex = view.ResolvedQuality switch
        {
            QualityMode.Hd => 1,
            QualityMode.HdFull => 2,
            QualityMode.Auto => 3,
            _ => 0,
        };
        LayoutIndex = Math.Clamp(view.Preset(), 0, Layouts.CustomPreset);
        SelectedSlot = view.SelectedClamped();
        UpdateVisibility(); UpdateSelection();
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            if (wanted[i] is not { } camera) continue;
            var quality = camera.Slot.QualityOverride switch
            {
                1 => (QualityMode?)QualityMode.Sd,
                2 => QualityMode.Hd,
                3 => QualityMode.HdFull,
                _ => null,
            };
            var kept = _slotStates[i].IsAssigned;
            AssignSlotInternal(camera.Device, camera.Slot.Channel, i, quality);
            if (kept) SetSlotQuality(i, quality);
        }
        RaiseLiveDerived();
    }

    // ---------- Rodízio ----------

    [RelayCommand]
    private void ToggleRotation()
    {
        if (IsRotating) { StopRotation(restore: true); ViewsMessage = "Rodízio parado."; return; }
        if (_views.RotateViews && _views.Views.Count < 2) { ViewsMessage = "Salve pelo menos duas telas para o rodízio."; return; }
        if (!_views.RotateViews && RotationCameras().Count <= LayoutSize)
        {
            ViewsMessage = RotationCameras().Count == 0 ? "Adicione um DVR primeiro." : "Todas as câmeras já cabem nesta tela. Escolha uma quantidade menor.";
            return;
        }
        IsViewsOpen = false;
        StartRotation();
        _views.Rotate = true;
        _ = StoreViewsAsync();
    }

    private void StartRotation()
    {
        _rotationHome = SnapshotCurrent();
        _rotationPosition = 0; _rotationSawPicture = false; _rotationMisses.Clear();
        IsRotating = true;
        TileExpanded = false;
        RotateNext();
        var cts = _rotationCts = new CancellationTokenSource();
        _ = RunRotationAsync(cts, cts.Token);
        AppLog.Info($"Rodízio ligado: {(_views.RotateViews ? "telas salvas" : "todas as câmeras")}, a cada {_views.RotateSeconds} s.");
    }

    /// <summary>Ao parar pelo botão, volta a tela de antes; quando a pessoa abre outra câmera, fica o que ela escolheu.</summary>
    private void StopRotation(bool restore)
    {
        if (!IsRotating) return;
        CancelRotation();
        var home = RotationHome();
        _rotationHome = null;
        IsRotating = false;
        _views.Rotate = false;
        _ = StoreViewsAsync();
        ViewsMessage = "";
        if (restore && home is not null) ApplyView(home);
        AppLog.Info("Rodízio desligado.");
    }

    private void CancelRotation()
    {
        _rotationCts?.Cancel();
        _rotationCts?.Dispose();
        _rotationCts = null;
    }

    /// <summary>A tela de antes do rodízio. Passando por todas as câmeras, vale o formato que a pessoa escolheu nesse meio-tempo.</summary>
    private ViewPreferences? RotationHome()
    {
        if (_rotationHome is not { } home || _views.RotateViews) return _rotationHome;
        home.Layout = LayoutSize; home.LayoutPreset = LayoutIndex;
        home.CustomColumns = CustomColumns; home.CustomRows = CustomRows;
        home.Quality = RequestedQuality.SavedIndex();
        return home;
    }

    private async Task RunRotationAsync(CancellationTokenSource owner, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                UiDispatch.Post(() =>
                {
                    if (!ReferenceEquals(_rotationCts, owner)) return;
                    if (IsRotationPaused) { _rotationElapsed = 0; return; }
                    if (++_rotationElapsed >= _views.RotateSeconds) RotateNext();
                });
            }
        }
        catch (OperationCanceledException) { }
    }

    private List<(Device Device, ushort Channel)> RotationCameras()
    {
        var now = Environment.TickCount64;
        var all = _allDevices.SelectMany(d => d.Config.Channels.Select(c => (Device: d, Channel: c.Number))).ToList();
        var ready = all.Where(c => !_rotationMisses.TryGetValue((c.Device.Id, c.Channel), out var miss) || miss.SkipUntil <= now).ToList();
        return ready.Count > 0 ? ready : all;
    }

    /// <summary>Passa para o próximo grupo de câmeras ou para a próxima tela salva.</summary>
    internal void RotateNext()
    {
        if (!IsRotating) return;
        _rotationElapsed = 0;
        if (_views.RotateViews)
        {
            if (_views.Views.Count == 0) return;
            if (_rotationPosition >= _views.Views.Count) _rotationPosition = 0;
            var view = _views.Views[_rotationPosition++];
            ApplyView(view.View);
            ViewsMessage = $"Mostrando “{view.Name}”.";
            return;
        }
        RememberMissing();
        var cameras = RotationCameras();
        if (cameras.Count == 0) return;
        var size = LayoutSize;
        var (start, next) = SavedViewSettings.Group(_rotationPosition, cameras.Count, size);
        _rotationPosition = next;
        ShowGroup(cameras.Skip(start).Take(size).ToList());
        var skipped = _allDevices.Sum(d => d.Config.Channels.Count) - cameras.Count;
        ViewsMessage = $"Câmeras {start + 1} a {Math.Min(start + size, cameras.Count)} de {cameras.Count}."
            + (skipped > 0 ? $" {skipped} sem imagem {(skipped == 1 ? "ficou" : "ficaram")} de fora por enquanto." : "");
    }

    /// <summary>Câmera que passou duas vezes sem abrir imagem fica fora por alguns minutos, para não ocupar a tela à toa.</summary>
    private void RememberMissing()
    {
        var shown = Enumerable.Range(0, LayoutSize).Where(i => Slots[i].IsAssigned && _slotStates[i].Binding is not null).ToList();
        if (shown.Any(i => Slots[i].IsPlaying)) _rotationSawPicture = true;
        if (!_rotationSawPicture) return; // nada abriu ainda: o problema é da rede ou do DVR, não de uma câmera
        foreach (var i in shown)
        {
            var binding = _slotStates[i].Binding!;
            var key = (binding.Device, binding.Channel);
            if (Slots[i].IsPlaying) { _rotationMisses.Remove(key); continue; }
            var misses = _rotationMisses.GetValueOrDefault(key).Misses + 1;
            _rotationMisses[key] = (misses, misses >= 2 ? Environment.TickCount64 + (long)RotationSkipTime.TotalMilliseconds : 0);
        }
    }

    /// <summary>Mostra o grupo mantendo no lugar as câmeras que já estavam na tela.</summary>
    private void ShowGroup(List<(Device Device, ushort Channel)> group)
    {
        _layoutEpoch++;
        _pendingBulk = null;
        var waiting = group.ToList();
        for (var i = 0; i < Layouts.Capacity; i++)
        {
            if (_slotStates[i].Binding is not { } binding) continue;
            var index = i < LayoutSize ? waiting.FindIndex(c => c.Device.Id == binding.Device && c.Channel == binding.Channel) : -1;
            if (index >= 0) waiting.RemoveAt(index); else CloseSlotInternal(i);
        }
        var free = 0;
        foreach (var (device, channel) in waiting)
        {
            while (free < LayoutSize && _slotStates[free].IsAssigned) free++;
            if (free >= LayoutSize) break;
            AssignSlotInternal(device, channel, free);
        }
        RaiseLiveDerived();
    }
}
