using System.Text.Json;
using System.Text.Json.Serialization;

namespace DvrNext.Core;

/// <summary>Quando uma câmera é gravada no PC. O valor é salvo no banco; não renumere.</summary>
public enum RecordingMode { Off = 0, Continuous = 1, Schedule = 2 }

/// <summary>Configuração da gravação local, salva na chave "recording" do banco, separada das preferências.</summary>
public sealed class RecordingSettings
{
    public const string StoreKey = "recording";
    public const int MinimumFreeGbFloor = 2;

    /// <summary>Pasta de destino; vazia usa a pasta padrão do usuário.</summary>
    [JsonPropertyName("folder")] public string Folder { get; set; } = "";
    [JsonPropertyName("segment_minutes")] public int SegmentMinutes { get; set; } = 5;
    /// <summary>Dias de retenção; 0 mantém até faltar espaço.</summary>
    [JsonPropertyName("retention_days")] public int RetentionDays { get; set; } = 15;
    /// <summary>Tamanho total máximo em GB; 0 não limita.</summary>
    [JsonPropertyName("max_gb")] public int MaxGb { get; set; }
    [JsonPropertyName("min_free_gb")] public int MinFreeGb { get; set; } = 20;
    /// <summary>Depois de quantos dias a gravação passa para o método misto; 0 desliga.</summary>
    [JsonPropertyName("compact_after_days")] public int CompactAfterDays { get; set; }
    /// <summary>Procurar movimento no próprio arquivo quando o DVR não informar. Pesa no processador.</summary>
    [JsonPropertyName("compact_analyze")] public bool CompactAnalyze { get; set; } = true;
    /// <summary>Completar do DVR os trechos que faltam na gravação local dos últimos N dias; 0 desliga.</summary>
    [JsonPropertyName("backfill_days")] public int BackfillDays { get; set; }
    [JsonPropertyName("keep_in_tray")] public bool KeepInTray { get; set; } = true;
    [JsonPropertyName("cameras")] public List<RecordingCamera> Cameras { get; set; } = [];

    public static RecordingSettings Parse(string? json)
    {
        var settings = string.IsNullOrWhiteSpace(json) ? new RecordingSettings() : JsonSerializer.Deserialize<RecordingSettings>(json) ?? new RecordingSettings();
        settings.Normalize();
        return settings;
    }

    public string Serialize() => JsonSerializer.Serialize(this);

    public RecordingSettings Clone() => Parse(Serialize());

    public void Normalize()
    {
        Folder = (Folder ?? "").Trim();
        SegmentMinutes = Math.Clamp(SegmentMinutes, 1, 60);
        RetentionDays = Math.Clamp(RetentionDays, 0, 3650);
        CompactAfterDays = Math.Clamp(CompactAfterDays, 0, 3650);
        BackfillDays = Math.Clamp(BackfillDays, 0, 365);
        MaxGb = Math.Clamp(MaxGb, 0, 1_000_000);
        MinFreeGb = Math.Clamp(MinFreeGb, MinimumFreeGbFloor, 1_000_000);
        Cameras = (Cameras ?? []).Where(c => c is not null).GroupBy(c => (c.Device, c.Channel)).Select(g => g.Last()).ToList();
        foreach (var camera in Cameras) camera.Normalize();
    }

    public string EffectiveFolder() => Folder.Length > 0 ? Folder : DefaultFolder();

    public static string DefaultFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos)) videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(videos, "DvrNext");
    }
}

public sealed class RecordingCamera
{
    public const int EveryDay = 0b1111111;
    public const int WorkDays = 0b0111110;
    public const int Weekend = 0b1000001;
    private const int MinutesPerDay = 24 * 60;

    [JsonPropertyName("device")] public long Device { get; set; }
    [JsonPropertyName("channel")] public ushort Channel { get; set; }
    [JsonPropertyName("mode")] public RecordingMode Mode { get; set; }
    [JsonPropertyName("hd")] public bool Hd { get; set; } = true;
    /// <summary>Um bit por dia, na ordem de <see cref="DayOfWeek"/> (domingo = bit 0).</summary>
    [JsonPropertyName("days")] public int Days { get; set; } = EveryDay;
    [JsonPropertyName("start")] public int StartMinute { get; set; } = 18 * 60;
    [JsonPropertyName("end")] public int EndMinute { get; set; } = 6 * 60;

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode)) Mode = RecordingMode.Off;
        Days &= EveryDay;
        StartMinute = Math.Clamp(StartMinute, 0, MinutesPerDay - 1);
        EndMinute = Math.Clamp(EndMinute, 0, MinutesPerDay - 1);
    }

    /// <summary>
    /// O dia marcado é o do início: das 18:00 às 06:00 na sexta termina no sábado de manhã.
    /// Início igual ao fim vale o dia inteiro.
    /// </summary>
    public bool ShouldRecord(DateTime localNow)
    {
        if (Mode == RecordingMode.Off) return false;
        if (Mode == RecordingMode.Continuous) return true;
        var minute = localNow.Hour * 60 + localNow.Minute;
        var today = HasDay(localNow.DayOfWeek);
        if (StartMinute == EndMinute) return today;
        if (StartMinute < EndMinute) return today && minute >= StartMinute && minute < EndMinute;
        if (minute >= StartMinute) return today;
        return minute < EndMinute && HasDay(localNow.AddDays(-1).DayOfWeek);
    }

    private bool HasDay(DayOfWeek day) => (Days & (1 << (int)day)) != 0;
}
