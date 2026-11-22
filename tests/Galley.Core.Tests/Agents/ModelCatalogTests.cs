using Galley.Agents.ClaudeCode;
using Galley.Core.Agents;
using Galley.Desktop.ViewModels;

namespace Galley.Core.Tests.Agents;

public sealed class ModelCatalogTests
{
    private const string CursorList = """
        Available models

        auto - Auto (default)
        composer-2.5 - Composer 2.5 (current)
        composer-2.5-fast - Composer 2.5 Fast
        gpt-5.3-codex - Codex 5.3
        gpt-5.3-codex-high - Codex 5.3 High
        gpt-5.3-codex-xhigh-fast - Codex 5.3 Extra High Fast
        claude-opus-5-5-low - Claude Opus 5.5 1M Low
        claude-opus-5-5-medium - Claude Opus 5.5 1M
        claude-opus-5-thinking-high - Claude Opus 5 1M Thinking
        claude-opus-5-thinking-high-fast - Claude Opus 5 1M Thinking Fast
        """;

    [Theory]
    [InlineData("claude-4.6-opus-max-thinking", "claude-4.6-opus", "max-thinking")]
    [InlineData("claude-4-sonnet-thinking", "claude-4-sonnet", "thinking")]
    [InlineData("gpt-5.6-sol-none", "gpt-5.6-sol", "none")]
    [InlineData("muse-spark-1.3-minimal", "muse-spark-1.3", "minimal")]
    [InlineData("gemini-3-flash", "gemini-3-flash", "")]
    public void Cursor_effort_is_read_from_every_way_its_ids_spell_it(string id, string model, string effort)
    {
        var only = Assert.Single(ModelCatalog.ParseCursor($"{id} - Name"));

        Assert.Equal((model, effort), (only.Id, only.Efforts.Single()));
    }

    [Fact]
    public void Cursor_models_that_differ_only_in_effort_become_one_model_with_efforts()
    {
        var models = ModelCatalog.ParseCursor(CursorList);

        Assert.Equal(["auto", "composer-2.5", "gpt-5.3-codex", "claude-opus-5-5", "claude-opus-5"], models.Select(m => m.Id));
        Assert.Equal(["", "fast"], models[1].Efforts);
        Assert.Equal(["", "high", "xhigh-fast"], models[2].Efforts);
        Assert.Equal(["low", "medium"], models[3].Efforts);
        Assert.Equal(["thinking-high", "thinking-high-fast"], models[4].Efforts);
    }

    [Fact]
    public void A_model_and_an_effort_are_kept_as_one_string_per_agent()
    {
        var cursor = ModelCatalog.ParseCursor(CursorList);

        Assert.Equal("claude-opus-5-5-medium", ModelCatalog.Compose(AgentNames.Cursor, "claude-opus-5-5", "medium"));
        Assert.Equal(("claude-opus-5-5", "medium"), ModelCatalog.Decompose(AgentNames.Cursor, "claude-opus-5-5-medium", cursor));
        Assert.Equal(("some-new-model-high", ""), ModelCatalog.Decompose(AgentNames.Cursor, "some-new-model-high", cursor)); // not listed: taken as typed

        Assert.Equal("claude-opus-5-5@high", ModelCatalog.Compose(AgentNames.ClaudeCode, "claude-opus-5-5", "high"));
        Assert.Equal("sonnet", ModelCatalog.Compose(AgentNames.ClaudeCode, "sonnet", ""));
        Assert.Equal(("claude-opus-5-5", "high"), ModelCatalog.Decompose(AgentNames.ClaudeCode, "claude-opus-5-5@high", []));
        Assert.Equal(("", "max"), ModelCatalog.Decompose(AgentNames.ClaudeCode, "@max", [])); // default model, more effort
    }

    [Theory]
    [InlineData("claude-opus-5-5@high", "claude-opus-5-5", "high")]
    [InlineData("sonnet", "sonnet", null)]
    [InlineData("@low", null, "low")]
    public void Claude_code_gets_the_model_and_the_effort_as_two_flags(string spec, string? model, string? effort)
    {
        var request = new AgentRunRequest { RunId = "r", Prompt = "p", WorkingDirectory = ".", Model = spec };

        var args = new ClaudeCodeAdapter(new ClaudeCodeOptions()).BuildStartInfo(request, Guid.Empty).ArgumentList.ToList();

        Assert.Equal(model, args.Contains("--model") ? args[args.IndexOf("--model") + 1] : null);
        Assert.Equal(effort, args.Contains("--effort") ? args[args.IndexOf("--effort") + 1] : null);
    }

    [Theory]
    [InlineData(@"%USERPROFILE%\bin;C:\tools", true, @"%USERPROFILE%\bin;C:\tools;C:\Apps\Galley\current")]
    [InlineData(@"C:\tools;C:\Apps\Galley\current\", true, @"C:\tools;C:\Apps\Galley\current")] // already there: once, not twice
    [InlineData(@"%USERPROFILE%\bin;c:\apps\galley\CURRENT;C:\tools", false, @"%USERPROFILE%\bin;C:\tools")]
    [InlineData("", true, @"C:\Apps\Galley\current")]
    public void The_installer_changes_only_its_own_entry_of_the_path(string path, bool present, string expected) =>
        Assert.Equal(expected, Galley.Desktop.Services.AppUpdates.WithEntry(path, @"C:\Apps\Galley\current\", present));

    [Fact]
    public void A_pick_edits_the_one_string_and_follows_the_agent()
    {
        var (agent, spec) = (AgentNames.ClaudeCode, "claude-opus-5-5@high");
        var cursor = ModelCatalog.ParseCursor(CursorList);
        var pick = new ModelPickViewModel(() => agent, () => spec, v => spec = v, a => a == AgentNames.Cursor ? cursor : ModelCatalog.ClaudeCode, "off");

        Assert.Equal(("claude-opus-5-5", "high"), (pick.Model, pick.Effort));
        Assert.Contains("claude-fable-5-2", pick.Models);
        Assert.Contains("off", pick.Models);

        pick.Effort = "max";
        Assert.Equal("claude-opus-5-5@max", spec);
        pick.Effort = ModelPickViewModel.DefaultEffort;
        Assert.Equal("claude-opus-5-5", spec);
        pick.Model = "off";
        Assert.Equal(("off", ModelPickViewModel.DefaultEffort), (spec, pick.Effort));

        (agent, spec) = (AgentNames.Cursor, "");
        pick.Refresh();
        Assert.Equal(["auto", "composer-2.5", "gpt-5.3-codex", "claude-opus-5-5", "claude-opus-5", "off"], pick.Models);

        pick.Model = "claude-opus-5-5"; // has no default effort: one of its own is taken
        Assert.Equal(("medium", "claude-opus-5-5-medium"), (pick.Effort, spec));
        pick.Model = "composer-2.5";
        Assert.Equal((ModelPickViewModel.DefaultEffort, "composer-2.5"), (pick.Effort, spec));
        pick.Effort = "fast";
        Assert.Equal("composer-2.5-fast", spec);
    }
}
