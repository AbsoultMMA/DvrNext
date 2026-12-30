namespace DvrNext.Core;

/// <summary>Nomes de canais: padrão, limpeza do que o DVR informa e detecção de nomes ainda genéricos.</summary>
public static class ChannelNames
{
    public static string Default(ushort number) => $"Canal {number + 1:00}";

    /// <summary>Tira espaços nas pontas e excesso no meio; nome vazio ou só com espaços vira o padrão.</summary>
    public static string Clean(string? name, ushort number)
    {
        if (string.IsNullOrWhiteSpace(name)) return Default(number);
        var builder = new System.Text.StringBuilder(name.Length);
        var pendingSpace = false;
        foreach (var ch in name.Trim())
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) { pendingSpace = builder.Length > 0; continue; }
            if (pendingSpace) { builder.Append(' '); pendingSpace = false; }
            builder.Append(ch);
        }
        return builder.Length == 0 ? Default(number) : builder.ToString();
    }

    /// <summary>Nome genérico de fábrica, como "Canal 16", "Canal16" ou "Câmera 16".</summary>
    public static bool IsPlaceholder(string? name, ushort number)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var text = Clean(name, number);
        var digits = (number + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var padded = (number + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        return text.Equals(Default(number), StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Canal {digits}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Canal{digits}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Canal {padded}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Canal{padded}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Câmera {digits}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Câmera {padded}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Camera {digits}", StringComparison.OrdinalIgnoreCase)
            || text.Equals($"Camera {padded}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>O nome do DVR só substitui o local quando o local ainda é genérico e o do DVR tem nome de verdade.</summary>
    public static bool PreferDvrName(string? local, string? dvr, ushort number) =>
        IsPlaceholder(local, number) && !IsPlaceholder(dvr, number);
}
