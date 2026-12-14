using Galley.Core.Events;
using Galley.Core.Planning;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Planning;

public sealed class WorkPlanTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);
    private const string Project = "/p";

    private static WorkPlanProposed Proposal(string id = "plan-1", decimal budget = 10m, int parallel = 3, params PlanTicket[] tickets) => new()
    {
        RunId = id, OccurredAt = T0, ProjectPath = Project, Goal = "Add an export", BudgetUsd = budget, MaxParallel = parallel,
        Tickets = tickets.Length > 0 ? tickets : [Ticket("api"), Ticket("ui"), Ticket("docs", dependsOn: ["api", "ui"])],
    };

    private static PlanTicket Ticket(string key, decimal? budget = 2m, params string[] dependsOn) =>
        new() { Key = key, Title = "Do " + key, Intent = ["works"], DependsOn = dependsOn, BudgetUsd = budget };

    private static WorkPlanState Approved(WorkPlanProposed proposal, bool started = true)
    {
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, proposal));
        projection.Apply(new StoredEvent(2, new WorkPlanDecided
        {
            RunId = proposal.RunId, OccurredAt = T0.AddMinutes(1), Approved = true, DecidedBy = "desktop",
            TicketIds = proposal.Tickets.Select((t, i) => (t.Key, Id: $"T-{i + 1:000}")).ToDictionary(x => x.Key, x => x.Id),
        }));
        if (started)
        {
            projection.Apply(new StoredEvent(3, new WorkPlanStarted { RunId = proposal.RunId, OccurredAt = T0.AddMinutes(2), StartedBy = "desktop" }));
        }

        return projection.Approved(Project)!;
    }

    private static PlanItem Item(string id, TicketState state) => new() { TicketId = id, Title = id, State = state };

    private static RunSummary Run(string ticket, RunStatus status, decimal? cost = null, decimal? budget = null) => new()
    {
        RunId = "r-" + ticket, TicketId = ticket, TicketTitle = ticket, Agent = "claude-code", WorkingDirectory = Project,
        StartedAt = T0.AddMinutes(5), Status = status, CostUsd = cost, BudgetUsd = budget,
    };

    private static WorkPlanProgress Progress(WorkPlanState plan, PlanItem[] items, params RunSummary[] runs) =>
        WorkPlanProgress.Of(plan, items, runs, _ => true, defaultTicketBudget: 1m);

    [Fact]
    public void A_new_proposal_replaces_the_one_that_still_waits_and_decisions_are_remembered()
    {
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, Proposal("plan-1")));
        projection.Apply(new StoredEvent(2, Proposal("plan-2")));

        Assert.Equal("plan-2", projection.Pending(Project)!.Id);
        Assert.True(projection.Find("plan-1")!.Superseded);
        Assert.Null(projection.Approved(Project));

        projection.Apply(new StoredEvent(3, new WorkPlanDecided { RunId = "plan-2", OccurredAt = T0, Approved = true, DecidedBy = "desktop" }));
        Assert.Null(projection.Pending(Project));
        Assert.Equal("plan-2", projection.Approved(Project)!.Id);

        projection.Apply(new StoredEvent(4, new WorkPlanCancelled { RunId = "plan-2", OccurredAt = T0, CancelledBy = "desktop" }));
        Assert.Null(projection.Approved(Project));
    }

    [Fact]
    public void Tickets_without_dependencies_start_first_and_a_dependent_one_only_after_its_dependencies_are_merged()
    {
        var plan = Approved(Proposal());
        PlanItem[] fresh = [Item("T-001", TicketState.Planned), Item("T-002", TicketState.Planned), Item("T-003", TicketState.Planned)];

        var start = Progress(plan, fresh);
        Assert.Equal(["T-001", "T-002"], start.Startable(1m).Select(t => t.TicketId));
        Assert.Equal(PlanTicketStatus.Waiting, start.Tickets[2].Status);

        // A ticket that could not be started a moment ago is passed over, and the next one is not held up by it.
        Assert.Equal(["T-002"], start.Startable(1m, skip: ["T-001"]).Select(t => t.TicketId));
        Assert.Equal(["T-001", "T-002"], start.Tickets[2].WaitsFor);

        var oneMerged = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.NeedsYou), Item("T-003", TicketState.Planned)]);
        Assert.Empty(oneMerged.Startable(1m)); // finished is not merged: the owner's merge sets the pace
        Assert.Equal(["T-002"], oneMerged.Tickets[2].WaitsFor);

        var bothMerged = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Done), Item("T-003", TicketState.Planned)]);
        Assert.Equal(["T-003"], bothMerged.Startable(1m).Select(t => t.TicketId));
        Assert.Equal(2, bothMerged.Merged);
        Assert.False(bothMerged.IsFinished);
    }

    [Fact]
    public void What_the_owner_approved_is_the_plan_also_when_he_changed_models_and_budgets()
    {
        var proposal = Proposal();
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, proposal));
        projection.Apply(new StoredEvent(2, new WorkPlanDecided
        {
            RunId = proposal.RunId, OccurredAt = T0, Approved = true, DecidedBy = "desktop", BudgetUsd = 12m,
            Tickets = [proposal.Tickets[0] with { Model = "claude-opus-5-5@high", BudgetUsd = 4m }, proposal.Tickets[1], proposal.Tickets[2]],
        }));

        var plan = projection.Approved(Project)!.Proposed;
        Assert.Equal((12m, "claude-opus-5-5@high", 4m), (plan.BudgetUsd, plan.Tickets[0].Model, plan.Tickets[0].BudgetUsd));

        // Tickets that are not the proposal's are not taken: an approval cannot bring in other work.
        var other = new WorkPlanProjection();
        other.Apply(new StoredEvent(1, proposal));
        other.Apply(new StoredEvent(2, new WorkPlanDecided { RunId = proposal.RunId, OccurredAt = T0, Approved = true, DecidedBy = "desktop", Tickets = [Ticket("else")] }));
        Assert.Equal(["api", "ui", "docs"], other.Approved(Project)!.Proposed.Tickets.Select(t => t.Key));
    }

    [Fact]
    public void An_approved_plan_starts_nothing_until_the_owner_starts_it()
    {
        PlanItem[] fresh = [Item("T-001", TicketState.Planned), Item("T-002", TicketState.Planned), Item("T-003", TicketState.Planned)];

        var approved = Progress(Approved(Proposal(), started: false), fresh);
        Assert.True(approved.IsActive);
        Assert.True(approved.WaitsForStart);
        Assert.Empty(approved.Startable(1m));
        Assert.Null(approved.Held(1m));

        var started = Progress(Approved(Proposal()), fresh);
        Assert.False(started.WaitsForStart);
        Assert.Equal(["T-001", "T-002"], started.Startable(1m).Select(t => t.TicketId));

        // Starting a plan that is not approved (or twice) changes nothing.
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, Proposal()));
        projection.Apply(new StoredEvent(2, new WorkPlanStarted { RunId = "plan-1", OccurredAt = T0, StartedBy = "desktop" }));
        Assert.Null(projection.Find("plan-1")!.Started);
    }

    [Fact]
    public void No_more_runs_at_once_than_the_plan_allows_counting_the_ones_being_started()
    {
        var plan = Approved(Proposal(parallel: 2, tickets: [Ticket("a"), Ticket("b"), Ticket("c"), Ticket("d")]));
        PlanItem[] items = [Item("T-001", TicketState.Running), Item("T-002", TicketState.Planned), Item("T-003", TicketState.Planned), Item("T-004", TicketState.Planned)];

        var progress = Progress(plan, items, Run("T-001", RunStatus.Running, cost: 0.5m, budget: 2m));

        Assert.Equal(["T-002"], progress.Startable(1m).Select(t => t.TicketId));
        Assert.Empty(progress.Startable(1m, starting: ["T-002"])); // its run is on the way: the slot is taken
    }

    [Fact]
    public void A_security_sensitive_ticket_cannot_have_its_review_off()
    {
        var plan = Proposal(tickets: [Ticket("login") with { Security = true, Review = "off" }, Ticket("docs") with { Review = "off" }]);

        Assert.Contains("ticket 'login' is security-sensitive and has its review off", Assert.Single(WorkPlanRules.Problems(plan)));
        Assert.Empty(WorkPlanRules.Problems(plan with { Tickets = [plan.Tickets[0] with { Review = null }, plan.Tickets[1]] }));
    }

    [Fact]
    public void The_lab_stopped_when_nothing_runs_and_only_the_owner_can_move_it()
    {
        var plan = Approved(Proposal(tickets: [Ticket("a"), Ticket("b", dependsOn: ["a"])]));
        WorkPlanProgress Of(TicketState first, WorkPlanState? p = null) => Progress(p ?? plan, [Item("T-001", first), Item("T-002", TicketState.Planned)]);
        string? Reason(WorkPlanProgress? progress, bool goal = false, bool waits = false, bool running = false, bool manager = true, string? checking = null, string? day = null) =>
            LabStop.Reason(progress, goal, waits, running, manager, 1m, checking is null ? new HashSet<string>() : new HashSet<string> { checking }, day);

        // It works, or can go on by itself: nothing to tell.
        Assert.Null(Reason(Of(TicketState.Running), running: true));
        Assert.Null(Reason(Of(TicketState.Planned)));                       // ready: the plan starts it
        Assert.Null(Reason(Of(TicketState.InReview), checking: "T-001"));   // GitHub still checks its pull request
        Assert.Null(Reason(Of(TicketState.NeedsYou, Approved(Proposal(), started: false)))); // never left to itself
        Assert.Null(Reason(null));

        // Only the owner can move it.
        Assert.Equal("T-001 waits for your decision", Reason(Of(TicketState.NeedsYou)));
        Assert.Equal("T-001 failed or stopped and is yours to decide", Reason(Of(TicketState.Failed)));
        Assert.Equal("today's budget holds the plan: Today's budget is used up", Reason(Of(TicketState.Planned), day: "Today's budget is used up."));
        var poor = Approved(Proposal(budget: 1m, tickets: [Ticket("a"), Ticket("b", dependsOn: ["a"])]));
        Assert.Contains("the plan's budget ($1.00) does not cover T-001", Reason(Of(TicketState.Planned, poor)));

        // A goal with no plan in progress: the manager plans the next step, unless nobody can.
        var finished = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Done)]);
        Assert.Null(Reason(finished, goal: true));
        Assert.Null(Reason(finished));
        Assert.Contains("waits for your approval", Reason(finished, goal: true, waits: true));
        Assert.Contains("\"Assistant as manager\" is off", Reason(null, goal: true, manager: false));
    }

    [Fact]
    public void The_plans_budget_covers_what_was_spent_what_running_work_may_spend_and_the_next_run()
    {
        var plan = Approved(Proposal(budget: 5m, tickets: [Ticket("a"), Ticket("b"), Ticket("c")]));
        PlanItem[] items = [Item("T-001", TicketState.Done), Item("T-002", TicketState.Running), Item("T-003", TicketState.Planned)];

        var progress = Progress(plan, items, Run("T-001", RunStatus.Completed, cost: 1.8m), Run("T-002", RunStatus.Running, cost: 0.5m, budget: 2m));

        Assert.Equal((2.3m, 1.5m), (progress.SpentUsd, progress.ReservedUsd)); // 5 - 2.3 - 1.5 = 1.2 left, T-003 may spend 2
        Assert.Empty(progress.Startable(1m));
        Assert.Contains("the plan's budget ($5.00) does not cover T-003", progress.Held(1m));
    }

    [Fact]
    public void Tickets_without_amounts_share_what_is_left_of_the_plans_budget_so_the_plan_keeps_to_what_was_approved()
    {
        // $5 for the plan: one ticket with $2 of its own, two without an amount.
        var plan = Approved(Proposal(budget: 5m, tickets: [Ticket("a"), Ticket("b", budget: null), Ticket("c", budget: null)]));
        PlanItem[] fresh = [Item("T-001", TicketState.Planned), Item("T-002", TicketState.Planned), Item("T-003", TicketState.Planned)];

        // All three may start together; the two without amounts get half each of what a's $2 leaves: $1.50.
        var start = Progress(plan, fresh).Startable(0m);
        Assert.Equal([("T-001", null), ("T-002", 1.5m), ("T-003", 1.5m)], start.Select(t => (t.TicketId, t.GrantUsd)));
        Assert.True(2m + start.Sum(t => t.GrantUsd ?? 0) <= 5m); // never more than the plan

        // a spent more than its share of luck: $2.60. b runs with its $1.50 held. What is left for c is what is really left.
        var later = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Running), Item("T-003", TicketState.Planned)],
            Run("T-001", RunStatus.Completed, cost: 2.6m), Run("T-002", RunStatus.Running, cost: 0.2m, budget: 1.5m));
        Assert.Equal(("T-003", 0.9m), later.Startable(0m).Select(t => (t.TicketId, t.GrantUsd!.Value)).Single());

        // A run that is being started and not in the log yet holds what it was given.
        var starting = Progress(plan, fresh).Startable(0m, starting: ["T-002"], startingAmounts: new Dictionary<string, decimal> { ["T-002"] = 1.5m });
        Assert.Equal([("T-001", null), ("T-003", 1.5m)], starting.Select(t => (t.TicketId, t.GrantUsd)));

        // Nothing worth starting with is left: it waits, and the plan says why.
        var used = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Done), Item("T-003", TicketState.Planned)],
            Run("T-001", RunStatus.Completed, cost: 3m), Run("T-002", RunStatus.Completed, cost: 1.98m));
        Assert.Empty(used.Startable(0m));
        Assert.Contains("is used up", used.Held(0m));
    }

    [Fact]
    public void A_ticket_without_an_amount_of_its_own_starts_while_anything_is_left_of_the_plans_budget()
    {
        var plan = Approved(Proposal(budget: 5m, tickets: [Ticket("a"), Ticket("b", budget: null)]));

        // Nothing sets a budget per run (0): the ticket is not held to an amount, only to the plan's budget not being used up.
        var some = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Planned)], Run("T-001", RunStatus.Completed, cost: 4.9m));
        Assert.Equal(["T-002"], some.Startable(0m).Select(t => t.TicketId));
        Assert.Null(some.Held(0m));

        var none = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Planned)], Run("T-001", RunStatus.Completed, cost: 5.2m));
        Assert.Empty(none.Startable(0m));
        Assert.Contains("the plan's budget ($5.00) is used up", none.Held(0m));
    }

    [Fact]
    public void A_plan_the_owner_left_without_a_limit_starts_by_slots_only_and_the_assistant_cannot_propose_one()
    {
        var plan = Approved(Proposal(budget: 0m, parallel: 2, tickets: [Ticket("a", budget: 99m), Ticket("b", budget: null), Ticket("c", budget: null)]));
        var progress = Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Planned), Item("T-003", TicketState.Planned)], Run("T-001", RunStatus.Completed, cost: 120m));

        // Whatever was spent: tickets without an amount run without one, as many as the slots allow.
        var start = progress.Startable(0m);
        Assert.Equal(["T-002", "T-003"], start.Select(t => t.TicketId));
        Assert.All(start, t => Assert.Null(t.GrantUsd));
        Assert.Null(progress.Held(0m));
        Assert.Equal("$120.00 spent · no limit", progress.SpentText);

        Assert.Empty(WorkPlanRules.Problems(Proposal(budget: 0m), byOwner: true));
        Assert.Contains("the plan's budget must be a positive amount in USD", WorkPlanRules.Problems(Proposal(budget: 0m)));
        Assert.NotEmpty(WorkPlanRules.Problems(Proposal(budget: -1m), byOwner: true));
    }

    [Fact]
    public void A_plans_setup_and_check_are_due_once_the_ticket_they_wait_for_is_merged_and_only_once()
    {
        var proposal = Proposal(tickets: [Ticket("skeleton"), Ticket("vault", dependsOn: ["skeleton"])]) with { Setup = "dotnet restore", Check = "dotnet test", CommandsFrom = "skeleton" };
        var plan = Approved(proposal);

        Assert.False(Progress(plan, [Item("T-001", TicketState.Running), Item("T-002", TicketState.Planned)]).CommandsDue);
        Assert.True(Progress(plan, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Planned)]).CommandsDue);
        Assert.True(Progress(Approved(proposal with { CommandsFrom = null }), [Item("T-001", TicketState.Planned), Item("T-002", TicketState.Planned)]).CommandsDue); // they work already

        // Written: never again, whatever the owner makes of them later.
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, proposal));
        projection.Apply(new StoredEvent(2, new WorkPlanDecided { RunId = proposal.RunId, OccurredAt = T0.AddMinutes(1), Approved = true, DecidedBy = "desktop", TicketIds = new Dictionary<string, string> { ["skeleton"] = "T-001", ["vault"] = "T-002" } }));
        projection.Apply(new StoredEvent(3, new WorkPlanCommandsSet { RunId = proposal.RunId, OccurredAt = T0.AddMinutes(9), Setup = "dotnet restore", Check = "dotnet test" }));
        Assert.False(Progress(projection.Find(proposal.RunId)!, [Item("T-001", TicketState.Done), Item("T-002", TicketState.Planned)]).CommandsDue);

        // What a plan may ask for: a shell tool and a command, never everything; commands_from is one of its tickets.
        Assert.Empty(WorkPlanRules.Problems(proposal with { Allow = ["Bash(dotnet:*)", "Bash(git rm:*)", "PowerShell(dotnet build)"] }));
        Assert.Equal(3, WorkPlanRules.Problems(proposal with { Allow = ["Bash", "Bash(*)", "Write(**)"] }).Count);
        Assert.Contains(WorkPlanRules.Problems(proposal with { CommandsFrom = "nope" }), p => p.Contains("not a ticket of the plan"));
        Assert.Contains(WorkPlanRules.Problems(proposal with { Setup = null, Check = null }), p => p.Contains("neither setup nor check"));
    }

    [Fact]
    public void A_goal_approves_only_the_managers_plans_that_fit_its_budget_and_ask_for_no_permissions()
    {
        var goal = new GoalState(new GoalSet { RunId = "goal-1", OccurredAt = T0, ProjectPath = Project, Text = "Stage 1 works", BudgetUsd = 20m, SetBy = "desktop" }, null);
        var plan = Proposal(budget: 8m) with { ConversationId = Galley.Core.Assistant.Delegation.ManagerConversationId("api", T0) };

        Assert.Null(Goals.Refusal(goal, 0m, plan));
        Assert.Contains("more than is left of the goal ($5.00)", Goals.Refusal(goal, 15m, plan));
        Assert.Contains("not proposed by the manager", Goals.Refusal(goal, 0m, plan with { ConversationId = "chat-1" }));
        Assert.Contains("new permissions are the owner's", Goals.Refusal(goal, 0m, plan with { Allow = ["Bash(dotnet:*)"] }));
        Assert.Contains("the goal has ended", Goals.Refusal(goal with { Ended = new GoalEnded { RunId = "goal-1", Reached = true, EndedBy = "assistant" } }, 0m, plan));

        // What was spent since the goal was set; one goal per project, the newer one takes its place.
        var runs = new[] { Run("T-001", RunStatus.Completed, cost: 3m) with { StartedAt = T0.AddMinutes(-5) }, Run("T-002", RunStatus.Completed, cost: 4m) };
        Assert.Equal(4m, Goals.SpentUsd(goal, runs, _ => true));
        var projection = new WorkPlanProjection();
        projection.Apply(new StoredEvent(1, goal.Set));
        projection.Apply(new StoredEvent(2, goal.Set with { RunId = "goal-2", Text = "Stage 2 works" }));
        Assert.Equal("goal-2", projection.Goal(Project)!.Id);
        projection.Apply(new StoredEvent(3, new GoalEnded { RunId = "goal-2", Reached = true, EndedBy = "assistant" }));
        Assert.Null(projection.Goal(Project));
    }

    [Fact]
    public void A_goal_said_to_be_reached_is_a_claim_until_the_acceptance_check_agrees()
    {
        var projection = new WorkPlanProjection();
        var seq = 0;
        void Apply(RunEvent e) => projection.Apply(new StoredEvent(++seq, e));
        Apply(new GoalSet { RunId = "goal-1", OccurredAt = T0, ProjectPath = Project, Text = "Stage 1 works", BudgetUsd = 20m, SetBy = "desktop" });
        GoalState Goal() => projection.Goal(Project)!;
        Assert.Equal("goal:goal-1:start", Goals.WakeKey(Goal(), null));

        // Claimed: still active, and the check has a conversation and a key of its own for this claim.
        Apply(new GoalClaimed { RunId = "goal-1", Summary = "Everything is built.", ClaimedBy = "assistant" });
        Assert.True(Goal() is { IsActive: true, Claim.Summary: "Everything is built.", Claims: 1 });
        Assert.Equal(("acceptance-goal-1-1", "accept:goal-1:1"), (Goals.AcceptanceConversationId(Goal()), Goals.AcceptanceKey(Goal())));
        Assert.True(Goals.IsAcceptance(Goals.AcceptanceConversationId(Goal())));
        Assert.False(Galley.Core.Assistant.Delegation.IsManager(Goals.AcceptanceConversationId(Goal()))); // its plans would never be approved by the goal
        var asked = Goals.AcceptanceMessage("api", Goal());
        Assert.Contains("You built none of it", asked);
        Assert.Contains("Its account: Everything is built.", asked);
        Assert.Contains("call accept_goal once", asked);

        // Refused: the claim is gone, the manager is due again (a new key) and is told what was missing.
        Apply(new GoalClaimRefused { RunId = "goal-1", Missing = ["No export endpoint in api.py", "The README does not say how"] });
        Assert.True(Goal() is { IsActive: true, Claim: null, Refusals.Count: 1, IsDisputed: false });
        Assert.Equal("goal:goal-1:start:refused1", Goals.WakeKey(Goal(), null));
        var woken = Goals.WakeMessage("api", Goal(), 3m, null, new Galley.Core.Projects.GalleyConfig());
        Assert.Contains("refused that", woken);
        Assert.Contains("- No export endpoint in api.py", woken);
        Assert.Contains("(1 of 3 times", woken);

        // A refusal with no claim standing changes nothing. Three refusals: the owner's.
        Apply(new GoalClaimRefused { RunId = "goal-1", Missing = ["x"] });
        Assert.Single(Goal().Refusals);
        for (var i = 0; i < 2; i++)
        {
            Apply(new GoalClaimed { RunId = "goal-1", Summary = "Now it is.", ClaimedBy = "assistant" });
            Apply(new GoalClaimRefused { RunId = "goal-1", Missing = ["still no export"] });
        }

        Assert.True(Goal() is { IsDisputed: true, Claims: 3 });

        // Accepted: the goal ends.
        Apply(new GoalClaimed { RunId = "goal-1", Summary = "Now it is.", ClaimedBy = "assistant" });
        Apply(new GoalEnded { RunId = "goal-1", Reached = true, EndedBy = "acceptance", Summary = "Accepted." });
        Assert.Null(projection.Goal(Project));
        Assert.True(projection.AllGoals.Single() is { Ended.Reached: true, Claim: null });
    }

    [Fact]
    public void A_ticket_that_failed_on_the_agents_usage_limit_is_started_again_but_only_in_a_plan_with_a_budget()
    {
        PlanItem Failed(bool limit, int? pullRequest = null) => Item("T-001", TicketState.Failed) with
        {
            PullRequestNumber = pullRequest, LatestRun = Run("T-001", RunStatus.Failed) with { HitUsageLimit = limit },
        };
        var chain = Proposal(tickets: [Ticket("a"), Ticket("b", dependsOn: ["a"])]);

        Assert.Equal(["T-001"], Progress(Approved(chain), [Failed(limit: true), Item("T-002", TicketState.Planned)]).Startable(1m).Select(t => t.TicketId));
        Assert.Equal(PlanTicketStatus.Stuck, Progress(Approved(chain), [Failed(limit: false), Item("T-002", TicketState.Planned)]).Tickets[0].Status); // the work failed
        Assert.Equal(PlanTicketStatus.Stuck, Progress(Approved(chain), [Failed(limit: true, pullRequest: 7), Item("T-002", TicketState.Planned)]).Tickets[0].Status); // a round of work in a pull request: his
        Assert.Equal(PlanTicketStatus.Stuck, Progress(Approved(chain with { BudgetUsd = 0 }), [Failed(limit: true), Item("T-002", TicketState.Planned)]).Tickets[0].Status); // nothing would bound the repeats

        // Which window is used up, and until when.
        var now = T0.AddHours(1);
        LimitsReported Report(string status, double used, DateTimeOffset? resets, DateTimeOffset at) => new()
        {
            RunId = "r", OccurredAt = at, Agent = "claude-code", Windows = [new LimitWindow { Name = "five_hour", Utilization = used, ResetsAt = resets, Status = status }],
        };
        Assert.Null(UsageLimits.Now(Report("allowed", 0.6, now.AddHours(2), now), now));
        Assert.Equal(now.AddHours(2), UsageLimits.Now(Report("rejected", 0.99, now.AddHours(2), now), now)!.RenewsAt);
        Assert.NotNull(UsageLimits.Now(Report("allowed", 1.0, now.AddHours(2), now), now));
        Assert.Null(UsageLimits.Now(Report("rejected", 1.0, now.AddMinutes(-1), now.AddHours(-3)), now)); // renewed since
        Assert.NotNull(UsageLimits.Now(Report("rejected", 1.0, null, now.AddMinutes(-10)), now));
        Assert.Null(UsageLimits.Now(Report("rejected", 1.0, null, now.AddHours(-2)), now)); // no renewal time: tried again after an hour
        Assert.Null(UsageLimits.Now(null, now));
    }

    [Fact]
    public void A_ticket_stopped_before_the_plan_was_started_is_started_again_in_its_turn()
    {
        PlanItem Stopped(string id, int minute) => Item(id, TicketState.Stopped) with
        {
            LatestRun = Run(id, RunStatus.Stopped) with { StartedAt = T0.AddMinutes(minute), FinishedAt = T0.AddMinutes(minute).AddSeconds(30) },
        };
        var chain = Proposal(tickets: [Ticket("a"), Ticket("b", dependsOn: ["a"])]);

        // Both were started by hand right after the approval and stopped: the plan is not started yet.
        var waiting = Progress(Approved(chain, started: false), [Stopped("T-001", 1), Stopped("T-002", 1)]);
        Assert.Equal((PlanTicketStatus.Ready, PlanTicketStatus.Waiting), (waiting.Tickets[0].Status, waiting.Tickets[1].Status));

        // Start plan (minute 2): the first one starts again, the second after it is merged.
        var started = Progress(Approved(chain), [Stopped("T-001", 1), Stopped("T-002", 1)]);
        Assert.Equal(["T-001"], started.Startable(1m).Select(t => t.TicketId));
        var next = Progress(Approved(chain), [Item("T-001", TicketState.Done), Stopped("T-002", 1)]);
        Assert.Equal(["T-002"], next.Startable(1m).Select(t => t.TicketId));

        // Stopped while the plan runs: the owner stopped it for a reason, nothing is retried.
        var later = Progress(Approved(chain), [Stopped("T-001", 5), Item("T-002", TicketState.Planned)]);
        Assert.Equal(PlanTicketStatus.Stuck, later.Tickets[0].Status);
        Assert.Empty(later.Startable(1m));
    }

    [Fact]
    public void A_dropped_ticket_blocks_what_depends_on_it_and_the_plan_ends_when_nothing_is_left_to_start()
    {
        var plan = Approved(Proposal());

        var dropped = Progress(plan, [Item("T-001", TicketState.Dropped), Item("T-002", TicketState.Done), Item("T-003", TicketState.Planned)]);
        Assert.Equal(PlanTicketStatus.Blocked, dropped.Tickets[2].Status);
        Assert.True(dropped.IsFinished);
        Assert.Empty(dropped.Startable(1m));

        var failed = Progress(plan, [Item("T-001", TicketState.Failed), Item("T-002", TicketState.Done), Item("T-003", TicketState.Planned)]);
        Assert.Equal((PlanTicketStatus.Stuck, PlanTicketStatus.Waiting), (failed.Tickets[0].Status, failed.Tickets[2].Status)); // waits for the owner, nothing is retried
        Assert.False(failed.IsFinished);
    }

    [Fact]
    public void A_proposal_that_cannot_be_carried_out_is_refused_with_reasons()
    {
        Assert.Empty(WorkPlanRules.Problems(Proposal()));

        var problems = WorkPlanRules.Problems(Proposal(budget: 3m, tickets:
        [
            Ticket("a", dependsOn: ["b"]), // b comes later: dependencies must come first, which also rules out cycles
            Ticket("b"),
            Ticket("b"),
            new PlanTicket { Key = "c", Title = "", Agent = "copilot" },
        ]));

        Assert.Contains(problems, p => p.Contains("depends on 'b', which is not an earlier ticket"));
        Assert.Contains(problems, p => p.Contains("'b' is empty or used twice"));
        Assert.Contains(problems, p => p.Contains("'c' has no title"));
        Assert.Contains(problems, p => p.Contains("'c' has no intent lines"));
        Assert.Contains(problems, p => p.Contains("unknown agent 'copilot'"));
        Assert.Contains(problems, p => p.Contains("add up to $6.00, more than the plan's budget $3.00"));
    }
}
