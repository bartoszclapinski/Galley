using CommunityToolkit.Mvvm.ComponentModel;
using Galley.Core.Projects;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The window's zoom, as in an editor: Ctrl and + makes everything bigger, Ctrl and - smaller, Ctrl and 0 goes back.
/// The whole window is scaled, not only its text, so the layout keeps its proportions. Remembered in projects.json.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>The steps a browser offers; 1 is the size the layout was drawn for.</summary>
    public static readonly double[] ZoomSteps = [0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2];

    [ObservableProperty] public partial double Zoom { get; set; } = 1;

    private bool _zoomLoaded;

    public Task ZoomInAsync() => SetZoomAsync(ZoomSteps.FirstOrDefault(s => s > Zoom + 0.001, ZoomSteps[^1]));

    public Task ZoomOutAsync() => SetZoomAsync(ZoomSteps.LastOrDefault(s => s < Zoom - 0.001, ZoomSteps[0]));

    public Task ZoomResetAsync() => SetZoomAsync(1);

    private async Task SetZoomAsync(double zoom)
    {
        if (zoom == Zoom)
        {
            return;
        }

        Zoom = zoom;
        try
        {
            var config = await GalleyConfig.LoadAsync(_configPath);
            config = config with { Zoom = zoom == 1 ? null : zoom };
            await config.SaveAsync(_configPath);
            _config = config;
        }
        catch (IOException)
        {
            // the zoom is a convenience; it stays as set for this session
        }
    }

    /// <summary>Takes the remembered zoom once, when the settings are first read; a value off the steps goes to the nearest.</summary>
    private void LoadZoom()
    {
        if (!_zoomLoaded && _config.Zoom is { } zoom)
        {
            Zoom = ZoomSteps.MinBy(s => Math.Abs(s - zoom));
        }

        _zoomLoaded = true;
    }
}
