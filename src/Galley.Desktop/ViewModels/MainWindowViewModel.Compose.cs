using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Runs;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Writing to the Assistant: "@" offers the things on screen by name (tickets, retro proposals, projects), so the
/// owner points at exactly one of them; a pasted image goes along with the message as a file the Assistant reads.
/// </summary>
public sealed partial class MainWindowViewModel
{
    public const int MaxMentions = 8;

    /// <summary>What "@…" at the end of the message matches now; empty when no "@" is being typed.</summary>
    public ObservableCollection<MentionViewModel> Mentions { get; } = [];

    public bool IsMentionOpen => Mentions.Count > 0;

    /// <summary>The "@word" being typed at the end of the message (the caret is assumed to be there), or -1.</summary>
    private int MentionStart()
    {
        var at = AssistantInput.LastIndexOf('@');
        return at >= 0 && (at == 0 || char.IsWhiteSpace(AssistantInput[at - 1])) && !AssistantInput.AsSpan(at).ContainsAny(' ', '\n', '\r') ? at : -1;
    }

    partial void OnAssistantInputChanged(string value) => RefreshMentions();

    private void RefreshMentions()
    {
        var at = MentionStart();
        var wanted = at < 0 ? [] : MentionCandidates(AssistantInput[(at + 1)..]).Take(MaxMentions).ToList();
        if (!wanted.Select(m => m.Insert).SequenceEqual(Mentions.Select(m => m.Insert)))
        {
            Mentions.Clear();
            foreach (var mention in wanted)
            {
                Mentions.Add(mention);
            }
        }

        MentionIndex = 0;
        MarkMention();
        OnPropertyChanged(nameof(IsMentionOpen));
    }

    /// <summary>Tickets of the project on screen first, then what waits for the owner there, then the other projects' tickets and the projects.</summary>
    private IEnumerable<MentionViewModel> MentionCandidates(string typed)
    {
        bool Fits(params string?[] words) => typed.Length == 0 || words.Any(w => w?.Contains(typed, StringComparison.OrdinalIgnoreCase) == true);
        var here = SelectedProject;
        foreach (var project in Projects.OrderBy(p => p == here ? 0 : 1))
        {
            var local = project == here || Projects.Count == 1;
            foreach (var item in project.Items.OrderBy(i => i.State == TicketState.Done || i.State == TicketState.Dropped ? 1 : 0).ThenBy(i => i.TicketId, StringComparer.OrdinalIgnoreCase))
            {
                if (Fits(item.TicketId, item.Title))
                {
                    yield return new MentionViewModel(item.TicketId, $"{item.Title} · {(local ? "" : project.Name + " · ")}{item.State.ToString().ToLowerInvariant()}",
                        local ? item.TicketId : $"{item.TicketId} in {project.Name}");
                }
            }

            foreach (var row in project.Rows.Where(r => r.IsProposalRow))
            {
                if (Fits(row.TicketId, row.Title))
                {
                    yield return new MentionViewModel(row.TicketId ?? "proposal", row.Title ?? "", $"retro proposal {row.TicketId} of {project.Name} (\"{row.Title}\")");
                }
            }
        }

        foreach (var project in Projects.Where(p => Fits(p.Name)))
        {
            yield return new MentionViewModel(project.Name, "project", $"the project {project.Name}");
        }
    }

    private int MentionIndex { get; set; }

    private void MarkMention()
    {
        for (var i = 0; i < Mentions.Count; i++)
        {
            Mentions[i].IsMarked = i == MentionIndex;
        }
    }

    /// <summary>Up and Down in the list.</summary>
    public void MoveMention(int by)
    {
        if (Mentions.Count > 0)
        {
            MentionIndex = (MentionIndex + by + Mentions.Count) % Mentions.Count;
            MarkMention();
        }
    }

    /// <summary>Enter or Tab: the marked one. Returns false when no list is open.</summary>
    public bool PickMarkedMention()
    {
        if (Mentions.Count == 0)
        {
            return false;
        }

        PickMention(Mentions[Math.Min(MentionIndex, Mentions.Count - 1)]);
        return true;
    }

    /// <summary>Puts the picked thing's name in place of the "@…" being typed.</summary>
    [RelayCommand]
    private void PickMention(MentionViewModel? mention)
    {
        var at = MentionStart();
        if (mention is null || at < 0)
        {
            return;
        }

        AssistantInput = AssistantInput[..at] + mention.Insert + " ";
        MentionPicked?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Escape: the "@" stays as typed, the list goes.</summary>
    public void CloseMentions()
    {
        Mentions.Clear();
        OnPropertyChanged(nameof(IsMentionOpen));
    }

    /// <summary>The text changed under the owner's caret: the window puts the caret at its end.</summary>
    public event EventHandler? MentionPicked;

    // ── Images ────────────────────────────────────────────────────────────────

    /// <summary>Images pasted into the message, sent along with it as files.</summary>
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Where pasted images are kept until the message is sent (in Galley's own folder, next to its settings).</summary>
    private string AttachmentsFolder => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_configPath))!, "assistant", "attachments");

    /// <summary>A file name for an image about to be pasted; the window saves the picture there and then calls <see cref="AddAttachment"/>.</summary>
    public string NewAttachmentPath(string extension = ".png")
    {
        Directory.CreateDirectory(AttachmentsFolder);
        return Path.Combine(AttachmentsFolder, $"image-{_now().ToLocalTime():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("n")[..4]}{extension}");
    }

    public void AddAttachment(string path)
    {
        Attachments.Add(new AttachmentViewModel($"image {Attachments.Count + 1}", path));
        NotifyAttachments();
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentViewModel? attachment)
    {
        if (attachment is not null && Attachments.Remove(attachment))
        {
            TryDelete(attachment.Path);
            NotifyAttachments();
        }
    }

    private void NotifyAttachments()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSendToAssistant));
    }

    /// <summary>
    /// The message as it is sent: the text, and the images moved into the conversation's own folder (the Assistant
    /// works there, so it may read them) and listed by path.
    /// </summary>
    private string MessageWithAttachments(string conversationId)
    {
        var text = AssistantInput.Trim();
        if (Attachments.Count == 0)
        {
            return text;
        }

        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_configPath))!, "assistant", conversationId, "images");
        var paths = new List<string>();
        foreach (var attachment in Attachments)
        {
            var target = Path.Combine(folder, Path.GetFileName(attachment.Path));
            try
            {
                Directory.CreateDirectory(folder);
                File.Move(attachment.Path, target, overwrite: true);
                paths.Add(target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                paths.Add(attachment.Path); // it stays where it was pasted; the path is still the picture
            }
        }

        Attachments.Clear();
        NotifyAttachments();
        return (text.Length > 0 ? text : "Look at the attached image.")
            + $"\n\n[The owner attached {(paths.Count == 1 ? "an image" : $"{paths.Count} images")}; open {(paths.Count == 1 ? "it" : "them")} with Read before answering:\n"
            + string.Join("\n", paths) + "]";
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a leftover picture in Galley's folder is harmless
        }
    }
}

/// <summary>One thing "@" offers: its short name, a line about it, and the words that go into the message.</summary>
public sealed partial class MentionViewModel(string name, string about, string insert) : ObservableObject
{
    public string Name { get; } = name;
    public string About { get; } = about;
    public string Insert { get; } = insert;

    /// <summary>The one Enter would pick.</summary>
    [ObservableProperty] public partial bool IsMarked { get; set; }
}

/// <summary>An image pasted into a message to the Assistant.</summary>
public sealed record AttachmentViewModel(string Name, string Path);
