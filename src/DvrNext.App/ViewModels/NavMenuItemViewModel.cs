using CommunityToolkit.Mvvm.ComponentModel;
using FluentAvalonia.UI.Controls;

namespace DvrNext.App.ViewModels;

/// <summary>Item do menu de navegação (Fluent NavigationView).</summary>
public sealed partial class NavMenuItemViewModel : ObservableObject
{
    public string Label { get; }
    public string Tag { get; }
    public string ToolTip { get; }
    public FASymbol Icon { get; }

    public NavMenuItemViewModel(string label, string tag, string toolTip, FASymbol icon)
    {
        Label = label;
        Tag = tag;
        ToolTip = toolTip;
        Icon = icon;
    }
}