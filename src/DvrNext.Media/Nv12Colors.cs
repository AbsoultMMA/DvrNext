namespace DvrNext.Media;

/// <summary>Formato do quadro no buffer; no NV12, também qual conversão de cor ele usa.</summary>
public enum FrameColor { Bgra, Bt601, Bt601Full, Bt709, Bt709Full }

/// <summary>Conversão de NV12 para BGRA, usada na foto e quando a placa não converte.</summary>
public static class Nv12Colors
{
    public readonly record struct Factors(float Black, float LumaScale, float ChromaScale, float RedV, float GreenU, float GreenV, float BlueU);

    public static Factors For(FrameColor color)
    {
        var full = color is FrameColor.Bt601Full or FrameColor.Bt709Full;
        var (black, luma, chroma) = full ? (0f, 1f, 1f) : (16f, 255f / 219, 255f / 224);
        return color is FrameColor.Bt709 or FrameColor.Bt709Full
            ? new(black, luma, chroma, 1.5748f, 0.187324f, 0.468124f, 1.8556f)
            : new(black, luma, chroma, 1.402f, 0.344136f, 0.714136f, 1.772f);
    }

    /// <summary>Lê as cores da descrição da saída do FFmpeg, como "nv12(tv, bt709, progressive)". Sem informação, vale BT.601 limitado, o padrão do FFmpeg.</summary>
    public static FrameColor Parse(string outputLine)
    {
        var start = outputLine.IndexOf("nv12(", StringComparison.Ordinal);
        var end = start < 0 ? -1 : outputLine.IndexOf(')', start);
        var tags = end < 0 ? "" : outputLine[(start + 5)..end];
        var full = tags.StartsWith("pc", StringComparison.Ordinal);
        return tags.Contains("bt709", StringComparison.Ordinal) ? full ? FrameColor.Bt709Full : FrameColor.Bt709 : full ? FrameColor.Bt601Full : FrameColor.Bt601;
    }

    public static byte[] ToBgra(byte[] nv12, int width, int height, FrameColor color)
    {
        var f = For(color);
        var result = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var chroma = width * height + y / 2 * width;
            var output = y * width * 4;
            for (var x = 0; x < width; x++, output += 4)
            {
                var l = (nv12[y * width + x] - f.Black) * f.LumaScale;
                var u = (nv12[chroma + (x & ~1)] - 128) * f.ChromaScale;
                var v = (nv12[chroma + (x | 1)] - 128) * f.ChromaScale;
                result[output] = Clamp(l + f.BlueU * u);
                result[output + 1] = Clamp(l - f.GreenU * u - f.GreenV * v);
                result[output + 2] = Clamp(l + f.RedV * v);
                result[output + 3] = 255;
            }
        }
        return result;
        static byte Clamp(float value) => (byte)Math.Clamp(value + 0.5f, 0, 255);
    }
}
