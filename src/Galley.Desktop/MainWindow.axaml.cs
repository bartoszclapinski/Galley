using Avalonia.Controls;
using Avalonia.Threading;
using Galley.Desktop.ViewModels;

namespace Galley.Desktop;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.LinesAppended += (_, _) => Dispatcher.UIThread.Post(() => LogScroller.ScrollToEnd(), DispatcherPriority.Background);

        _timer.Tick += async (_, _) => await viewModel.RefreshAsync();
        Opened += async (_, _) =>
        {
            await viewModel.RefreshAsync();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }
}
