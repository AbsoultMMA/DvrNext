using System.Globalization;

namespace DvrNext.Core;

public sealed class RecordingFormatException(string message) : Exception(message);

/// <summary>Data/hora local do DVR, sem conversão implícita de fuso horário.</summary>
public sealed class Stamp : IComparable<Stamp>, IEquatable<Stamp>
{
    public string Value { get; }
    private Stamp(string value) => Value = value;

    public static Stamp Parse(string? value)
    {
        if (value is null || value.Length != 19 || value[4] != '-' || value[7] != '-' || value[10] != ' ' ||
            value[13] != ':' || value[16] != ':')
            throw new RecordingFormatException("Use data AAAA-MM-DD e hora HH:MM:SS.");
        for (var i = 0; i < value.Length; i++)
        {
            if (i is 4 or 7 or 10 or 13 or 16) continue;
            if (value[i] is < '0' or > '9') throw new RecordingFormatException("Data ou hora inválida.");
        }
        var y = N(value, 0, 4); var m = N(value, 5, 2); var d = N(value, 8, 2);
        var h = N(value, 11, 2); var min = N(value, 14, 2); var s = N(value, 17, 2);
        var days = m switch { 4 or 6 or 9 or 11 => 30, 2 => DateTime.IsLeapYear(y) ? 29 : 28, 1 or 3 or 5 or 7 or 8 or 10 or 12 => 31, _ => 0 };
        if (y is < 2000 or > 2099 || d == 0 || d > days || h > 23 || min > 59 || s > 59)
            throw new RecordingFormatException("Data ou hora inválida.");
        return new Stamp(value);
    }

    private static int N(string v, int start, int len) => int.Parse(v.AsSpan(start, len), CultureInfo.InvariantCulture);

    public int Second() => N(Value, 11, 2) * 3600 + N(Value, 14, 2) * 60 + N(Value, 17, 2);

    public Stamp AtSecond(int second)
    {
        var s = Math.Clamp(second, 0, 86399);
        return new Stamp($"{Value[..10]} {s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}");
    }

    public string Rtsp() => Value.Replace('-', '_').Replace(' ', '_').Replace(':', '_');
    public DateOnly Date => DateOnly.FromDateTime(DateTime.ParseExact(Value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture));
    public override string ToString() => Value;
    public int CompareTo(Stamp? other) => other is null ? 1 : string.CompareOrdinal(Value, other.Value);
    public bool Equals(Stamp? other) => other is not null && Value == other.Value;
    public override bool Equals(object? obj) => obj is Stamp s && Equals(s);
    public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);

    public static bool operator <(Stamp a, Stamp b) => a.CompareTo(b) < 0;
    public static bool operator >(Stamp a, Stamp b) => a.CompareTo(b) > 0;
    public static bool operator <=(Stamp a, Stamp b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Stamp a, Stamp b) => a.CompareTo(b) >= 0;
}

public static class RecordingPeriod
{
    /// <summary>Valida um período no mesmo dia, como o recording::period do SIMNeo.</summary>
    public static (Stamp Start, Stamp End) Parse(string start, string end)
    {
        var a = Stamp.Parse(start);
        var b = Stamp.Parse(end);
        if (a >= b) throw new RecordingFormatException("O horário final deve ser posterior ao inicial.");
        if (a.Value[..10] != b.Value[..10]) throw new RecordingFormatException("Pesquise um dia de cada vez.");
        return (a, b);
    }
}

public sealed record Recording(ushort Channel, Stamp Start, Stamp End, string Kind);
