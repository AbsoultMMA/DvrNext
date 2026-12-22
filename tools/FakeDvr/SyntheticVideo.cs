using System.Runtime.InteropServices;

namespace FakeDvr;

/// <summary>Gera imagens aleatórias animadas em BGRA para alimentar o encoder H.264 do FakeDvr.</summary>
public sealed class SyntheticVideo
{
    private static readonly byte[] DigitSegments = [0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F];
    private readonly int _width;
    private readonly int _height;
    private readonly int _channel;
    private readonly int _fps;
    private readonly Random _random;
    private readonly byte[] _frame;

    public SyntheticVideo(int channel, int width, int height, int fps, int seed)
    {
        _channel = channel; _width = width; _height = height; _fps = fps;
        _random = new Random(seed);
        _frame = new byte[checked(width * height * 4)];
    }

    public byte[] Render(int frameIndex)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(_frame.AsSpan());
        var t = frameIndex / (double)_fps;
        var phase = _channel * 1.7;
        var topR = (byte)(110 + 80 * Math.Sin(t * 0.6 + phase));
        var topG = (byte)(90 + 70 * Math.Sin(t * 0.5 + phase + 2.1));
        var topB = (byte)(120 + 90 * Math.Sin(t * 0.7 + phase + 4.2));
        var botR = (byte)(40 + 50 * Math.Sin(t * 0.4 + phase + 1.3));
        var botG = (byte)(50 + 60 * Math.Sin(t * 0.6 + phase + 3.0));
        var botB = (byte)(70 + 70 * Math.Sin(t * 0.5 + phase + 5.0));
        for (var y = 0; y < _height; y++)
        {
            var f = (double)y / Math.Max(1, _height - 1);
            var color = Pack(
                (byte)(topB + (botB - topB) * f),
                (byte)(topG + (botG - topG) * f),
                (byte)(topR + (botR - topR) * f));
            pixels.Slice(y * _width, _width).Fill(color);
        }
        var shapes = 5 + _random.Next(7);
        for (var i = 0; i < shapes; i++)
        {
            var x = _random.Next(-_width / 4, _width);
            var y = _random.Next(-_height / 4, _height);
            var w = _random.Next(_width / 12, _width / 2);
            var h = _random.Next(_height / 12, _height / 2);
            var b = (byte)_random.Next(40, 256);
            var g = (byte)_random.Next(40, 256);
            var r = (byte)_random.Next(40, 256);
            var alpha = (byte)_random.Next(90, 210);
            if (_random.Next(2) == 0) FillRect(pixels, x, y, w, h, b, g, r, alpha);
            else FillEllipse(pixels, x + w / 2, y + h / 2, w / 2, h / 2, b, g, r, alpha);
        }
        var barX = (int)((t * 120 + _channel * 53) % Math.Max(1, _width));
        FillRect(pixels, barX, 0, Math.Max(3, _width / 48), _height, 255, 255, 255, 110);
        for (var i = 0; i < 18; i++)
        {
            var x = _random.Next(_width);
            var y = _random.Next(_height);
            var s = Math.Max(2, _width / 80);
            FillRect(pixels, x, y, s, s, (byte)_random.Next(256), (byte)_random.Next(256), (byte)_random.Next(256), 190);
        }
        DrawNumber(pixels, _channel + 1, 14, 14, Math.Max(4, _height / 45), 255, 255, 255);
        if (frameIndex % _fps < _fps / 2) FillRect(pixels, _width - 46, _height - 14, 32, 6, 255, 255, 255, 200);
        return _frame;
    }

    private static uint Pack(byte b, byte g, byte r, byte a = 255) => (uint)(b | (g << 8) | (r << 16) | (a << 24));

    private static void Blend(Span<uint> pixels, int index, byte b, byte g, byte r, byte a)
    {
        var dst = pixels[index];
        var inv = 255 - a;
        var db = (byte)(dst & 0xFF);
        var dg = (byte)((dst >> 8) & 0xFF);
        var dr = (byte)((dst >> 16) & 0xFF);
        var nb = (byte)((b * a + db * inv) / 255);
        var ng = (byte)((g * a + dg * inv) / 255);
        var nr = (byte)((r * a + dr * inv) / 255);
        pixels[index] = Pack(nb, ng, nr);
    }

    private void FillRect(Span<uint> pixels, int x, int y, int w, int h, byte b, byte g, byte r, byte a)
    {
        var x0 = Math.Max(0, x); var y0 = Math.Max(0, y);
        var x1 = Math.Min(_width, x + w); var y1 = Math.Min(_height, y + h);
        if (x0 >= x1 || y0 >= y1) return;
        if (a == 255)
        {
            var color = Pack(b, g, r);
            for (var yy = y0; yy < y1; yy++) pixels.Slice(yy * _width + x0, x1 - x0).Fill(color);
            return;
        }
        for (var yy = y0; yy < y1; yy++)
            for (var xx = x0; xx < x1; xx++) Blend(pixels, yy * _width + xx, b, g, r, a);
    }

    private void FillEllipse(Span<uint> pixels, int cx, int cy, int rx, int ry, byte b, byte g, byte r, byte a)
    {
        if (rx <= 0 || ry <= 0) return;
        var y0 = Math.Max(0, cy - ry); var y1 = Math.Min(_height, cy + ry + 1);
        for (var yy = y0; yy < y1; yy++)
        {
            var dy = (yy - cy) / (double)ry;
            var span = (int)(rx * Math.Sqrt(Math.Max(0, 1 - dy * dy)));
            var x0 = Math.Max(0, cx - span); var x1 = Math.Min(_width, cx + span + 1);
            if (x0 >= x1) continue;
            if (a == 255)
            {
                var color = Pack(b, g, r);
                pixels.Slice(yy * _width + x0, x1 - x0).Fill(color);
                continue;
            }
            for (var xx = x0; xx < x1; xx++) Blend(pixels, yy * _width + xx, b, g, r, a);
        }
    }

    private void DrawNumber(Span<uint> pixels, int value, int x, int y, int scale, byte b, byte g, byte r)
    {
        var digits = value.ToString();
        foreach (var ch in digits)
        {
            var mask = DigitSegments[ch - '0'];
            var s = scale;
            if ((mask & 0x01) != 0) FillRect(pixels, x + s, y, 3 * s, s, b, g, r, 255);
            if ((mask & 0x02) != 0) FillRect(pixels, x + 4 * s, y + s, s, 3 * s, b, g, r, 255);
            if ((mask & 0x04) != 0) FillRect(pixels, x + 4 * s, y + 5 * s, s, 3 * s, b, g, r, 255);
            if ((mask & 0x08) != 0) FillRect(pixels, x + s, y + 8 * s, 3 * s, s, b, g, r, 255);
            if ((mask & 0x10) != 0) FillRect(pixels, x, y + 5 * s, s, 3 * s, b, g, r, 255);
            if ((mask & 0x20) != 0) FillRect(pixels, x, y + s, s, 3 * s, b, g, r, 255);
            if ((mask & 0x40) != 0) FillRect(pixels, x + s, y + 4 * s, 3 * s, s, b, g, r, 255);
            x += 7 * s;
        }
    }
}
