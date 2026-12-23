using System.Runtime.InteropServices;

namespace FakeDvr;

/// <summary>Gera imagens sintéticas suaves e aleatórias em BGRA (baixo contraste, movimento lento, sem piscar).</summary>
public sealed class SyntheticVideo
{
    private static readonly byte[] DigitSegments = [0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F];
    private readonly int _width;
    private readonly int _height;
    private readonly int _channel;
    private readonly int _fps;
    private readonly Random _random;
    private readonly byte[] _frame;
    private readonly Shape[] _shapes;
    private readonly (byte B, byte G, byte R) _top;
    private readonly (byte B, byte G, byte R) _bottom;
    private readonly double _phase;

    private sealed class Shape
    {
        public bool Oval;
        public double X, Y, Width, Height, VelocityX, VelocityY;
        public byte B, G, R, Alpha;
    }

    public SyntheticVideo(int channel, int width, int height, int fps, int seed)
    {
        _channel = channel; _width = width; _height = height; _fps = fps;
        _random = new Random(seed);
        _frame = new byte[checked(width * height * 4)];
        _phase = channel * 1.31 + _random.NextDouble() * 0.4;
        var hue = (channel * 0.23 + _random.NextDouble() * 0.12) % 1.0;
        _top = ToBgr(hue, 0.32, 0.36);
        _bottom = ToBgr((hue + 0.08) % 1.0, 0.38, 0.22);
        var shapes = new List<Shape>();
        var count = 5 + _random.Next(3);
        for (var i = 0; i < count; i++)
        {
            var shapeHue = (hue + 0.15 + i * 0.17 + _random.NextDouble() * 0.08) % 1.0;
            var color = ToBgr(shapeHue, 0.34 + _random.NextDouble() * 0.16, 0.52 + _random.NextDouble() * 0.16);
            shapes.Add(new Shape
            {
                Oval = _random.Next(2) == 0,
                X = _random.NextDouble() * width,
                Y = _random.NextDouble() * height,
                Width = width * (0.14 + _random.NextDouble() * 0.2),
                Height = height * (0.14 + _random.NextDouble() * 0.2),
                VelocityX = (_random.NextDouble() - 0.5) * 30.0,
                VelocityY = (_random.NextDouble() - 0.5) * 22.0,
                B = color.B, G = color.G, R = color.R,
                Alpha = (byte)(55 + _random.Next(45)),
            });
        }
        _shapes = [.. shapes];
    }

    public byte[] Render(int frameIndex)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(_frame.AsSpan());
        var t = frameIndex / (double)_fps;
        var drift = Math.Sin(t * 0.35 + _phase) * 9.0;
        var top = Shift(_top, drift);
        var bottom = Shift(_bottom, drift * 0.6);
        for (var y = 0; y < _height; y++)
        {
            var f = (double)y / Math.Max(1, _height - 1);
            var color = Pack(
                (byte)(top.B + (bottom.B - top.B) * f),
                (byte)(top.G + (bottom.G - top.G) * f),
                (byte)(top.R + (bottom.R - top.R) * f));
            pixels.Slice(y * _width, _width).Fill(color);
        }
        foreach (var shape in _shapes)
        {
            var x = Wrap(shape.X + shape.VelocityX * t, _width + shape.Width) - shape.Width;
            var y = Wrap(shape.Y + shape.VelocityY * t, _height + shape.Height) - shape.Height;
            var left = (int)Math.Round(x);
            var topY = (int)Math.Round(y);
            var w = (int)Math.Round(shape.Width);
            var h = (int)Math.Round(shape.Height);
            if (shape.Oval) FillEllipse(pixels, left + w / 2, topY + h / 2, w / 2, h / 2, shape.B, shape.G, shape.R, shape.Alpha);
            else FillRect(pixels, left, topY, w, h, shape.B, shape.G, shape.R, shape.Alpha);
        }
        DrawNumber(pixels, _channel + 1, 16, 16, Math.Max(4, _height / 48), 235, 235, 235, 215);
        return _frame;
    }

    private static double Wrap(double value, double period)
    {
        if (period <= 0) return 0;
        value %= period;
        return value < 0 ? value + period : value;
    }

    private static (byte B, byte G, byte R) Shift((byte B, byte G, byte R) color, double amount) => (
        (byte)Math.Clamp(color.B + amount, 0, 255),
        (byte)Math.Clamp(color.G + amount, 0, 255),
        (byte)Math.Clamp(color.R + amount, 0, 255));

    private static (byte B, byte G, byte R) ToBgr(double hue, double saturation, double value)
    {
        var h = (hue % 1.0 + 1.0) % 1.0 * 6.0;
        var c = value * saturation;
        var x = c * (1 - Math.Abs(h % 2 - 1));
        var m = value - c;
        double r, g, b;
        if (h < 1) { r = c; g = x; b = 0; }
        else if (h < 2) { r = x; g = c; b = 0; }
        else if (h < 3) { r = 0; g = c; b = x; }
        else if (h < 4) { r = 0; g = x; b = c; }
        else if (h < 5) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return ((byte)((b + m) * 255), (byte)((g + m) * 255), (byte)((r + m) * 255));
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

    private void DrawNumber(Span<uint> pixels, int value, int x, int y, int scale, byte b, byte g, byte r, byte a)
    {
        var digits = value.ToString();
        foreach (var ch in digits)
        {
            var mask = DigitSegments[ch - '0'];
            var s = scale;
            if ((mask & 0x01) != 0) FillRect(pixels, x + s, y, 3 * s, s, b, g, r, a);
            if ((mask & 0x02) != 0) FillRect(pixels, x + 4 * s, y + s, s, 3 * s, b, g, r, a);
            if ((mask & 0x04) != 0) FillRect(pixels, x + 4 * s, y + 5 * s, s, 3 * s, b, g, r, a);
            if ((mask & 0x08) != 0) FillRect(pixels, x + s, y + 8 * s, 3 * s, s, b, g, r, a);
            if ((mask & 0x10) != 0) FillRect(pixels, x, y + 5 * s, s, 3 * s, b, g, r, a);
            if ((mask & 0x20) != 0) FillRect(pixels, x, y + s, s, 3 * s, b, g, r, a);
            if ((mask & 0x40) != 0) FillRect(pixels, x + s, y + 4 * s, 3 * s, s, b, g, r, a);
            x += 7 * s;
        }
    }
}
