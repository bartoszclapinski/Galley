using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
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
            // While "@" offers a list, the keys belong to it: arrows move, Enter or Tab picks, Escape closes.
            if (viewModel.IsMentionOpen)
            {
                switch (e.Key)
                {
                    case Avalonia.Input.Key.Down: viewModel.MoveMention(1); e.Handled = true; return;
                    case Avalonia.Input.Key.Up: viewModel.MoveMention(-1); e.Handled = true; return;
                    case Avalonia.Input.Key.Escape: viewModel.CloseMentions(); e.Handled = true; return;
                    case Avalonia.Input.Key.Enter or Avalonia.Input.Key.Tab: viewModel.PickMarkedMention(); e.Handled = true; return;
                }
            }

            if (e.Key == Avalonia.Input.Key.Enter && !e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift))
            {
                viewModel.SendToAssistantCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Avalonia.Input.Key.V && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
            {
                // A picture in the clipboard is attached to the message; anything else is pasted as usual.
                e.Handled = true;
                _ = PasteIntoAssistantAsync(viewModel);
            }
        }, RoutingStrategies.Tunnel);
        viewModel.MentionPicked += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            AssistantInputBox.Focus();
            AssistantInputBox.CaretIndex = AssistantInputBox.Text?.Length ?? 0;
        });

        // The Assistant panel's left edge is a grip: dragging it resizes the panel, and the width is remembered.
        double? gripAt = null;
        AssistantGrip.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(AssistantGrip).Properties.IsLeftButtonPressed)
            {
                gripAt = e.GetPosition(this).X;
                e.Pointer.Capture(AssistantGrip);
            }
        };
        // A drag whose release never arrives ends here, so plain mouse movement does not go on resizing.
        AssistantGrip.PointerCaptureLost += async (_, _) =>
        {
            if (gripAt is not null)
            {
                gripAt = null;
                await viewModel.SaveAssistantWidthAsync();
            }
        };
        AssistantGrip.PointerMoved += (_, e) =>
        {
            if (gripAt is { } from)
            {
                var x = e.GetPosition(this).X;
                viewModel.ResizeAssistant((x - from) / viewModel.Zoom, Bounds.Width / viewModel.Zoom);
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

        // The left edge of a column's heading is a grip too: dragging it resizes the column in every row.
        (string Name, double At)? columnGrip = null;
        RunsHead.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Control { Tag: string name } grip && grip.Classes.Contains("colGrip") && e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed)
            {
                columnGrip = (name, e.GetPosition(this).X);
                e.Pointer.Capture(grip);
                e.Handled = true;
            }
        }, RoutingStrategies.Bubble);
        RunsHead.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (columnGrip is { } from)
            {
                var x = e.GetPosition(this).X;
                viewModel.ResizeColumn(from.Name, (x - from.At) / viewModel.Zoom);
                columnGrip = (from.Name, x);
            }
        }, RoutingStrategies.Bubble);
        RunsHead.AddHandler(PointerCaptureLostEvent, async (_, _) =>
        {
            if (columnGrip is not null)
            {
                columnGrip = null;
                await viewModel.SaveColumnsAsync();
            }
        }, RoutingStrategies.Direct | RoutingStrategies.Bubble);
        RunsHead.AddHandler(PointerReleasedEvent, async (_, e) =>
        {
            if (columnGrip is not null)
            {
                columnGrip = null;
                e.Pointer.Capture(null);
                await viewModel.SaveColumnsAsync();
            }
        }, RoutingStrategies.Bubble);

        // The lab stopped and waits for the owner: said outside the window, where he is. The taskbar button flashes
        // until he comes back, the title carries the line, and Windows plays its notification sound once.
        viewModel.LabStopped += line => Dispatcher.UIThread.Post(() =>
        {
            Title = "● Galley · " + viewModel.LabStoppedText;
            if (!IsActive)
            {
                Services.Attention.Flash(this);
            }

            Services.Attention.Sound();
        });
        Activated += (_, _) =>
        {
            if (viewModel.LabStoppedText.Length > 0)
            {
                viewModel.SeenLabStops();
                Title = "Galley";
            }
        };

        // Zoom as in an editor: Ctrl and + or -, Ctrl and 0 back to 100%. The whole window scales, text and layout alike.
        void ApplyZoom() => ZoomHost.LayoutTransform = viewModel.Zoom == 1 ? null : new ScaleTransform(viewModel.Zoom, viewModel.Zoom);
        ApplyZoom();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.Zoom))
            {
                ApplyZoom();
            }
        };
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                return;
            }

            var zoom = e.Key switch
            {
                Key.OemPlus or Key.Add => viewModel.ZoomInAsync(),
                Key.OemMinus or Key.Subtract => viewModel.ZoomOutAsync(),
                Key.D0 or Key.NumPad0 => viewModel.ZoomResetAsync(),
                _ => null,
            };
            if (zoom is not null)
            {
                e.Handled = true;
                await zoom;
            }
        }, RoutingStrategies.Tunnel);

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

        // A release that never arrives must not leave the microphone open: the recording is thrown away.
        TalkButton.AddHandler(PointerCaptureLostEvent, (_, _) => viewModel.DiscardTalking("the button was let go outside Galley."), RoutingStrategies.Direct | RoutingStrategies.Bubble);
        Deactivated += (_, _) => viewModel.DiscardTalking("Galley lost the focus while you were talking.");

        // A question that opens below the visible part of the list is brought into view.
        IsVisibleProperty.Changed.AddClassHandler<Border, bool>((box, e) =>
        {
            if (e.NewValue.GetValueOrDefault() && box.Classes.Contains("confirm"))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(box.BringIntoView, Avalonia.Threading.DispatcherPriority.Loaded);
            }
        });

        _timer.Tick += async (_, _) =>
        {
            viewModel.EndOverlongRecording();
            await viewModel.RefreshAsync();
        };
        Opened += async (_, _) =>
        {
            await viewModel.RefreshAsync();
            viewModel.IsAssistantOpen = true; // as in the prototype: the Assistant is at hand from the start
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private void History_Picked(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is ConversationItem item && DataContext is MainWindowViewModel viewModel)
        {
            viewModel.OpenConversationCommand.Execute(item);
            HistoryButton.Flyout?.Hide();
            HistoryList.SelectedItem = null;
        }
    }

    private async void ChooseNewFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel && await PickFolderAsync("The project's folder") is { } path)
        {
            await viewModel.ChooseNewFolderAsync(path);
        }
    }

    private async void NewFolderIn_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel && await PickFolderAsync("Where the new project folder goes") is { } path)
        {
            await viewModel.CreateNewFolderAsync(path);
        }
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"];

    /// <summary>Ctrl+V in the message to the Assistant: a picture (a screenshot, or copied image files) is attached; text is pasted as usual.</summary>
    private async Task PasteIntoAssistantAsync(MainWindowViewModel viewModel)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetFilesAsync(clipboard) is { } files)
                {
                    var images = files.Select(f => f.TryGetLocalPath()).OfType<string>()
                        .Where(p => ImageExtensions.Contains(System.IO.Path.GetExtension(p), StringComparer.OrdinalIgnoreCase) && System.IO.File.Exists(p)).ToList();
                    foreach (var image in images)
                    {
                        var copy = viewModel.NewAttachmentPath(System.IO.Path.GetExtension(image).ToLowerInvariant());
                        System.IO.File.Copy(image, copy, overwrite: true);
                        viewModel.AddAttachment(copy);
                    }

                    if (images.Count > 0)
                    {
                        return;
                    }
                }

                if (await Avalonia.Input.Platform.ClipboardExtensions.TryGetBitmapAsync(clipboard) is { } bitmap)
                {
                    using (bitmap)
                    {
                        var path = viewModel.NewAttachmentPath();
                        bitmap.Save(path);
                        viewModel.AddAttachment(path);
                    }

                    return;
                }
            }
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            viewModel.ReportProblem($"The picture could not be attached: {e.Message}");
            return;
        }

        AssistantInputBox.Paste();
    }
}
