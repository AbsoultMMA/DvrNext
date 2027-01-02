using System.Text.Json;
using System.Text.Json.Serialization;
using DvrNext.Core;

namespace DvrNext.Media;

/// <summary>
/// Cache persistente de escolhas de decoder por dispositivo.
/// Evita re-probing de hardware decode a cada conexão.
/// </summary>
public sealed class DecoderCache : IDisposable
{
    private readonly string _cachePath;
    private readonly Dictionary<string, CachedDecoderChoice> _cache = [];
    private readonly object _gate = new();
    private readonly Timer _saveTimer;
    private bool _dirty;
    private bool _disposed;

    public DecoderCache(string? cacheDirectory = null)
    {
        var dir = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DvrNext", "cache");
        Directory.CreateDirectory(dir);
        _cachePath = Path.Combine(dir, "decoder-cache.json");
        Load();
        _saveTimer = new Timer(_ => SaveIfDirty(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Chave do cache: assinatura do FFmpeg + GPU + codec + resolução aproximada
    /// </summary>
    public static string MakeKey(string ffmpegPath, string gpuSignature, int width, int height, string profile)
    {
        // O codec só é descoberto depois do primeiro quadro sair; deixá-lo na chave faria a gravação usar uma chave
        // diferente da consulta. A assinatura do FFmpeg (caminho + tamanho), a GPU e o tamanho resolvido bastam:
        // se a escolha guardada falhar para outro codec, o player invalida e repete o fluxo normal.
        var sig = $"{ffmpegPath}|{gpuSignature}|{width / 16 * 16}|{height / 16 * 16}|{profile}";
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sig)))[..32];
    }

    public CachedDecoderChoice? Get(string key)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(key, out var entry)) return null;
            if (!entry.IsStale) return entry;
            _cache.Remove(key);
            _dirty = true;
            return null;
        }
    }

    public void Set(string key, CachedDecoderChoice choice)
    {
        lock (_gate)
        {
            _cache[key] = choice;
            _dirty = true;
        }
    }

    public void Invalidate(string key)
    {
        lock (_gate)
        {
            _cache.Remove(key);
            _dirty = true;
        }
    }

    public void InvalidateAll()
    {
        lock (_gate)
        {
            _cache.Clear();
            _dirty = true;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var json = File.ReadAllText(_cachePath);
            var data = JsonSerializer.Deserialize<DecoderCacheData>(json, JsonOptions.Default);
            if (data?.Entries is not null)
            {
                lock (_gate)
                {
                    foreach (var (k, v) in data.Entries)
                        if (!v.IsStale) _cache[k] = v;
                }
            }
        }
        catch { /* cache corrompido: ignora e recomeça */ }
    }

    private void SaveIfDirty()
    {
        if (!_dirty) return;
        lock (_gate)
        {
            if (!_dirty) return;
            try
            {
                var data = new DecoderCacheData { Entries = new(_cache) };
                var json = JsonSerializer.Serialize(data, JsonOptions.Default);
                File.WriteAllText(_cachePath + ".tmp", json);
                File.Move(_cachePath + ".tmp", _cachePath, true);
                _dirty = false;
            }
            catch { /* falha silenciosa: cache só melhora, não quebra */ }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveTimer.Dispose();
        SaveIfDirty();
    }

    internal sealed record DecoderCacheData
    {
        public Dictionary<string, CachedDecoderChoice> Entries { get; init; } = [];
    }
}

/// <summary>
/// Escolha de decoder cacheada com metadados de validade.
/// </summary>
public sealed record CachedDecoderChoice(
    HardwareChoice Choice,
    GpuFrameMode FrameMode,
    bool CpuPreferred,
    DateTime CachedAt,
    string FfmpegVersion,
    string GpuSignature)
{
    // A GPU já faz parte da chave do cache; aqui só o tempo de validade importa.
    public bool IsStale => DateTime.UtcNow - CachedAt > TimeSpan.FromDays(30);
}

/// <summary>
/// Opções de serialização JSON padronizadas.
/// </summary>
internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
}
