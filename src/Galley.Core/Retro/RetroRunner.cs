using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Tickets;

namespace Galley.Core.Retro;

/// <summary>
/// Runs a retro: a read-only agent reads the evidence of a project's recent runs, names a cause for each
/// failure and proposes at most three changes, each backed by runs. Nothing is changed here; the owner
/// accepts or rejects every proposal.
/// </summary>
public sealed class RetroRunner(IEventLog eventLog, IAgentAdapter adapter, string galleyHome)
{
    public const int MaxProposals = 3;

    public static readonly string[] SettingKeys = ["allow", "setup", "check", "model", "agent", "review_model", "review_agent", "time_limit_minutes", "budget_usd"];

    public const string Schema = """
        {"type":"object","properties":{
          "causes":{"type":"array","items":{"type":"object","properties":{
            "run":{"type":"string","description":"run id"},
            "cause":{"type":"string","enum":["spec_gap","missing_context","missing_procedure","missing_check","environment","model_limit"]},
            "note":{"type":"string","description":"one sentence: what went wrong"}},
            "required":["run","cause","note"]}},
          "proposals":{"type":"array","maxItems":3,"items":{"type":"object","properties":{
            "title":{"type":"string"},
            "layer":{"type":"string","enum":["instructions","settings","process"]},
            "cause":{"type":"string","enum":["spec_gap","missing_context","missing_procedure","missing_check","environment","model_limit"]},
            "change":{"type":"string","description":"instructions: the exact text to add to .galley/instructions.md (say what to remove, if anything); settings or process: what to change"},
            "setting":{"type":"object","description":"only for layer settings","properties":{
              "key":{"type":"string","enum":["allow","setup","check","model","agent","review_model","review_agent","time_limit_minutes","budget_usd"]},
              "op":{"type":"string","enum":["set","add","remove"]},
              "value":{"type":"string"}},
              "required":["key","op","value"]},
            "evidence":{"type":"array","items":{"type":"string"},"description":"ids of the runs that show the problem, at least two"},
            "expected_effect":{"type":"string","description":"a measurable effect, e.g. fewer rounds or no refused git commands"}},
            "required":["title","layer","cause","change","evidence","expected_effect"]}},
          "summary":{"type":"string","description":"two or three sentences"}},
          "required":["causes","proposals","summary"]}
        """;

    public async IAsyncEnumerable<RunEvent> RunAsync(
        string projectPath,
        IReadOnlyList<Runs.RunSummary> runs,
        IReadOnlyDictionary<string, IReadOnlyList<string>> intentByTicket,
        string? model,
        decimal? maxBudgetUsd,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var retroId = $"retro-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        var runIds = runs.Select(r => r.RunId).ToList();

        var started = new RetroStarted
        {
            RunId = retroId, ProjectPath = projectPath, Agent = adapter.Name, Model = model, RunIds = runIds,
            HostProcessId = Environment.ProcessId,
        };
        await eventLog.AppendAsync(started, CancellationToken.None);
        yield return started;

        var (instructions, _) = ProjectInstructions.Read(projectPath);
        var request = new AgentRunRequest
        {
            RunId = retroId,
            Prompt = BuildPrompt(RetroEvidence.Build(runs, intentByTicket), instructions),
            WorkingDirectory = projectPath,
            Model = model,
            MaxBudgetUsd = maxBudgetUsd,
            NativeLogPath = Path.Combine(galleyHome, "retros", retroId, "native.ndjson"),
            ReadOnly = true,
            OutputSchema = Schema,
        };

        RunFinished? end = null;
        decimal? cost = null;
        long tokens = 0;
        var actualModel = model;
        await foreach (var @event in adapter.RunAsync(request, cancellationToken).WithCancellation(CancellationToken.None))
        {
            switch (@event)
            {
                case AgentSessionStarted { Model: { } m }: actualModel = m; break;
                case UsageReported u: (cost, tokens) = (u.CostUsd, u.InputTokens + u.OutputTokens); break;
                case RunFinished f: end = f; break;
            }
        }

        var finished = end is { Outcome: RunOutcome.Completed, Summary: { Length: > 0 } json }
            ? Parse(retroId, projectPath, adapter.Name, actualModel, json, runs.Select(r => (r.RunId, r.TicketId)).ToList()) with { CostUsd = cost, Tokens = tokens }
            : new RetroFinished
            {
                RunId = retroId, ProjectPath = projectPath, Agent = adapter.Name, Model = actualModel, CostUsd = cost, Tokens = tokens,
                Error = cancellationToken.IsCancellationRequested ? "Stopped." : end?.Error ?? "The agent ended without an answer.",
            };
        await eventLog.AppendAsync(finished, CancellationToken.None);
        yield return finished;
    }

    public static string BuildPrompt(string evidence, string? instructions) =>
        new StringBuilder()
            .AppendLine("You are running a retrospective of AI coding agents' work on this project. You can only read; change nothing.")
            .AppendLine("Below is what happened in the recent runs, taken from Galley's event log: rounds, the owner's notes when sending")
            .AppendLine("work back, the project's check, a second agent's review against the ticket's intent, the owner's decisions,")
            .AppendLine("refused tool calls, failures and cost.")
            .AppendLine()
            .AppendLine("1. Give every failure one cause (a red check, a send back, a dropped ticket, an intent line not met, a real")
            .AppendLine("   finding, refused tools, a failed run). Causes and where their fix belongs:")
            .AppendLine("   - spec_gap: the code matches the ticket, not the intent → better tickets")
            .AppendLine("   - missing_context: the agent did not know a convention or a trap → project instructions")
            .AppendLine("   - missing_procedure: the agent knew the goal but got the steps wrong → project instructions (a procedure)")
            .AppendLine("   - missing_check: a defect passed the checks → a new test or check command")
            .AppendLine("   - environment: missing tools, dependencies or permissions, flaky tests → settings (allow, setup, check)")
            .AppendLine("   - model_limit: too large or too vague for the model in the role → settings (model, agent) or smaller tickets")
            .AppendLine($"2. Propose at most {MaxProposals} changes, the ones with the biggest effect. Each must cite at least two runs as")
            .AppendLine("   evidence (by run id), name its layer and state a measurable expected effect. Layers:")
            .AppendLine($"   - instructions: text for {ProjectInstructions.RelativePath}, which every agent gets in its prompt. Short, concrete")
            .AppendLine("     rules; never repeat what the instructions already say. Put the exact text to add in `change`.")
            .AppendLine($"   - settings: one project setting in `setting` (keys: {string.Join(", ", SettingKeys)}). For allow, values")
            .AppendLine("     use Claude Code syntax, e.g. Bash(git log:*); keep them as narrow as the evidence needs. setup is the command")
            .AppendLine("     Galley runs in a new worktree before the agent starts, e.g. npm ci when the agent lacked node_modules.")
            .AppendLine("   - process: how the owner writes tickets or reviews, or how Galley works; advice only.")
            .AppendLine("   When the evidence starts with \"By agent profile\", compare the profiles on like work first. A profile is a named way")
            .AppendLine("   of doing a ticket (agent, model, budget, an instruction of its own) that only the owner changes: when one fails where")
            .AppendLine("   another does not, say so as a process proposal that names the profile and what to change in it.")
            .AppendLine("   Propose nothing for one-off accidents. Fewer, well-founded proposals are better than many. No proposals is fine.")
            .AppendLine()
            .AppendLine(string.IsNullOrWhiteSpace(instructions)
                ? $"The project has no {ProjectInstructions.RelativePath} yet."
                : $"The current {ProjectInstructions.RelativePath}:\n{instructions.Trim()}")
            .AppendLine()
            .AppendLine("# Evidence")
            .AppendLine()
            .AppendLine(evidence)
            .ToString().TrimEnd();

    /// <summary>
    /// Reads the agent's answer. Causes and evidence are kept only for runs the retro looked at; at most
    /// three proposals; a settings proposal without a usable setting becomes advice (process).
    /// </summary>
    public static RetroFinished Parse(
        string retroId, string projectPath, string agent, string? model, string json, IReadOnlyList<(string RunId, string TicketId)> runs)
    {
        var known = runs.ToDictionary(r => r.RunId, r => r.TicketId);
        try
        {
            using var doc = ParseObject(json);
            var root = doc.RootElement;

            var causes = Array(root, "causes")
                .Select(c => (Run: Text(c, "run"), Cause: CauseOf(Text(c, "cause")), Note: Text(c, "note")))
                .Where(c => c.Run is not null && known.ContainsKey(c.Run) && c.Cause is not null)
                .Select(c => new FailureCause { RunId = c.Run!, TicketId = known[c.Run!], Cause = c.Cause!.Value, Note = c.Note })
                .ToList();

            var proposals = Array(root, "proposals").Take(MaxProposals).Select((p, i) =>
            {
                var setting = p.TryGetProperty("setting", out var s) && s.ValueKind == JsonValueKind.Object
                    && Text(s, "key") is { } key && SettingKeys.Contains(key) && Text(s, "op") is "set" or "add" or "remove"
                        ? new SettingChange { Key = key, Op = Text(s, "op")!, Value = Text(s, "value") ?? "" }
                        : null;
                var layer = Text(p, "layer") switch
                {
                    "instructions" => ProposalLayer.Instructions,
                    "settings" when setting is not null => ProposalLayer.Settings,
                    _ => ProposalLayer.Process,
                };
                return new RetroProposal
                {
                    Id = $"P{i + 1}",
                    Title = Text(p, "title") ?? "(untitled)",
                    Layer = layer,
                    Cause = CauseOf(Text(p, "cause")),
                    Change = Text(p, "change") ?? "",
                    Setting = layer == ProposalLayer.Settings ? setting : null,
                    Evidence = Array(p, "evidence").Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                        .Where(e => e is not null && known.ContainsKey(e)).Select(e => e!).Distinct().ToList(),
                    ExpectedEffect = Text(p, "expected_effect"),
                };
            }).ToList();

            return new RetroFinished
            {
                RunId = retroId, ProjectPath = projectPath, Agent = agent, Model = model,
                Causes = causes, Proposals = proposals, Summary = Text(root, "summary"),
            };
        }
        catch (JsonException)
        {
            return new RetroFinished { RunId = retroId, ProjectPath = projectPath, Agent = agent, Model = model, Error = "The retro's answer was not valid JSON." };
        }
    }

    public static FailureCauseKind? CauseOf(string? value) => value switch
    {
        "spec_gap" => FailureCauseKind.SpecGap,
        "missing_context" => FailureCauseKind.MissingContext,
        "missing_procedure" => FailureCauseKind.MissingProcedure,
        "missing_check" => FailureCauseKind.MissingCheck,
        "environment" => FailureCauseKind.Environment,
        "model_limit" => FailureCauseKind.ModelLimit,
        _ => null,
    };

    private static JsonDocument ParseObject(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            var (start, end) = (text.IndexOf('{'), text.LastIndexOf('}'));
            if (start < 0 || end <= start)
            {
                throw;
            }

            return JsonDocument.Parse(text[start..(end + 1)]);
        }
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;
}
