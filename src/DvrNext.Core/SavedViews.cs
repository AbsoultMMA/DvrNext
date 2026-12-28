using System.Text.Json;
using System.Text.Json.Serialization;

namespace DvrNext.Core;

/// <summary>Uma tela guardada com nome: formato, qualidade e câmeras de cada posição.</summary>
public sealed class SavedView
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("view")] public ViewPreferences View { get; set; } = new();
}

/// <summary>Telas salvas e rodízio, em uma chave própria do banco para não depender das preferências gerais.</summary>
public sealed class SavedViewSettings
{
    public const string StoreKey = "saved_views";
    public const int MaxViews = 30;
    public const int MaxNameLength = 40;
    public static readonly IReadOnlyList<int> Intervals = [10, 15, 30, 60, 120];

    [JsonPropertyName("views")] public List<SavedView> Views { get; set; } = [];
    [JsonPropertyName("rotate")] public bool Rotate { get; set; }
    [JsonPropertyName("rotate_seconds")] public int RotateSeconds { get; set; } = 15;
    /// <summary>Verdadeiro passa pelas telas salvas; falso, por todas as câmeras.</summary>
    [JsonPropertyName("rotate_views")] public bool RotateViews { get; set; }

    public static SavedViewSettings Parse(string? json)
    {
        var value = string.IsNullOrWhiteSpace(json) ? new SavedViewSettings() : JsonSerializer.Deserialize<SavedViewSettings>(json) ?? new SavedViewSettings();
        value.Views = [.. (value.Views ?? []).Where(v => v is { View: not null } && !string.IsNullOrWhiteSpace(v.Name)).Take(MaxViews)];
        foreach (var view in value.Views) view.View.Slots ??= [];
        if (!Intervals.Contains(value.RotateSeconds)) value.RotateSeconds = 15;
        return value;
    }

    public string Serialize() => JsonSerializer.Serialize(this);

    /// <summary>
    /// Próximo grupo do rodízio. O último grupo é completado com as câmeras anteriores, para não sobrar posição vazia.
    /// Devolve o início do grupo seguinte ao atual, ou 0 quando volta ao começo.
    /// </summary>
    public static (int Start, int Next) Group(int position, int total, int size)
    {
        if (total <= size || size <= 0) return (0, 0);
        if (position < 0 || position >= total) position = 0;
        var next = position + size;
        return (Math.Min(position, total - size), next >= total ? 0 : next);
    }
}
