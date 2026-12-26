using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.App.Services;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

/// <summary>Um medidor da barra de status: rótulo curto em cima, valor embaixo.</summary>
public sealed partial class StatusField : ObservableObject
{
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _value = "";
}

/// <summary>Textos simples para quem opera e barra técnica do rodapé para o T.I.</summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Medidores da câmera selecionada, reaproveitados a cada atualização para não recriar controles.</summary>
    public ObservableCollection<StatusField> StatusFields { get; } = [];
    [ObservableProperty] private string _systemSummary = "";
    [ObservableProperty] private string _selectedCameraName = "Escolha uma câmera";
    [ObservableProperty] private string _selectedCameraHint = "";

    public bool ShowStatusBar => IsViewPage && !IsTvMode;

    // ---------- Cartão inicial, quando não há vídeo aberto ----------

    private DeviceRowViewModel? StartRow => SelectedRow ?? Devices.FirstOrDefault();
    private bool StartIsConnecting => StartRow is { } row && (row.IsConnecting || _pendingBulk?.DeviceId == row.Id);
    public bool ShowStartCard => !Busy && !IsTvMode && ActiveVideos == 0;
    public string StartTitle => InitializationError is not null ? "O cadastro não abriu" : _allDevices.Count == 0 ? "Vamos começar"
        : StartIsConnecting ? $"Conectando a {StartRow!.Name}…"
        : StartRow?.IsError == true ? $"Não foi possível conectar a {StartRow.Name}"
        : "Nenhuma câmera aberta";
    public string StartText => InitializationError is { } error ? (_registryDamaged ? "O arquivo com seus DVRs e câmeras está com defeito." : error) : _allDevices.Count == 0 ? "Adicione seu DVR ou câmera. Você vai precisar do endereço, do usuário e da senha."
        : StartIsConnecting ? "As câmeras aparecem aqui em alguns segundos."
        : StartRow is { IsError: true } row && _states.TryGetValue(row.Id, out var state) ? state.Message
        : "Clique no botão para abrir todas, ou escolha uma na lista ao lado.";
    public string StartButtonText => InitializationError is not null ? (_registryDamaged ? "Ver o que fazer" : "Tentar de novo") : _allDevices.Count == 0 ? "Adicionar DVR ou câmera"
        : StartRow is not { } row ? "Mostrar todas as câmeras"
        : row.IsError ? "Tentar de novo" : $"Abrir câmeras de {row.Name}";
    public bool ShowStartButton => !StartIsConnecting;
    /// <summary>Depois de uma falha, o conserto costuma ser no cadastro.</summary>
    public bool ShowStartEdit => !StartIsConnecting && StartRow?.IsError == true;

    [RelayCommand] private void EditStart() { if (StartRow is { } row) EditDevice(row); }

    [RelayCommand]
    private void Start()
    {
        if (_registryDamaged) OpenRecoveryCommand.Execute(null);
        else if (InitializationError is not null) _ = ReloadAsync(() => { }, "");
        else if (_allDevices.Count == 0) { ShowDevices(); NewDevice(); }
        else if (StartRow is { } row) OnSidebarDeviceClicked(row);
        else Search = "";
        RaiseStartCard();
    }

    private void RaiseStartCard()
    {
        OnPropertyChanged(nameof(ShowStartCard));
        OnPropertyChanged(nameof(StartTitle));
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(ShowStartEdit));
    }

    /// <summary>O formato em uso não é um dos botões 1, 4, 9 e 16.</summary>
    public bool IsOtherLayout => LayoutIndex > 3;

    // ---------- Ações da câmera selecionada ----------

    [RelayCommand] private Task SaveSelectedPhoto() => SaveLivePhotoAsync(SelectedSlot);
    [RelayCommand] private void OpenSelectedRecording() => OpenRecordingForSlot(SelectedSlot);

    // ---------- Barra técnica ----------

    private void UpdateStatusFields(LiveSlotViewModel slot)
    {
        SelectedCameraName = slot.IsAssigned ? slot.Title : "Escolha uma câmera";
        SelectedCameraHint = !slot.IsAssigned ? "Clique num vídeo"
            : slot.IsHeavyCodec ? HeavyCodecAdvice(slot)
            : slot.IsPlaying ? "Dois cliques ampliam, a roda aproxima"
            : slot.TileMessage.Replace('\n', ' ');

        var fields = new List<(string Label, string Value)>(14) { ("POSIÇÃO", (slot.Index + 1).ToString()) };
        if (_slotStates[slot.Index].Binding is { } binding && _allDevices.FirstOrDefault(d => d.Id == binding.Device) is { } device)
        {
            var config = device.Config;
            fields.Add((config.IsServer ? "SERVIDOR" : "DVR", $"{config.Address}:{config.Port}"));
            fields.Add(("CANAL", (binding.Channel + 1).ToString()));
            fields.Add(("TRANSPORTE", config.IsServer ? "HTTP" : $"RTSP/TCP {_options.RtspPort}"));
            if (slot.IsPlaying)
            {
                fields.Add(("CODEC", Known(slot.Codec)));
                fields.Add(("RESOLUÇÃO", slot.SourceWidth > 0 ? $"{slot.SourceWidth}×{slot.SourceHeight}" : "–"));
                fields.Add(("PERFIL", Known(slot.QualityLabel)));
                fields.Add(("DECODIFICAÇÃO", Known(slot.Backend)));
                fields.Add(("FPS", slot.CurrentFps > 0.05 ? $"{slot.CurrentFps:0.0}" : "–"));
                fields.Add(("TAXA", slot.CurrentBitrateKbps > 1 ? LiveSlotViewModel.FormatBitrate(slot.CurrentBitrateKbps) : "–"));
                fields.Add(("QUADROS", slot.FrameCount.ToString("N0")));
                fields.Add(("NO AR HÁ", FormatDuration(slot.LiveFor)));
            }
            fields.Add(("QUEDAS", slot.Drops.ToString()));
            if (!slot.IsPlaying) fields.Add(("SITUAÇÃO", SelectedStreamTechnical));
        }
        for (var i = 0; i < fields.Count; i++)
        {
            if (i == StatusFields.Count) StatusFields.Add(new StatusField());
            StatusFields[i].Label = fields[i].Label;
            StatusFields[i].Value = fields[i].Value;
        }
        while (StatusFields.Count > fields.Count) StatusFields.RemoveAt(StatusFields.Count - 1);
    }

    private void UpdateSystemSummary()
    {
        var playing = Slots.Where(s => s.IsVisible && s.IsPlaying).ToList();
        var cpu = playing.Count(s => s.Backend.StartsWith("CPU", StringComparison.OrdinalIgnoreCase));
        var parts = new List<string> { $"Conexões {_states.Values.Count(s => s.State == DeviceConnectionState.Online)}/{_allDevices.Count}" };
        if (LiteLevel > 0) parts.Add($"Modo leve {LiteLevel}");
        if (IsRotating) parts.Add($"Rodízio {_views.RotateSeconds} s: {ViewsMessage.TrimEnd('.')}");
        if (playing.Count > 0) parts.Add($"GPU {playing.Count - cpu} · CPU {cpu}");
        if (_renderer is not null) parts.Add(_renderer.StartsWith("Desenho: placa", StringComparison.Ordinal) ? "Desenho: placa" : _renderer);
        if (SelectedRow is { } row)
            parts.Add(_stateDetails.TryGetValue(row.Id, out var detail) ? $"{row.Name}: {detail}" : $"{row.Name}: {ChannelScanSummary.TrimEnd('.')}");
        parts.Add($"DvrNext {Version}");
        SystemSummary = string.Join("  |  ", parts);
    }

    private static string Known(string value) => value.Length > 0 ? value : "–";

    internal static string FormatDuration(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours} h {time.Minutes:00} min"
        : $"{time.Minutes:00}:{time.Seconds:00}";
}
