using Avalonia.Controls;
using Galley.Desktop.ViewModels;

namespace Galley.Desktop.Controls;

/// <summary>
/// The agent, model and effort choice as one button with a menu. Its DataContext is a <see cref="ModelPickViewModel"/>.
/// The lists only show the choice; a click is what changes it, so a model that is typed and stands in no list is
/// never wiped by a list having nothing selected.
/// </summary>
public partial class ModelMenu : UserControl
{
    public ModelMenu()
    {
        InitializeComponent();
    }

    private void OnAgentPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is string agent && DataContext is ModelPickViewModel pick && pick.Agent != agent)
        {
            pick.Agent = agent;
        }
    }

    private void OnModelPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is string model && DataContext is ModelPickViewModel pick && pick.Model != model)
        {
            pick.Model = model;
            Chip.Flyout?.Hide();
        }
    }
}
