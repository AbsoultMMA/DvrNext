namespace DvrNext.Core;

public readonly record struct CalendarCell(int Number, bool Selected, bool Today);

public static class CalendarMath
{
    public static (int Year, int Month)? Shift(int year, int month, int delta)
    {
        var index = year * 12 + month - 1 + delta;
        var y = Math.DivRem(index, 12, out var rem);
        if (rem < 0) { rem += 12; y--; }
        return y is >= 2000 and <= 2099 ? (y, rem + 1) : null;
    }

    public static IReadOnlyList<CalendarCell> Cells(int year, int month, (int Year, int Month, int Day) selected, (int Year, int Month, int Day) today)
    {
        var first = (int)new DateTime(year, month, 1).DayOfWeek;
        var count = DateTime.DaysInMonth(year, month);
        var cells = new List<CalendarCell>(42);
        for (var index = 0; index < 42; index++)
        {
            var day = index - first + 1;
            var number = day is >= 1 && day <= count ? day : 0;
            cells.Add(new CalendarCell(number, number > 0 && selected == (year, month, number), number > 0 && today == (year, month, number)));
        }
        return cells;
    }
}
