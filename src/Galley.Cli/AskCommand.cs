using System.Globalization;
using System.Text.Json;
using Galley.Agents.ClaudeCode;
using Galley.Core;
using Galley.Core.Agents;
using Galley.Core.Assistant;
using Galley.Core.Events;

namespace Galley.Cli;

/// <summary>
/// <c>galley ask</c>: one turn of a conversation with the Assistant. The owner's message and the answer go
/// to the event log (the app shows them); the Assistant is an agent that only has Galley's MCP tools.
/// </summary>
public static class AskCommand
{
    private const string Usage = """
        usage: galley ask [options] <message>

        Asks the Assistant: it reads Galley's state and can ask for actions (draft a ticket, start or stop
        a run, send back, open a pull request, run a retro). Every action waits for your approval in the app.

          --conversation <id>  continue a conversation (default: a new one; its id is printed)
          --agent <name>       claude-code (default) or cursor
          --model <name>       the Assistant's model (default: sonnet on Claude Code, Cursor's own default on Cursor)
          --recorded           the message is already in the log (the app wrote it); only answer it
          --budget <usd>       spending limit for this answer (default: none; 0 = none; Claude Code only, Cursor reports no cost)
        """;

    public const string DefaultModel = Galley.Core.Assistant.AssistantDefaults.Model;

    public static async Task<int> RunAsync(string[] args)
    {
        string? conversationId = null, model = null;
        var agent = AgentNames.ClaudeCode;
        var recorded = false;
        decimal? budget = null; // no limit per answer: an answer cut off halfway is worth nothing
        var words = new List<string>();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--conversation": conversationId = Value(); break;
                    case "--model": model = Value(); break;
                    case "--recorded": recorded = true; break;
                    case "--agent":
                        agent = Value();
                        if (!AgentNames.All.Contains(agent))
                        {
                            throw new ArgumentException($"unknown agent '{agent}' (known: {string.Join(", ", AgentNames.All)})");
                        }

                        break;
                    case "--budget":
                        budget = Galley.Core.Runs.Usd.TryParseLimit(Value(), out var b)
                            ? b : throw new ArgumentException("--budget must be a number (0 = no limit)");
                        break;
                    case "--help" or "-h": Console.Error.WriteLine(Usage); return 2;
                    case "--": words.AddRange(args[(i + 1)..]); i = args.Length; break;
                    default: words.Add(args[i]); break;
                }
            }

            if (words.Count == 0)
            {
                throw new ArgumentException("no message given");
            }
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }

        if (conversationId is not null && (conversationId.Length > 80 || conversationId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
        {
            Console.Error.WriteLine("error: a conversation id is letters, digits and dashes only (it names a folder in Galley's home)");
            return 2;
        }

        conversationId ??= AssistantProjection.NewConversationId();
        model ??= agent == AgentNames.ClaudeCode ? DefaultModel : null;
        var message = string.Join(' ', words).Trim();

        var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
        var assistant = new AssistantProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            assistant.Apply(stored);
        }

        var session = assistant.Find(conversationId)?.SessionFor(agent); // another agent starts its own session and does not know the earlier turns
        if (!recorded)
        {
            await eventLog.AppendAsync(new AssistantMessage { RunId = conversationId, Role = "owner", Text = message });
        }

        var workspace = Path.Combine(GalleyPaths.Home, "assistant", conversationId);
        Directory.CreateDirectory(workspace);
        var mcpConfig = Path.Combine(workspace, "mcp.json");
        await File.WriteAllTextAsync(mcpConfig, McpConfig(conversationId));

        var config = await Galley.Core.Projects.GalleyConfig.LoadAsync(GalleyPaths.Config);
        var request = new AgentRunRequest
        {
            RunId = conversationId,
            Prompt = session is null ? AssistantPrompt.Preamble + "\n\n" + message : message,
            WorkingDirectory = workspace,
            Model = model,
            MaxBudgetUsd = budget,
            NativeLogPath = Path.Combine(workspace, "native.ndjson"),
            McpConfigPath = mcpConfig,
            // The Assistant may read the code of the registered projects (to plan work and draft tickets), never change it.
            ReadableDirectories = [.. config.Projects.Select(p => p.Path).Where(Directory.Exists)],
            ResumeSessionId = session,
            StandingRule = AssistantPrompt.LanguageRule,
        };

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        string? sessionId = session, actualModel = model;
        decimal? cost = null;
        long tokens = 0;
        RunFinished? end = null;
        var adapter = agent == AgentNames.ClaudeCode ? new ClaudeCodeAdapter(new ClaudeCodeOptions()) : AgentFactory.Create(agent, config, []);
        await foreach (var e in adapter.RunAsync(request, stop.Token))
        {
            switch (e)
            {
                case AgentSessionStarted s: (sessionId, actualModel) = (s.SessionId, s.Model ?? model); break;
                case UsageReported u: (cost, tokens) = (u.CostUsd, u.InputTokens + u.OutputTokens); break;
                case RunFinished f: end = f; break;
            }
        }

        var ok = end is { Outcome: RunOutcome.Completed, Summary: { Length: > 0 } };
        var reply = new AssistantMessage
        {
            RunId = conversationId,
            Role = "assistant",
            Text = ok ? end!.Summary!.Trim() : "",
            Error = ok ? null : end?.Error ?? (stop.IsCancellationRequested ? "Stopped." : "The Assistant ended without an answer."),
            SessionId = sessionId,
            Agent = agent,
            Model = actualModel,
            CostUsd = cost,
            Tokens = tokens,
        };
        await eventLog.AppendAsync(reply);

        Console.WriteLine($"[{conversationId}]");
        Console.WriteLine(ok ? reply.Text : $"error: {reply.Error}");
        return ok ? 0 : 1;
    }

    /// <summary>Starts this very galley program as the MCP server, with the conversation the requests belong to.</summary>
    private static string McpConfig(string conversationId)
    {
        var self = Environment.ProcessPath ?? "galley";
        var viaDotnet = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        var args = viaDotnet ? new[] { typeof(AskCommand).Assembly.Location, "mcp" } : ["mcp"];
        return JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["galley"] = new
                {
                    command = self,
                    args,
                    env = new Dictionary<string, string> { ["GALLEY_HOME"] = GalleyPaths.Home, ["GALLEY_CONVERSATION"] = conversationId },
                },
            },
        });
    }
}
