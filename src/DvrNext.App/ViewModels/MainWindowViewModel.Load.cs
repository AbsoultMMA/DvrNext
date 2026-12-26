using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using DvrNext.App.Services;
using DvrNext.Core;
using DvrNext.Media;

namespace DvrNext.App.ViewModels;

/// <summary>Economia de processador: não decodifica o que ninguém vê, gera a imagem no tamanho do tile e alivia o PC sobrecarregado.</summary>
public sealed partial class MainWindowViewModel
{
    private const int LiteFps = 12;
    private const int VeryLiteFps = 6;
    private readonly bool[] _idleSlots = new bool[Layouts.Capacity];
    private readonly LoadGovernor _governor = new();
    private readonly SystemLoad _systemLoad = new();
    private string? _idlePending;
    private (double Width, double Height) _liveArea;
    private (double Width, double Height) _secondArea;
    private bool _heavyCodecNoticed;

    // ---------- Vídeos que ninguém está vendo ----------

    /// <summary>Todos os vídeos do formato em uso estão parados porque nenhum aparece.</summary>
    public bool IsLiveSuspended => _idleSlots.Take(LayoutSize).All(idle => idle);

    private bool IsSlotNeeded(int index) =>
        index < LayoutSize && (IsSecondScreenOpen || (ShouldDrawLive && Slots[index].IsVisible));

    /// <summary>Religa na hora o que voltou a aparecer e marca a parada do que deixou de aparecer.</summary>
    private void UpdateLiveNeed()
    {
        var resumed = 0;
        for (var i = 0; i < _idleSlots.Length; i++)
        {
            if (!_idleSlots[i] || !IsSlotNeeded(i)) continue;
            _idleSlots[i] = false;
            if (_heldSlots.Remove(i) && ResumeHeldSlot(i)) resumed++;
        }
        if (resumed > 0) { AppLog.Info($"{resumed} vídeo(s) ao vivo retomado(s)."); RaiseLiveDerived(); }

        var needed = string.Concat(Enumerable.Range(0, LayoutSize).Select(i => IsSlotNeeded(i) ? '1' : '0'));
        var waiting = Enumerable.Range(0, LayoutSize).Any(i => needed[i] == '0' && !_idleSlots[i]);
        if (waiting && needed == _idlePending) return;
        _minimizedCts?.Cancel();
        _minimizedCts?.Dispose();
        _minimizedCts = null;
        _idlePending = waiting ? needed : null;
        if (!waiting) return;
        var cts = new CancellationTokenSource();
        _minimizedCts = cts;
        _ = SuspendUnseenAfterDelayAsync(cts, _windowMinimized ? _livePolicy.MinimizedSuspendAfter : _livePolicy.HiddenSuspendAfter, cts.Token);
    }

    private async Task SuspendUnseenAfterDelayAsync(CancellationTokenSource cts, TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        UiDispatch.Post(() => { if (ReferenceEquals(_minimizedCts, cts)) SuspendUnseen(); });
    }

    private void SuspendUnseen()
    {
        _idlePending = null;
        var suspended = 0;
        for (var i = 0; i < _idleSlots.Length; i++)
        {
            if (_idleSlots[i] || IsSlotNeeded(i)) continue;
            _idleSlots[i] = true;
            if (!Slots[i].IsStreaming) continue;
            _heldSlots.Add(i);
            Slots[i].Suspend();
            suspended++;
        }
        if (suspended > 0) AppLog.Info($"{suspended} vídeo(s) ao vivo suspenso(s) por não aparecer(em) em nenhuma tela.");
        RaiseLiveDerived();
    }

    /// <summary>Religa só o que estava ativo ou foi pedido durante a suspensão; tiles parados por senha recusada continuam parados.</summary>
    private bool ResumeHeldSlot(int index)
    {
        var state = _slotStates[index];
        if (Slots[index].IsStreaming || state.Binding is not { } binding) return false;
        if (_allDevices.FirstOrDefault(d => d.Id == binding.Device) is not { } device) return false;
        state.SetQuality(state.QualityOverride ?? EffectiveQuality);
        StartSlot(index, device, binding, state.Mode, state.Generation);
        return true;
    }

    // ---------- Imagem do tamanho do tile ----------

    /// <summary>Tamanho, em pixels da tela, da área das câmeras na janela principal.</summary>
    public void SetLiveArea(double width, double height) { _liveArea = (width, height); UpdateLiveTargets(); }

    /// <summary>Tamanho, em pixels da tela, da área das câmeras no segundo monitor; zero quando ele fecha.</summary>
    public void SetSecondScreenArea(double width, double height) { _secondArea = (width, height); UpdateLiveTargets(); }

    /// <summary>
    /// Intervalo entre desenhos do vídeo. As câmeras chegam fora de compasso e cada desenho refaz a janela; no modo leve,
    /// com até 12 quadros por segundo, desenhar metade das vezes mostra quase o mesmo movimento.
    /// </summary>
    public TimeSpan DrawInterval => TimeSpan.FromMilliseconds(
        IsViewPage && LiteLevel > 0 && LayoutSize > 1 && !TileExpanded && !Slots.Take(LayoutSize).Any(s => s.IsZoomed) ? 80 : 40);

    private void UpdateLiveTargets()
    {
        foreach (var slot in Slots) slot.SetTarget(slot.Target with { SmallOnCpu = _smallOnCpu, Compact = _compactFrames });
        if (_liveArea.Width < 1 || _liveArea.Height < 1) return;
        var cells = CurrentLayoutCells;
        var level = LiteLevel;
        for (var i = 0; i < Math.Min(LayoutSize, cells.Count); i++)
        {
            var big = LayoutSize == 1 || (TileExpanded && i == SelectedSlot);
            var fps = big || level == 0 ? 0 : level == 1 ? LiteFps : VeryLiteFps;
            var substream = !big && level >= 2;
            if (Slots[i].IsZoomed) { Slots[i].SetTarget(LiveTarget.Full with { SmallOnCpu = _smallOnCpu, Compact = _compactFrames }); continue; }
            var area = TileExpanded && i == SelectedSlot ? (1.0, 1.0) : (cells[i].Width, cells[i].Height);
            var width = area.Item1 * _liveArea.Width;
            var height = area.Item2 * _liveArea.Height;
            if (IsSecondScreenOpen)
            {
                width = Math.Max(width, cells[i].Width * _secondArea.Width);
                height = Math.Max(height, cells[i].Height * _secondArea.Height);
            }
            // Fora do modo leve não desce de 360 linhas, para a foto e o zoom ainda terem detalhe.
            Slots[i].SetTarget(LiveTarget.ForTile(width, height, level == 0 ? 360 : 180, fps, substream) with { SmallOnCpu = _smallOnCpu, Compact = _compactFrames });
        }
    }

    // ---------- Placa ou processador no vídeo pequeno ----------

    private const string SmallVideoKey = "small_video";
    private bool _smallOnCpu;
    private volatile bool _closed;

    /// <summary>
    /// Usa a medição guardada ou, na primeira vez, mede em segundo plano depois que as câmeras já abriram.
    /// Os vídeos abertos trocam sozinhos, sem perder a imagem.
    /// </summary>
    public async Task ChooseSmallVideoDecoderAsync(TimeSpan delay)
    {
        if (!_gpuEnabled || _ffmpegPath.Length == 0) return;
        try
        {
            var lighter = await Task.Run(async () =>
            {
                if (HardwareTuning.SmallVideoSignature(_ffmpegPath) is not { } signature) return false;
                string? saved;
                using (var store = DvrNextStore.Open(_options.DatabasePath)) saved = store.GetSetting(SmallVideoKey);
                if (saved == signature + "=cpu") return true;
                if (saved == signature + "=gpu") return false;
                await Task.Delay(delay).ConfigureAwait(false);
                if (_closed || HardwareTuning.CpuIsLighterForSmallVideo(_ffmpegPath) is not { } cpu) return false;
                using (var store = DvrNextStore.Open(_options.DatabasePath)) store.SetSetting(SmallVideoKey, signature + (cpu ? "=cpu" : "=gpu"));
                return cpu;
            }).ConfigureAwait(false);
            UiDispatch.Post(() => { _smallOnCpu = lighter; UpdateLiveTargets(); });
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível escolher entre placa e processador para vídeos pequenos.", ex); }
    }

    // ---------- Quem desenha a interface ----------

    private string? _renderer;

    private const string CompactFramesKey = "compact_frames";
    private bool _compactFrames;

    /// <summary>Resultado do primeiro desenho da janela. Fica guardado para as câmeras já abrirem no formato certo da próxima vez.</summary>
    public void SetRenderer(string? gpu, bool convertsColors)
    {
        SetRendererName(gpu);
        var compact = gpu is not null && convertsColors && Environment.GetEnvironmentVariable("DVRNEXT_NV12") != "0";
        AppLog.Info(compact ? "Vídeo em NV12, com as cores convertidas pela placa." : "Vídeo em BGRA.");
        if (compact == _compactFrames) return;
        _compactFrames = compact;
        Playback.CompactFrames = compact;
        UpdateLiveTargets();
        try
        {
            using var store = DvrNextStore.Open(_options.DatabasePath);
            store.SetSetting(CompactFramesKey, compact ? "1" : "0");
        }
        catch (Exception ex) { AppLog.Warn("Não foi possível lembrar o formato do vídeo.", ex); }
    }

    private void SetRendererName(string? gpu)
    {
        _renderer = gpu is null ? "Desenho: processador" : $"Desenho: placa ({gpu})";
        AppLog.Info(_renderer + ".");
        OnPropertyChanged(nameof(RendererStatus));
    }

    public string RendererStatus => _renderer is null ? ""
        : _renderer == "Desenho: processador"
            ? "A interface está sendo desenhada pelo processador, o que pesa mais. " + (OperatingSystem.IsLinux() ? "Confira se o driver Mesa da placa está instalado (pacote libgl1-mesa-dri)." : "Confira o driver da placa de vídeo.")
            : _renderer + ".";

    // ---------- Modo leve ----------

    public IReadOnlyList<string> LiteModeOptions { get; } = ["Automático (só se o computador pesar)", "Sempre ligado", "Desligado"];
    [ObservableProperty] private int _optionLiteModeIndex;

    private static int LiteModeIndex(string? mode) => mode switch { "on" => 1, "off" => 2, _ => 0 };
    private static string LiteModeName(int index) => index switch { 1 => "on", 2 => "off", _ => "auto" };

    /// <summary>0 = normal; 1 = menos quadros e imagem menor nas câmeras pequenas; 2 = também o vídeo secundário.</summary>
    public int LiteLevel => _preferences.LiteMode switch { "on" => Math.Max(1, _governor.Level), "off" => 0, _ => _governor.Level };

    /// <summary>Chamado pela janela a cada poucos segundos.</summary>
    public void CheckLoad()
    {
        if (_systemLoad.Sample() is not { } cpu || !IsLiveShown || _preferences.LiteMode == "off") return;
        var shown = Slots.Take(LayoutSize).Where(s => s.IsStreaming).ToList();
        // Abrir câmeras sempre pesa por alguns segundos e não conta como sobrecarga.
        if (shown.Count == 0 || shown.Any(s => s.ConnectionState == LiveSlotConnectionState.Connecting)) return;
        ApplyLoad(cpu, TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    internal void ApplyLoad(double cpu, TimeSpan now)
    {
        var before = LiteLevel;
        _governor.Update(cpu, now);
        if (LiteLevel == before) return;
        AppLog.Info($"Modo leve: nível {before} para {LiteLevel} (processador em {cpu:0}%).");
        if (LiteLevel > before && before == 0) ShowPhotoMessage("O computador está sobrecarregado. Deixei as câmeras pequenas mais leves.", false);
        UpdateLiveTargets();
    }

    // ---------- H.265 sem aceleração ----------

    private string HeavyCodecAdvice(LiveSlotViewModel slot) =>
        !_gpuEnabled ? "Vídeo H.265 pesa mais no processador. Ligue a placa de vídeo em Ajustes."
        : slot.QualityLabel.StartsWith("HD", StringComparison.Ordinal) ? "H.265 pesa neste computador, que não o acelera. Use a qualidade Economia."
        : "H.265 pesa neste computador, que não o acelera. No DVR, mude o vídeo secundário para H.264.";

    private void NoticeHeavyCodec(LiveSlotViewModel slot)
    {
        if (_heavyCodecNoticed || !slot.IsHeavyCodec) return;
        _heavyCodecNoticed = true;
        AppLog.Info("Câmera em H.265 decodificada pelo processador: a placa de vídeo não acelera este formato.");
        ShowPhotoMessage("Há câmera em H.265, que este computador não acelera. Clique nela para ver o que fazer.", false);
    }
}
