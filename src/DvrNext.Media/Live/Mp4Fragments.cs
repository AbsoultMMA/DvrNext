using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DvrNext.Media.Live;

/// <summary>Um trecho pronto para o navegador: cabeçalho (ftyp+moov) ou fragmento (moof+mdat).</summary>
public sealed record Mp4Chunk(byte[] Data, bool IsInit, bool IsKeyframe, string Mime = "");

/// <summary>Separa a saída MP4 fragmentada do FFmpeg em trechos inteiros e reconhece os que começam em quadro completo.</summary>
public static class Mp4Fragments
{
    /// <summary>Limite por caixa: protege a memória se o fluxo vier corrompido.</summary>
    private const int MaxBox = 32 * 1024 * 1024;

    public static async IAsyncEnumerable<Mp4Chunk> ReadAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var header = new byte[8];
        var pending = new MemoryStream();
        var keyframe = false;
        while (await stream.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, ct).ConfigureAwait(false) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size is < 8 or > MaxBox) throw new MediaException("Fluxo de vídeo inválido recebido do FFmpeg.");
            var box = new byte[size];
            header.CopyTo(box, 0);
            await stream.ReadExactlyAsync(box.AsMemory(8), ct).ConfigureAwait(false);
            var type = TypeOf(box, 4);
            switch (type)
            {
                case "ftyp": pending.SetLength(0); pending.Write(box); break;
                case "moov":
                    pending.Write(box);
                    yield return new Mp4Chunk(pending.ToArray(), true, false, Mime(box));
                    pending.SetLength(0);
                    break;
                case "moof": pending.SetLength(0); pending.Write(box); keyframe = StartsWithKeyframe(box); break;
                case "mdat" when pending.Length > 0:
                    pending.Write(box);
                    yield return new Mp4Chunk(pending.ToArray(), false, keyframe);
                    pending.SetLength(0);
                    break;
            }
        }
    }

    private static string TypeOf(ReadOnlySpan<byte> data, int offset) => System.Text.Encoding.ASCII.GetString(data.Slice(offset, 4));

    /// <summary>Procura uma caixa pelo caminho e devolve o conteúdo dela, sem o cabeçalho.</summary>
    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, params ReadOnlySpan<string> path)
    {
        foreach (var wanted in path)
        {
            var found = false;
            while (data.Length >= 8)
            {
                var size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data), int.MaxValue);
                if (size < 8 || size > data.Length) return default;
                if (TypeOf(data, 4) == wanted) { data = data[8..size]; found = true; break; }
                data = data[size..];
            }
            if (!found) return default;
        }
        return data;
    }

    /// <summary>Lê o primeiro quadro do fragmento: primeiro as marcas do trun e, na falta delas, o padrão do tfhd.</summary>
    public static bool StartsWithKeyframe(ReadOnlySpan<byte> moof)
    {
        const uint nonSync = 0x00010000;
        var trun = Find(moof, "moof", "traf", "trun");
        if (trun.Length < 8) return false;
        var flags = BinaryPrimitives.ReadUInt32BigEndian(trun) & 0xFFFFFF;
        var at = 8 + ((flags & 0x1) != 0 ? 4 : 0);
        if ((flags & 0x4) != 0) return trun.Length >= at + 4 && (BinaryPrimitives.ReadUInt32BigEndian(trun[at..]) & nonSync) == 0;
        if ((flags & 0x400) != 0)
        {
            at += ((flags & 0x100) != 0 ? 4 : 0) + ((flags & 0x200) != 0 ? 4 : 0);
            return trun.Length >= at + 4 && (BinaryPrimitives.ReadUInt32BigEndian(trun[at..]) & nonSync) == 0;
        }
        var tfhd = Find(moof, "moof", "traf", "tfhd");
        if (tfhd.Length < 8) return false;
        flags = BinaryPrimitives.ReadUInt32BigEndian(tfhd) & 0xFFFFFF;
        if ((flags & 0x20) == 0) return false;
        at = 8 + ((flags & 0x1) != 0 ? 8 : 0) + ((flags & 0x2) != 0 ? 4 : 0) + ((flags & 0x8) != 0 ? 4 : 0) + ((flags & 0x10) != 0 ? 4 : 0);
        return tfhd.Length >= at + 4 && (BinaryPrimitives.ReadUInt32BigEndian(tfhd[at..]) & nonSync) == 0;
    }

    /// <summary>Formato, resolução e parâmetros do vídeo (caixa stsd). Iguais = os arquivos podem ser juntados sem recodificar.</summary>
    public static byte[]? VideoDescription(ReadOnlySpan<byte> init)
    {
        var entry = Find(init, "moov", "trak", "mdia", "minf", "stbl", "stsd");
        // stsd: 8 bytes de versão e contagem, mais os 78 bytes fixos da entrada de vídeo.
        if (entry.Length < 16 + 78) return null;
        // Uma entrada só. Cada uma começa em 8 e tem tamanho próprio; as caixas internas vêm depois dos 78 bytes fixos.
        if (BinaryPrimitives.ReadUInt32BigEndian(entry[4..]) != 1) return entry.ToArray();
        var entrySize = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
        if (entrySize < 86 || 8L + entrySize > entry.Length) return entry.ToArray();
        var start = 8 + 8 + 78; var end = 8 + (int)entrySize;
        var kept = new List<byte>(entry.Length);
        kept.AddRange(entry[..start].ToArray());
        for (var at = start; at < end;)
        {
            if (at + 8 > end) return entry.ToArray();
            var size = BinaryPrimitives.ReadUInt32BigEndian(entry[at..]);
            if (size < 8 || at + size > end) return entry.ToArray();
            // btrt só informa taxa de bits e muda de um arquivo para outro; não impede juntar os vídeos.
            if (TypeOf(entry, at + 4) != "btrt") kept.AddRange(entry.Slice(at, (int)size).ToArray());
            at += (int)size;
        }
        if (kept.Count == entry.Length) return entry.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(CollectionsMarshal.AsSpan(kept)[8..], (uint)(kept.Count - 8));
        return kept.ToArray();
    }

    /// <summary>Tipo que o navegador usa para dizer se consegue abrir o vídeo.</summary>
    public static string Mime(ReadOnlySpan<byte> moov)
    {
        var entry = Find(moov, "moov", "trak", "mdia", "minf", "stbl", "stsd");
        // stsd: 8 bytes de contagem; a entrada de vídeo tem 78 bytes fixos antes das caixas internas.
        if (entry.Length < 16 + 78) return "video/mp4";
        var codec = TypeOf(entry, 12);
        var boxes = entry[(16 + 78)..];
        if (codec == "avc1" && Find(boxes, "avcC") is { Length: >= 4 } avc)
            return $"video/mp4; codecs=\"avc1.{avc[1]:x2}{avc[2]:x2}{avc[3]:x2}\"";
        if (codec is "hev1" or "hvc1" && Find(boxes, "hvcC") is { Length: >= 13 } hevc)
        {
            var space = (hevc[1] >> 6) switch { 1 => "A", 2 => "B", 3 => "C", _ => "" };
            var compatibility = BinaryPrimitives.ReadUInt32BigEndian(hevc[2..]);
            uint reversed = 0;
            for (var i = 0; i < 32; i++) if ((compatibility & (1u << i)) != 0) reversed |= 1u << (31 - i);
            var constraints = "";
            var last = 11; while (last >= 6 && hevc[last] == 0) last--;
            for (var i = 6; i <= last; i++) constraints += "." + hevc[i].ToString("X", CultureInfo.InvariantCulture);
            return $"video/mp4; codecs=\"{codec}.{space}{hevc[1] & 0x1F}.{reversed:X}.{((hevc[1] & 0x20) != 0 ? "H" : "L")}{hevc[12]}{constraints}\"";
        }
        return $"video/mp4; codecs=\"{codec}\"";
    }
}
