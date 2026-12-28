using System.Text;

namespace DvrNext.Core;

public static class ExportName
{
    public static string Component(string value, string fallback)
    {
        var builder = new StringBuilder();
        // Limita por bytes UTF-8, não por unidades UTF-16: emojis e acentos contam mais de um byte no nome do arquivo.
        var bytes = 0;
        foreach (var rune in value.Trim().EnumerateRunes())
        {
            var isForbidden = Rune.IsControl(rune) || (rune.IsBmp && "<>:\"/\\|?*".Contains((char)rune.Value));
            var text = isForbidden ? "-" : rune.ToString();
            var size = isForbidden ? 1 : Encoding.UTF8.GetByteCount(text);
            if (bytes + size > 80) break;
            bytes += size;
            builder.Append(text);
        }
        var textValue = builder.ToString().Trim(' ', '.', '-');
        return textValue.Length == 0 ? fallback : textValue;
    }

    public static string Filename(string device, string channel, Stamp start, Stamp end) =>
        $"{Component(device, "Dispositivo")}-{Component(channel, "Canal")}-{start.Value[..10]}-{start.Value[11..].Replace(':', '-')}-{end.Value[11..].Replace(':', '-')}.mp4";
}
