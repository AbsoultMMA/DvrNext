using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace DvrNext.Media.Live;

/// <summary>Cabeçalho e trechos desde o último quadro completo: o que uma tela nova precisa para abrir na hora.</summary>
internal sealed class LiveReplay
{
    /// <summary>Teto: acima disso, a tela nova espera o próximo quadro completo.</summary>
    private const int MaxBytes = 16 * 1024 * 1024, MaxChunks = 140;
    private readonly List<Mp4Chunk> _chunks = [];
    private int _bytes;

    public Mp4Chunk? Init { get; private set; }
    public IReadOnlyList<Mp4Chunk> Chunks => _chunks;

    public void Add(Mp4Chunk chunk)
    {
        if (chunk.IsInit) { Clear(); Init = chunk; return; }
        if (chunk.IsKeyframe) Drop();
        else if (_chunks.Count == 0) return;
        _chunks.Add(chunk); _bytes += chunk.Data.Length;
        if (_bytes > MaxBytes || _chunks.Count > MaxChunks) Drop();
    }

    private void Drop() { _chunks.Clear(); _bytes = 0; }
    public void Clear() { Drop(); Init = null; }
}

/// <summary>Vídeo de uma gravação em andamento, repassado ao vivo para não abrir outra conexão com o DVR.</summary>
public sealed class LiveFeed
{
    private readonly object _gate = new();
    private readonly LiveReplay _replay = new();
    private readonly List<Channel<Mp4Chunk>> _readers = [];
    private bool _closed;

    internal void Publish(Mp4Chunk chunk)
    {
        lock (_gate)
        {
            _replay.Add(chunk);
            // Quem parou de ler é desligado: a gravação nunca espera por ninguém.
            for (var i = _readers.Count - 1; i >= 0; i--)
                if (!_readers[i].Writer.TryWrite(chunk)) { _readers[i].Writer.TryComplete(); _readers.RemoveAt(i); }
        }
    }

    /// <summary>A conexão caiu: encerra quem lê. Com <paramref name="close"/>, a gravação acabou de vez.</summary>
    internal void Reset(bool close = false)
    {
        lock (_gate)
        {
            _closed |= close; _replay.Clear();
            foreach (var reader in _readers) reader.Writer.TryComplete();
            _readers.Clear();
        }
    }

    public async IAsyncEnumerable<Mp4Chunk> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<Mp4Chunk>(400);
        lock (_gate)
        {
            if (_closed) yield break;
            if (_replay.Init is { } init) channel.Writer.TryWrite(init);
            foreach (var chunk in _replay.Chunks) channel.Writer.TryWrite(chunk);
            _readers.Add(channel);
        }
        try { await foreach (var chunk in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return chunk; }
        finally { lock (_gate) _readers.Remove(channel); }
    }
}
