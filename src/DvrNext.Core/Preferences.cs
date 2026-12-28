using System.Text.Json;
using System.Text.Json.Serialization;

namespace DvrNext.Core;

/// <summary>Preferências persistidas na chave "preferences" do banco, no mesmo formato do SIMNeo 0.26.2.</summary>
public sealed class Preferences
{
    [JsonPropertyName("restore")] public bool Restore { get; set; } = true;
    [JsonPropertyName("startup")] public bool Startup { get; set; }
    [JsonPropertyName("gpu")] public bool Gpu { get; set; } = true;
    [JsonPropertyName("theme")] public string Theme { get; set; } = "system";
    [JsonPropertyName("view")] public ViewPreferences View { get; set; } = new();
    [JsonPropertyName("auto_reopen")] public bool AutoReopen { get; set; }
    [JsonPropertyName("prevent_sleep")] public bool PreventSleep { get; set; } = true;
    /// <summary>Modo leve: auto, on ou off.</summary>
    [JsonPropertyName("lite_mode")] public string LiteMode { get; set; } = "auto";
    /// <summary>Versões novas: notify, auto ou off.</summary>
    [JsonPropertyName("updates")] public string Updates { get; set; } = UpdateModes.Notify;

    public static Preferences Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Preferences();
        var preferences = JsonSerializer.Deserialize<Preferences>(json) ?? new Preferences();
        // JSON válido com "view":null ou "slots":null chega aqui sem erro e quebraria a inicialização.
        preferences.View ??= new ViewPreferences();
        preferences.View.Slots ??= [];
        preferences.Theme ??= "system";
        preferences.LiteMode ??= "auto";
        preferences.Updates ??= UpdateModes.Notify;
        return preferences;
    }

    public string Serialize() => JsonSerializer.Serialize(this);
}

public sealed class ViewPreferences
{
    [JsonPropertyName("quality")] public int? Quality { get; set; }
    [JsonPropertyName("layout")] public int Layout { get; set; } = 4;
    [JsonPropertyName("layout_preset")] public int? LayoutPreset { get; set; }
    [JsonPropertyName("selected")] public int Selected { get; set; }
    [JsonPropertyName("expanded")] public bool Expanded { get; set; }
    [JsonPropertyName("panel_width")] public double PanelWidth { get; set; } = 224;
    [JsonPropertyName("panel_visible")] public bool PanelVisible { get; set; } = true;
    [JsonPropertyName("show_camera_name")] public bool ShowCameraName { get; set; } = true;
    [JsonPropertyName("custom_columns")] public int CustomColumns { get; set; } = 3;
    [JsonPropertyName("custom_rows")] public int CustomRows { get; set; } = 3;
    [JsonPropertyName("slots")] public List<SavedSlot?> Slots { get; set; } = [];

    [JsonIgnore]
    public QualityMode ResolvedQuality
    {
        get
        {
            var index = Quality ?? Slots?.FirstOrDefault(s => s is not null)?.Quality ?? 1;
            return QualityModes.FromSavedIndex(index);
        }
    }

    public int Preset() => LayoutPreset == Layouts.CustomPreset ? Layouts.CustomPreset : Layouts.Index(LayoutPreset, Layout);
    public int LayoutSize() => Preset() == Layouts.CustomPreset ? Layouts.CustomCount(CustomColumns, CustomRows) : Layouts.Counts[Preset()];
    public int SelectedClamped() => Math.Clamp(Selected, 0, Math.Max(0, LayoutSize() - 1));
}

public sealed class SavedSlot
{
    [JsonPropertyName("device")] public long Device { get; set; }
    [JsonPropertyName("address")] public string Address { get; set; } = "";
    [JsonPropertyName("channel")] public ushort Channel { get; set; }
    [JsonPropertyName("quality")] public int Quality { get; set; }
    [JsonPropertyName("quality_override")] public int? QualityOverride { get; set; }

    public Device? Resolve(IEnumerable<Device> devices) => devices.FirstOrDefault(d =>
        d.Id == Device && d.Config.Address == Address && d.Config.Channels.Any(c => c.Number == Channel));
}
