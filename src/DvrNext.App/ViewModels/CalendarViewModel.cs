using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DvrNext.Core;

namespace DvrNext.App.ViewModels;

public sealed class CalendarDayViewModel
{
    public CalendarDayViewModel(int number, bool selected, bool today, Action<int> select)
    {
        Number = number; Selected = selected; Today = today;
        Text = number > 0 ? number.ToString(CultureInfo.InvariantCulture) : "";
        SelectCommand = new RelayCommand(() => { if (Number > 0) select(Number); });
    }
    public int Number { get; }
    public bool Selected { get; }
    public bool Today { get; }
    public bool IsEmpty => Number == 0;
    public string Text { get; }
    public RelayCommand SelectCommand { get; }
}

public sealed partial class CalendarViewModel : ObservableObject
{
    private readonly Action<DateOnly> _onPick;
    private DateOnly _selected;

    public CalendarViewModel(Action<DateOnly> onPick) => _onPick = onPick;

    public ObservableCollection<CalendarDayViewModel> Days { get; } = [];
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private int _year;
    [ObservableProperty] private int _month;

    public string Title
    {
        get
        {
            if (Year is < 1 or > 9999 || Month is < 1 or > 12) return "";
            var text = new DateTime(Year, Month, 1).ToString("MMMM 'de' yyyy", new CultureInfo("pt-BR"));
            return char.ToUpperInvariant(text[0]) + text[1..];
        }
    }

    partial void OnYearChanged(int value) => OnPropertyChanged(nameof(Title));
    partial void OnMonthChanged(int value) => OnPropertyChanged(nameof(Title));

    public void Open(DateOnly selected)
    {
        _selected = selected;
        Year = selected.Year; Month = selected.Month;
        Rebuild();
        IsOpen = true;
    }

    public void Close() => IsOpen = false;

    private void Rebuild()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var cells = CalendarMath.Cells(Year, Month, (_selected.Year, _selected.Month, _selected.Day), (today.Year, today.Month, today.Day));
        Days.Clear();
        foreach (var cell in cells) Days.Add(new CalendarDayViewModel(cell.Number, cell.Selected, cell.Today, SelectDay));
    }

    private void SelectDay(int day)
    {
        if (Year is < 2000 or > 2099 || day < 1 || day > DateTime.DaysInMonth(Year, Month)) return;
        _onPick(new DateOnly(Year, Month, day));
        Close();
    }

    [RelayCommand] private void Previous()
    {
        if (CalendarMath.Shift(Year, Month, -1) is { } shifted) { Year = shifted.Year; Month = shifted.Month; Rebuild(); }
    }

    [RelayCommand] private void Next()
    {
        if (CalendarMath.Shift(Year, Month, 1) is { } shifted) { Year = shifted.Year; Month = shifted.Month; Rebuild(); }
    }

    [RelayCommand]
    private void Today()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        if (today.Year is < 2000 or > 2099) return;
        _selected = today;
        _onPick(today);
        Close();
    }
}
