using Avalonia;
using DvrNext.App.Controls;
using DvrNext.Core;

namespace DvrNext.Tests;

public sealed class ViewsAndZoomTests
{
    [Theory]
    [InlineData(0, 10, 4, 0, 4)]
    [InlineData(4, 10, 4, 4, 8)]
    [InlineData(8, 10, 4, 6, 0)] // o último grupo é completado com câmeras anteriores
    [InlineData(4, 8, 4, 4, 0)]
    [InlineData(99, 10, 4, 0, 4)]
    [InlineData(0, 3, 4, 0, 0)]
    public void Rotation_groups_never_leave_empty_positions(int position, int total, int size, int start, int next) =>
        Assert.Equal((start, next), SavedViewSettings.Group(position, total, size));

    [Fact]
    public void Saved_views_survive_missing_and_invalid_data()
    {
        Assert.Empty(SavedViewSettings.Parse(null).Views);
        var parsed = SavedViewSettings.Parse("""{"views":[{"name":" ","view":{}},{"name":"Caixas","view":null},{"name":"Entrada","view":{}}],"rotate_seconds":3}""");
        Assert.Equal("Entrada", Assert.Single(parsed.Views).Name);
        Assert.Equal(15, parsed.RotateSeconds);
    }

    [Fact]
    public void Zoomed_image_keeps_proportion_and_never_leaves_the_edge()
    {
        var view = new Size(400, 300);
        var image = new Size(1920, 1080);
        var normal = VideoSurface.Destination(view, image, 1, new Point(0.5, 0.5));
        Assert.Equal(new Rect(0, 37.5, 400, 225), normal);
        var corner = VideoSurface.Destination(view, image, 4, new Point(-1, 5));
        Assert.Equal(16.0 / 9, corner.Width / corner.Height, 3);
        Assert.Equal(0, corner.X, 3);
        Assert.Equal(300, corner.Bottom, 3);
    }
}
