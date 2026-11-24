using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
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
        viewModel.AssistantChanged += (_, _) => Dispatcher.UIThread.Post(() => AssistantScroller.ScrollToEnd(), DispatcherPriority.Background);

        // Enter sends to the Assistant (Ctrl+Enter too); Shift+Enter makes a new line.
        AssistantInputBox.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && !e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift))
            {
                viewModel.SendToAssistantCommand.Execute(null);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        // The Assistant panel's left edge is a grip: dragging it resizes the panel, and the width is remembered.
        double? gripAt = null;
        AssistantGrip.PointerPressed += (_, e) =>
        {
            gripAt = e.GetPosition(this).X;
            e.Pointer.Capture(AssistantGrip);
        };
        AssistantGrip.PointerMoved += (_, e) =>
        {
            if (gripAt is { } from)
            {
                var x = e.GetPosition(this).X;
                viewModel.ResizeAssistant(x - from);
                gripAt = x;
            }
        };
        AssistantGrip.PointerReleased += async (_, e) =>
        {
            if (gripAt is not null)
            {
                gripAt = null;
                e.Pointer.Capture(null);
                await viewModel.SaveAssistantWidthAsync();
            }
        };

        // Push to talk: hold the button, or F8 while Galley has the focus.
        TalkButton.AddHandler(PointerPressedEvent, (_, _) => viewModel.StartTalking(), RoutingStrategies.Tunnel);
        TalkButton.AddHandler(PointerReleasedEvent, async (_, _) => await viewModel.StopTalkingAsync(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.F8 && viewModel.IsAssistantOpen)
            {
                viewModel.StartTalking();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.F8)
            {
                await viewModel.StopTalkingAsync();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        _timer.Tick += async (_, _) => await viewModel.RefreshAsync();
        Opened += async (_, _) =>
        {
            await viewModel.RefreshAsync();
            viewModel.IsAssistantOpen = true; // as in the prototype: the Assistant is at hand from the start
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private async void AddProject_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Add a project (a git repository)",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            var error = await viewModel.AddProjectAsync(path);
            if (error is not null)
            {
                viewModel.StatusText = error;
            }
        }
    }
}
