using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace DvrNext.App.Themes;

/// <summary>Dicionário do tema Sparxie, carregado só enquanto o tema está ativo.</summary>
public partial class SparxieTheme : ResourceDictionary
{
    public SparxieTheme() => AvaloniaXamlLoader.Load(this);
}
