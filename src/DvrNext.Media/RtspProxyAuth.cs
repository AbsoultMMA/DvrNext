using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DvrNext.Media;

/// <summary>Credenciais do DVR guardadas pelo proxy local (nunca vão para a URL do FFmpeg).</summary>
internal sealed record RtspCredentials(string Username, string Password)
{
    public static RtspCredentials? FromUserInfo(string? rawUserInfo)
    {
        if (string.IsNullOrEmpty(rawUserInfo)) return null;
        var colon = rawUserInfo.IndexOf(':');
        var username = Uri.UnescapeDataString(colon >= 0 ? rawUserInfo[..colon] : rawUserInfo);
        var password = colon >= 0 ? Uri.UnescapeDataString(rawUserInfo[(colon + 1)..]) : "";
        return From(username, password);
    }

    public static RtspCredentials? From(string? username, string? password) =>
        string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password) ? null : new(username ?? "", password ?? "");

    public string BasicHeader => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}"));
}

internal sealed record RtspRetryRequest(byte[] Header, byte[] Body);

/// <summary>Autenticação por desafio (Basic e Digest MD5/MD5-sess) de uma conexão RTSP do proxy.</summary>
internal sealed class RtspAuthSession
{
    private const int MaxAuthAttempts = 3;
    private sealed class PendingRequest
    {
        public required string Method { get; init; }
        public required string Uri { get; init; }
        public required string Header { get; set; }
        public required byte[] Body { get; init; }
        public int Attempts { get; set; }
    }

    private readonly RtspCredentials? _credentials;
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nonceCounts = new(StringComparer.Ordinal);

    public RtspAuthSession(RtspCredentials? credentials) => _credentials = credentials;

    /// <summary>Guarda a requisição enviada ao upstream para poder reenviá-la com Authorization após um 401.</summary>
    public void Track(string headerText, byte[] body)
    {
        if (!RtspProxyProtocol.TryParseRequestLine(headerText, out var method, out var uri)) return;
        var key = RtspProxyProtocol.HeaderValue(headerText, "CSeq") ?? "";
        lock (_gate) _pending[key] = new PendingRequest { Method = method, Uri = uri, Header = headerText, Body = body };
    }

    /// <summary>Para uma resposta 401: devolve a requisição reenviada com Authorization ou null para encaminhar o 401.</summary>
    public RtspRetryRequest? TryAuthorize(string responseHeader)
    {
        if (_credentials is null) return null;
        var key = RtspProxyProtocol.HeaderValue(responseHeader, "CSeq") ?? "";
        lock (_gate)
        {
            if (!_pending.TryGetValue(key, out var request) || request.Attempts >= MaxAuthAttempts) return null;
            var authorization = RtspChallenge.Authorization(responseHeader, _credentials, request.Method, request.Uri, NextNonceCount);
            if (authorization is null) return null;
            request.Attempts++;
            request.Header = RtspProxyProtocol.SetAuthorization(request.Header, authorization);
            return new RtspRetryRequest(Encoding.UTF8.GetBytes(request.Header), request.Body);
        }
    }

    public void Forget(string responseHeader)
    {
        var key = RtspProxyProtocol.HeaderValue(responseHeader, "CSeq") ?? "";
        lock (_gate) _pending.Remove(key);
    }

    private string NextNonceCount(string nonce)
    {
        _nonceCounts.TryGetValue(nonce, out var count);
        count++;
        _nonceCounts[nonce] = count;
        return count.ToString("x8", CultureInfo.InvariantCulture);
    }
}

internal static class RtspChallenge
{
    /// <summary>Escolhe Digest (se suportado) ou Basic entre os desafios WWW-Authenticate da resposta 401.</summary>
    public static string? Authorization(string responseHeader, RtspCredentials credentials, string method, string uri, Func<string, string> nextNonceCount)
    {
        string? basic = null, digest = null;
        foreach (var line in responseHeader.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase)) continue;
            var value = line[(colon + 1)..].Trim();
            var space = value.IndexOf(' ');
            var scheme = space < 0 ? value : value[..space];
            if (scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) { basic ??= credentials.BasicHeader; continue; }
            if (!scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase) || space < 0) continue;
            if (digest is null && TryDigest(value[(space + 1)..].Trim(), credentials, method, uri, nextNonceCount) is { } header) digest = header;
        }
        return digest ?? basic;
    }

    private static string? TryDigest(string parameters, RtspCredentials credentials, string method, string uri, Func<string, string> nextNonceCount)
    {
        var values = ParseParameters(parameters);
        if (!values.TryGetValue("realm", out var realm) || !values.TryGetValue("nonce", out var nonce) || string.IsNullOrEmpty(nonce)) return null;
        var algorithm = values.TryGetValue("algorithm", out var announced) && announced.Length > 0 ? announced : "MD5";
        var name = algorithm.Trim().ToUpperInvariant();
        var sess = name.EndsWith("-SESS", StringComparison.Ordinal);
        var baseName = sess ? name[..^5] : name;
        if (baseName is not ("MD5" or "SHA-256")) return null;
        var sha256 = baseName == "SHA-256";
        Func<string, string> hash = sha256 ? Sha256Hex : Md5Hex;
        var algorithmName = sha256 ? "SHA-256" : "MD5";
        if (sess) algorithmName += "-sess";
        var hasQop = values.TryGetValue("qop", out var qopList);
        var useQop = false;
        if (hasQop)
        {
            if (!qopList!.Split(',').Any(q => q.Trim().Equals("auth", StringComparison.OrdinalIgnoreCase))) return null;
            useQop = true;
        }
        var cnonce = useQop || sess ? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() : "";
        var ha1 = hash($"{credentials.Username}:{realm}:{credentials.Password}");
        if (sess) ha1 = hash($"{ha1}:{nonce}:{cnonce}");
        var ha2 = hash($"{method}:{uri}");
        var header = new StringBuilder("Digest ");
        header.Append($"username=\"{Quote(credentials.Username)}\", realm=\"{Quote(realm)}\", nonce=\"{Quote(nonce)}\", uri=\"{Quote(uri)}\"");
        string response;
        if (useQop)
        {
            var nc = nextNonceCount(nonce);
            response = hash($"{ha1}:{nonce}:{nc}:{cnonce}:auth:{ha2}");
            header.Append($", response=\"{response}\", algorithm={algorithmName}, qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
        }
        else
        {
            response = hash($"{ha1}:{nonce}:{ha2}");
            header.Append($", response=\"{response}\", algorithm={algorithmName}");
            if (sess) header.Append($", cnonce=\"{cnonce}\"");
        }
        if (values.TryGetValue("opaque", out var opaque) && opaque.Length > 0) header.Append($", opaque=\"{Quote(opaque)}\"");
        return header.ToString();
    }

    private static Dictionary<string, string> ParseParameters(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && (text[index] == ' ' || text[index] == ',' || text[index] == '\t')) index++;
            if (index >= text.Length) break;
            var nameStart = index;
            while (index < text.Length && text[index] != '=' && text[index] != ',') index++;
            var name = text[nameStart..index].Trim();
            if (index >= text.Length || text[index] != '=') { while (index < text.Length && text[index] != ',') index++; continue; }
            index++;
            while (index < text.Length && (text[index] == ' ' || text[index] == '\t')) index++;
            string value;
            if (index < text.Length && text[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                while (index < text.Length && text[index] != '"')
                {
                    if (text[index] == '\\' && index + 1 < text.Length) { index++; builder.Append(text[index]); }
                    else builder.Append(text[index]);
                    index++;
                }
                if (index < text.Length && text[index] == '"') index++;
                value = builder.ToString();
            }
            else
            {
                var valueStart = index;
                while (index < text.Length && text[index] != ',') index++;
                value = text[valueStart..index].Trim();
            }
            if (name.Length > 0 && !result.ContainsKey(name)) result[name] = value;
        }
        return result;
    }

    private static string Quote(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Md5Hex(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
