using System.Globalization;
using System.Text;

namespace DvrNext.Media;

/// <summary>Autenticação Basic e enquadramento de mensagens RTSP usados pelos proxies locais.</summary>
internal static class RtspProxyProtocol
{
    /// <summary>Monta "Basic ..." a partir do userinfo cru da URL (sem o '@'), decodificando percent-encoding.</summary>
    public static string? AuthorizationFromUserInfo(string? rawUserInfo)
    {
        if (string.IsNullOrEmpty(rawUserInfo)) return null;
        var colon = rawUserInfo.IndexOf(':');
        var username = Uri.UnescapeDataString(colon >= 0 ? rawUserInfo[..colon] : rawUserInfo);
        var password = colon >= 0 ? Uri.UnescapeDataString(rawUserInfo[(colon + 1)..]) : "";
        return Authorization(username, password);
    }

    public static string? Authorization(string? username, string? password) =>
        string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password)
            ? null
            : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username ?? ""}:{password ?? ""}"));

    public static bool HasAuthorization(string headerText)
    {
        foreach (var line in headerText.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Acrescenta Authorization antes da linha em branco final, se ainda não houver um.</summary>
    public static string AddAuthorization(string headerText, string? authorization)
    {
        if (authorization is null || HasAuthorization(headerText) || !headerText.EndsWith("\r\n\r\n", StringComparison.Ordinal)) return headerText;
        return headerText[..^2] + "Authorization: " + authorization + "\r\n\r\n";
    }

    /// <summary>Content-Length do cabeçalho: 0 se ausente, -1 se inválido.</summary>
    public static int ContentLength(string headerText)
    {
        foreach (var line in headerText.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length >= 0 ? length : -1;
        }
        return 0;
    }

    public static bool EndsWithHeaderTerminator(byte[] buffer, int length)
    {
        if (length < 4) return false;
        return buffer[length - 4] == (byte)'\r' && buffer[length - 3] == (byte)'\n' &&
               buffer[length - 2] == (byte)'\r' && buffer[length - 1] == (byte)'\n';
    }

    public static string? HeaderValue(string headerText, string name)
    {
        foreach (var line in headerText.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            return line[(colon + 1)..].Trim();
        }
        return null;
    }

    public static int StatusCode(string headerText)
    {
        var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        var line = lineEnd > 0 ? headerText[..lineEnd] : headerText;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : 0;
    }

    public static bool TryParseRequestLine(string headerText, out string method, out string uri)
    {
        method = ""; uri = "";
        var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        var line = lineEnd > 0 ? headerText[..lineEnd] : headerText;
        var first = line.IndexOf(' ');
        if (first <= 0) return false;
        var start = first + 1;
        while (start < line.Length && line[start] == ' ') start++;
        var end = line.IndexOf(' ', start);
        if (end <= start) return false;
        method = line[..first];
        uri = line[start..end];
        return true;
    }

    /// <summary>Troca ou insere o Authorization preservando as demais linhas e o CSeq.</summary>
    public static string SetAuthorization(string headerText, string authorization)
    {
        if (!headerText.EndsWith("\r\n\r\n", StringComparison.Ordinal)) return headerText;
        var lines = headerText[..^4].Split("\r\n");
        var builder = new StringBuilder(headerText.Length + authorization.Length + 32);
        var replaced = false;
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                if (replaced) continue;
                builder.Append("Authorization: ").Append(authorization).Append("\r\n");
                replaced = true;
                continue;
            }
            builder.Append(line).Append("\r\n");
        }
        if (!replaced) builder.Append("Authorization: ").Append(authorization).Append("\r\n");
        builder.Append("\r\n");
        return builder.ToString();
    }

    public static async ValueTask<bool> TryReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}
