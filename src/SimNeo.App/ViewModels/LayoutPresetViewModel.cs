using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimNeo.Core;

namespace SimNeo.App.ViewModels;

public sealed partial class LayoutPresetViewModel : ObservableObject
{
    public LayoutPresetViewModel(int index, Action<int>? select = null)
    {
        Index = index;
        Count = Layouts.Counts[index];
        Label = Layouts.Label(index);
        Cells = Layouts.Rectangles(index);
        SelectCommand = new RelayCommand(() => select?.Invoke(Index));
    }

    public int Index { get; }
    public int Count { get; }
    public string Label { get; }
    public string CountText => Count.ToString();
    public IReadOnlyList<TileRect> Cells { get; }
    public IRelayCommand SelectCommand { get; }
    [ObservableProperty] private bool _isSelected;
}
