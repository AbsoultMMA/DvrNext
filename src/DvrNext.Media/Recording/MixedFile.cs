using System.Buffers.Binary;
using System.Text;

namespace DvrNext.Media.Recording;

/// <summary>Trecho em segundos desde o começo do arquivo.</summary>
public readonly record struct KeepRange(double From, double To);

/// <summary>
/// Método misto: nos trechos pedidos o vídeo fica igual; no resto sobra só o quadro completo de cada fragmento, que passa
/// a durar o fragmento inteiro. Nada é recodificado e nenhum horário muda. Só aceita os arquivos que o próprio DvrNext
/// grava (um fragmento por quadro completo); qualquer formato inesperado é recusado e o arquivo fica como está.
/// </summary>
public static class MixedFile
{
    private const int MaxBox = 64 * 1024 * 1024;

    private sealed class Fragment
    {
        public required byte[] Moof { get; init; }
        public required byte[] Mdat { get; init; }
        public required long Time { get; init; }
        public required bool Key { get; init; }
        public required int Samples { get; init; }
        public required long? Duration { get; init; }
        public required int FirstSize { get; init; }
        public required uint? FirstOffset { get; init; }
        public required (int Start, int End) Trun { get; init; }
        public required int TrafStart { get; init; }
    }

    /// <summary>Grava a versão reduzida em <paramref name="output"/>. Devolve quantos fragmentos viraram foto; lança <see cref="MediaException"/> se não reconhecer o arquivo.</summary>
    public static int Reduce(string input, string output, IReadOnlyList<KeepRange> keep, CancellationToken ct = default)
    {
        using var source = Open(input);
        using var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var reader = new Reader(source); Fragment? pending = null; long? first = null; var reduced = 0;

        void Flush(Fragment? next, bool cleanEnd)
        {
            if (pending is not { } f) return;
            // O último fragmento só é reduzido se o arquivo terminou inteiro. Um fragmento seguinte que dependa deste impede a redução.
            var duration = next is not null ? next.Time - f.Time : f.Duration;
            var from = (f.Time - first!.Value) / (double)reader.Timescale;
            var idle = duration is > 0 and <= uint.MaxValue && !keep.Any(k => k.To > from && k.From < from + duration.Value / (double)reader.Timescale);
            if (idle && f.Key && f.Samples > 1 && (next?.Key ?? cleanEnd)) { WriteStill(target, f, (uint)duration!.Value); reduced++; }
            else { target.Write(f.Moof); target.Write(f.Mdat); }
            pending = null;
        }

        while (reader.Next() is { } item)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Fragment is { } fragment)
            {
                first ??= fragment.Time;
                if (pending is not null && fragment.Time <= pending.Time) throw new MediaException("Horários fora de ordem no arquivo.");
                Flush(fragment, true);
                pending = fragment;
            }
            else if (item.Box is { } box) target.Write(box);
        }
        Flush(null, reader.Tail.Length == 0);
        target.Write(reader.Tail);
        target.Flush(flushToDisk: true);
        return reduced;
    }

    /// <summary>Confere a versão reduzida contra o original: mesmo cabeçalho, mesmos horários, e cada fragmento igual ou reduzido ao seu primeiro quadro.</summary>
    public static bool Matches(string original, string mixed, CancellationToken ct = default)
    {
        using var a = Open(original); using var b = Open(mixed);
        var left = new Reader(a); var right = new Reader(b);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var x = left.Next(); var y = right.Next();
            if (x is null || y is null) return x is null && y is null && left.Tail.AsSpan().SequenceEqual(right.Tail);
            if (x.Value.Fragment is not { } f || y.Value.Fragment is not { } g)
            {
                if (x.Value.Box is not { } p || y.Value.Box is not { } q || !p.AsSpan().SequenceEqual(q)) return false;
                continue;
            }
            if (f.Time != g.Time) return false;
            if (f.Moof.AsSpan().SequenceEqual(g.Moof) && f.Mdat.AsSpan().SequenceEqual(g.Mdat)) continue;
            if (!f.Key || !g.Key || g.Samples != 1 || g.FirstSize != f.FirstSize || !g.Mdat.AsSpan(8).SequenceEqual(f.Mdat.AsSpan(8, f.FirstSize))) return false;
        }
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

    private static void WriteStill(Stream target, Fragment f, uint duration)
    {
        var extra = f.FirstOffset is null ? 0 : 4;
        var trun = new byte[8 + 8 + 4 + 12 + extra];
        BinaryPrimitives.WriteUInt32BigEndian(trun, (uint)trun.Length);
        "trun"u8.CopyTo(trun.AsSpan(4));
        // A versão do trun define se o deslocamento de exibição tem sinal; mantém a original.
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(8), (uint)f.Moof[f.Trun.Start + 8] << 24 | 0x701u | (extra > 0 ? 0x800u : 0));
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(12), 1);
        var size = f.Moof.Length - (f.Trun.End - f.Trun.Start) + trun.Length;
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(16), (uint)size + 8);
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(20), duration);
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(24), (uint)f.FirstSize);
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(28), 0x02000000);
        if (f.FirstOffset is { } offset) BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(32), offset);
        byte[] moof = [.. f.Moof.AsSpan(0, f.Trun.Start), .. trun, .. f.Moof.AsSpan(f.Trun.End)];
        BinaryPrimitives.WriteUInt32BigEndian(moof, (uint)moof.Length);
        var traf = BinaryPrimitives.ReadUInt32BigEndian(moof.AsSpan(f.TrafStart));
        BinaryPrimitives.WriteUInt32BigEndian(moof.AsSpan(f.TrafStart), (uint)(traf + moof.Length - f.Moof.Length));
        target.Write(moof);
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(8 + f.FirstSize)); "mdat"u8.CopyTo(header[4..]);
        target.Write(header); target.Write(f.Mdat.AsSpan(8, f.FirstSize));
    }

    private sealed class Reader(Stream stream)
    {
        public uint Timescale { get; private set; }
        /// <summary>Sobra de um arquivo interrompido no meio de uma caixa. É copiada como está.</summary>
        public byte[] Tail { get; private set; } = [];

        public (byte[]? Box, Fragment? Fragment)? Next()
        {
            while (ReadBox([]) is { } box)
            {
                switch (Type(box, 4))
                {
                    // Índice de posições no fim do arquivo: deixaria de valer. Os programas funcionam sem ele.
                    case "mfra": continue;
                    case "sidx": throw Unknown();
                    case "moov":
                        Timescale = ReadTimescale(box);
                        return (box, null);
                    case "moof":
                        if (Timescale == 0) throw Unknown();
                        if (ReadBox(box) is not { } mdat) return null;
                        if (Type(mdat, 4) != "mdat") throw Unknown();
                        return (null, Parse(box, mdat));
                    default: return (box, null);
                }
            }
            return null;
        }

        private byte[]? ReadBox(byte[] before)
        {
            var header = new byte[8];
            var got = stream.ReadAtLeast(header, 8, throwOnEndOfStream: false);
            if (got < 8) { Tail = [.. before, .. header.AsSpan(0, got)]; return null; }
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size is < 8 or > MaxBox) throw Unknown();
            var box = new byte[size]; header.CopyTo(box, 0);
            var body = stream.ReadAtLeast(box.AsSpan(8), box.Length - 8, throwOnEndOfStream: false);
            if (body < box.Length - 8) { Tail = [.. before, .. box.AsSpan(0, 8 + body)]; return null; }
            return box;
        }
    }

    private static MediaException Unknown() => new("Formato de gravação não reconhecido.");
    private static string Type(ReadOnlySpan<byte> data, int at) => Encoding.ASCII.GetString(data.Slice(at, 4));
    private static uint U32(ReadOnlySpan<byte> data, int at, int end) => at >= 0 && at + 4 <= end && end <= data.Length ? BinaryPrimitives.ReadUInt32BigEndian(data[at..]) : throw Unknown();

    /// <summary>Caixas dentro de um intervalo, com posições absolutas.</summary>
    private static List<(string Type, int Start, int End)> Children(ReadOnlySpan<byte> data, int from, int to)
    {
        var result = new List<(string, int, int)>();
        while (from < to)
        {
            var size = U32(data, from, to);
            if (size < 8 || size > to - from) throw Unknown();
            result.Add((Type(data, from + 4), from, from + (int)size));
            from += (int)size;
        }
        return result;
    }

    private static (int Start, int End) Single(ReadOnlySpan<byte> data, (int Start, int End) parent, string type)
    {
        (int, int)? found = null;
        foreach (var child in Children(data, parent.Start + 8, parent.End))
            if (child.Type == type) found = found is null ? (child.Start, child.End) : throw Unknown();
        return found ?? throw Unknown();
    }

    private static uint ReadTimescale(byte[] moov)
    {
        // Uma faixa só: as gravações não têm som.
        var mdhd = Single(moov, Single(moov, Single(moov, (0, moov.Length), "trak"), "mdia"), "mdhd");
        if (mdhd.End - mdhd.Start < 9) throw Unknown();
        var version = moov[mdhd.Start + 8];
        if (version is not (0 or 1)) throw Unknown();
        var scale = U32(moov, mdhd.Start + (version == 1 ? 28 : 20), mdhd.End);
        return scale > 0 ? scale : throw Unknown();
    }

    private static Fragment Parse(byte[] moof, byte[] mdat)
    {
        var traf = Single(moof, (0, moof.Length), "traf");
        if (Children(moof, traf.Start + 8, traf.End).Any(c => c.Type is not ("tfhd" or "tfdt" or "trun"))) throw Unknown();
        var tfhd = Single(moof, traf, "tfhd"); var tfdt = Single(moof, traf, "tfdt"); var trun = Single(moof, traf, "trun");

        if (tfhd.End - tfhd.Start < 16) throw Unknown();
        var flags = U32(moof, tfhd.Start + 8, tfhd.End) & 0xFFFFFF;
        if ((flags & 0x1) != 0) throw Unknown();
        var at = tfhd.Start + 16 + ((flags & 0x2) != 0 ? 4 : 0);
        uint? defaultDuration = null, defaultSize = null;
        if ((flags & 0x8) != 0) { defaultDuration = U32(moof, at, tfhd.End); at += 4; }
        if ((flags & 0x10) != 0) defaultSize = U32(moof, at, tfhd.End);

        if (tfdt.End - tfdt.Start < 12) throw Unknown();
        var time = moof[tfdt.Start + 8] switch
        {
            1 => (long)((ulong)U32(moof, tfdt.Start + 12, tfdt.End) << 32 | U32(moof, tfdt.Start + 16, tfdt.End)),
            0 => U32(moof, tfdt.Start + 12, tfdt.End),
            _ => throw Unknown(),
        };

        flags = U32(moof, trun.Start + 8, trun.End) & 0xFFFFFF;
        var samples = U32(moof, trun.Start + 12, trun.End);
        if ((flags & 0x1) == 0 || U32(moof, trun.Start + 16, trun.End) != moof.Length + 8 || samples is 0 or > 1_000_000) throw Unknown();
        at = trun.Start + 20 + ((flags & 0x4) != 0 ? 4 : 0);
        int stepDuration = (flags & 0x100) != 0 ? 4 : 0, stepSize = (flags & 0x200) != 0 ? 4 : 0, stepFlags = (flags & 0x400) != 0 ? 4 : 0, stepOffset = (flags & 0x800) != 0 ? 4 : 0;
        var step = stepDuration + stepSize + stepFlags + stepOffset;
        if (at > trun.End || at + (long)step * samples > trun.End) throw Unknown();
        long? duration = stepDuration > 0 ? 0 : defaultDuration * samples;
        long bytes = 0;
        for (var i = 0; i < samples; i++)
        {
            if (stepDuration > 0) duration += U32(moof, at + i * step, trun.End);
            bytes += stepSize > 0 ? U32(moof, at + i * step + stepDuration, trun.End) : defaultSize ?? throw Unknown();
        }
        if (bytes != mdat.Length - 8) throw Unknown();
        return new Fragment
        {
            Moof = moof, Mdat = mdat, Time = time, Key = Live.Mp4Fragments.StartsWithKeyframe(moof), Samples = (int)samples, Duration = duration,
            FirstSize = (int)(stepSize > 0 ? U32(moof, at + stepDuration, trun.End) : defaultSize!.Value),
            FirstOffset = stepOffset > 0 ? U32(moof, at + stepDuration + stepSize + stepFlags, trun.End) : null, Trun = trun, TrafStart = traf.Start,
        };
    }
}
