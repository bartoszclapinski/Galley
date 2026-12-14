# Galley

[![Tests](https://github.com/bartoszclapinski/Galley/actions/workflows/test.yml/badge.svg)](https://github.com/bartoszclapinski/Galley/actions/workflows/test.yml)
[![Release](https://img.shields.io/github/v/release/bartoszclapinski/Galley)](https://github.com/bartoszclapinski/Galley/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/bartoszclapinski/Galley/total)](https://github.com/bartoszclapinski/Galley/releases)
[![License: MIT](https://img.shields.io/github/license/bartoszclapinski/Galley)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Windows](https://img.shields.io/badge/platform-Windows-0078D6)
[![Last commit](https://img.shields.io/github/last-commit/bartoszclapinski/Galley)](https://github.com/bartoszclapinski/Galley/commits/main)

**A desktop command center for a crew of AI coding agents.** Galley runs Claude Code and Cursor on your tickets in parallel, checks their work against what you asked for, and leaves every important decision to you.

![Runs: a finished ticket reviewed against its intent](docs/screenshots/app-runs.png)

## What it does

- **Runs agents in parallel**, each ticket in its own git worktree and branch. Your working folder is never touched.
- **Shows live** what every agent is doing, step by step, and what it costs.
- **Checks the work** before you see it: your test command, then a reviewer agent on another model that judges each line of the ticket's intent.
- **Keeps you in charge**: merging, deleting, permissions and going over budget always take your click.
- **Watches for conflicts** between tickets and suggests a merge order.
- **An Assistant** you talk to (typed or spoken): it plans work into tickets, starts runs and opens pull requests, each action after your approval or by rules you switch on.
- **Learns from past runs**: a retro finds why runs failed and proposes changes to the agents' instructions, which you can try on earlier tickets before accepting.
- **Budgets and limits**: per run, per day, per plan, rounds per ticket, time per run. All optional.

> **Status:** early. Windows only for now.

## Install (Windows)

1. Download `Galley-Setup-<version>.exe` from [Releases](https://github.com/bartoszclapinski/Galley/releases) and run it.
2. Pick a folder (an empty one; default `%LocalAppData%\Programs\Galley`, about 280 MB). No admin rights, no .NET install needed.
3. Install the agents' CLIs you want to use:
   - [Claude Code](https://docs.anthropic.com/en/docs/claude-code) (`claude`)
   - optionally the [Cursor CLI](https://cursor.com/cli) (`agent`)
   - [GitHub CLI](https://cli.github.com/) (`gh`) for pull requests and for creating or connecting a project's GitHub repository (log in once with `gh auth login`)

Notes:
- The installer is not code-signed yet, so SmartScreen asks once.
- Updates are offered in the status bar and installed only when you click, never while agents work.
- Your data (event log, worktrees, settings) lives in `~/.galley` (or `GALLEY_HOME`) and survives uninstalling.

## Quick start

1. Open Galley and **Add project**: an existing repository, a plain folder, or a new one (see [New projects](#new-projects)).
2. Write a ticket, or ask the **Assistant** to draft one (or a whole plan). A new project starts with **Start project**.
3. **Start** it. Watch the run; when it ends, Galley runs your check and the reviewer.
4. Read the review, then **Merge**, **Send back** with a note, or **Drop**.

A ticket is a Markdown file in the project, `.galley/tickets/T-001.md`:

```markdown
---
id: T-001
title: Add multiplication to calc.py
---

## Intent
- calc.py has mul(a, b) returning a * b
- a test covers it and passes
```

The same from the command line:

```
galley run .galley/tickets/T-001.md --cwd path/to/repo --model sonnet --budget 0.50
```

## Features

### Runs and isolation
- One worktree and branch per run (`galley/T-001-add-multiplication`, or your own pattern with `branch_pattern`).
- Branches start from the base branch as it is on GitHub, not from what you have checked out.
- A new worktree is a bare checkout. Set the project's `setup` (e.g. `npm ci`, `dotnet restore`) under **Project settings** on the Agents screen and Galley runs it before the agent starts, so the agent can build and test. A setup that fails, or leaves files git does not ignore, stops the run before the agent costs anything.
- Agents read and write only inside their worktree. Shell commands run only if the project allows them (`allow`).
- Claude Code runs without your personal settings, plugins or MCP servers; the project's own settings still apply.
- The Cursor CLI cannot be confined to a folder on Windows, so Galley watches every file operation and stops a Cursor run at the first one outside its worktree.
- Agents cannot change their own permissions: changes to tool-settings files are put back after every run.
- Nothing is deleted on its own. **Clean up** lists the worktrees of merged and dropped tickets and removes them after you confirm.
- Buttons on the rows, without opening them: **■** stops a running ticket (its work is committed), **Stop all** on the RUNNING header stops every one, **▶** on a stopped ticket goes on where it stopped (the same worktree, the agent's same session, the same round), **↻** on a failed one starts it again from the base with the last run's settings.

### Review
- After every run: the project's `check` command (e.g. `dotnet test`), then a reviewer agent on a different model with read-only tools.
- The reviewer marks each intent line as met, partly or missed, and separates **findings** (must be fixed) from **notes** (remarks).
- The reviewer reads the agent's report too, which becomes the pull request's description, so an intent line about that description can be judged.
- From round 2 on, the reviewer knows what earlier rounds said and checks whether its findings were fixed.
- Mark a finding **Not a problem** and it is not passed on or raised again.
- When the work is not clean (no review, intent not met, open findings, a failing check), the button reads **Merge anyway** and asks first, saying why.
- **Security review.** A ticket whose front matter says `security: true` gets a second pass from its reviewer: a checklist of unchecked outside input, identity and permission checks, secrets, weak cryptography, checks that fail open and new dependencies. What it finds is a finding like any other, so it holds the merge. The Assistant marks such tickets in its plans, and a marked ticket cannot have its review switched off.

### Decisions and pull requests
- **Open PR**, **Merge** (merge commit by default, `merge_method` per project), **Send back** with a note (a new round on the same branch), **Drop** (closes the PR, keeps the branch).
- **Update with base** merges the latest base branch and lets the agent resolve conflicts.
- Galley shows which open tickets touch the same files and whether merging both would really conflict (`git merge-tree`).
- Changed files as a tree; open the project or a run's worktree in VS Code, Cursor or your editor.

### Budgets and limits
All on the **Usage** screen, all optional (0 = no limit):
- daily budget, budget per run, the Assistant per answer, rounds per ticket, time per run;
- work the day's budget does not cover **waits** and starts with **Resume paused**;
- from 80% of the daily budget the day's spend in the top bar turns amber and says what is left;
- a run that ended without reporting its cost (a crash, a kill) counts its whole budget, shown as an estimate;
- a run that hits a limit while working is **paused**, not failed: its changes are committed and it can resume in the same session;
- Cursor reports no cost, so Cursor runs are limited by time instead.

### New projects
- **Add project** takes a folder step by step: a new or existing folder, a git repository (`git init`), a first commit (you see the file list first; `.gitignore` is respected, an empty folder gets a `README.md`), then GitHub.
- GitHub: create a new repository (private preselected, your account or one of your organisations), connect an existing one by its address, or **Not now** (runs work without GitHub; pull requests need it). Creating or connecting is asked first, naming exactly what goes where.
- Galley never touches a GitHub token: it works through your `gh` login (`gh auth login` in a terminal). Connecting refuses a repository whose history is not this folder's; nothing is force-pushed.
- A project without a GitHub repository gets **Connect to GitHub** in its header later.
- **Start project** (a project with no tickets and no map) asks the Assistant to read the folder (a brief, docs, designs), ask what is unclear, and plan the first stage: the skeleton first (layout, one passing test, build and test commands), then tickets that depend on it.
- The plan names the commands its agents need (a new project allows none, so they could not build or test), and the **setup** and **check** the skeleton will define. You approve them with the plan, on its card: the allowed commands hold at once, setup and check from the moment the skeleton is merged. Then **Learn project** writes the map.

### The Assistant
- Talk in your own words in the **Assistant** panel (or `galley ask "…"`): what needs me, what failed and why, split this work, start T-004.
- It reads Galley's state, your projects' code and their GitHub issues and pull requests. It cannot change a file, run a command or change anything on GitHub.
- Every action it asks for waits for your **Approve**, unless you hand that kind of action to it on the Workflow screen (start runs, send back, open pull requests, merge, add tickets, stop runs).
- A merge by the Assistant goes through a gate: reviewed, every intent line met, no open findings, checks passed, no conflicts, no protected files changed.
- As **manager**, it is woken when a run finishes or fails and takes the next step. This happens only while the app is open, and each wake counts against the day's budget.
- `@` picks a ticket or project, `Ctrl+V` attaches a screenshot, **Hold to talk** (or F8) speaks: speech is recognised locally with Whisper.
- Runs on Claude Code (default) or Cursor. On Cursor, reads outside your projects can only be stopped as they happen, not prevented.
- Switching on adding tickets, starting runs, opening pull requests and merging all together means text from a GitHub issue can become merged code with only the reviewer and checks in between. Do that only where it is acceptable.

### Plans
- Describe a piece of work and the Assistant proposes a plan: tickets with intent, dependencies, and agent, model, review and budget for each.
- Change it by talking or in the form, approve it once: that starts it, and Galley starts the runs, a few at a time and in the plan's order, within the plan's and the day's budget.
- A ticket that depends on others starts when you have merged them. Merging stays your click.
- A plan waits by itself and goes on by itself: when an agent's usage limit (the 5-hour or weekly window) is used up, nothing is started into it and the plan continues when the window renews; a ticket that failed on such a limit is started again (only in a plan with a budget); a ticket the day's budget did not cover is started on a later day.
- On the Workflow screen, *…also work that nothing could check* lets the Assistant merge a ticket that has no check command and no checks on GitHub on a clean review alone (off by default).
- **Goals.** For a project that should go on by itself, the Assistant asks for a goal: what is to be reached and a budget for all of it. You approve it once. With *Assistant as manager* on, Galley then wakes the manager whenever no plan is in progress; the plans it proposes inside the goal are approved and started without you, until it reports the goal reached (after checking the whole against the brief), the budget is used up, or you press **End goal** on the project. A plan that asks for new commands for agents, or does not fit what is left of the budget, still waits for you, and its card says why. The merge gate, the round limit and the day's budget hold as always. When the manager says the goal is reached, that is only a claim: an acceptance check in a conversation of its own, which planned and built none of it, reads the goal, the brief and the code and gives the verdict. If something is missing the manager is woken with the list; after three refusals the goal waits for you.
- **The lab reviews itself.** A switch on the Workflow screen, off by default. When a plan is finished, Galley starts a retro over the plan's runs and applies what it proposes where that cannot weaken a guard: a change to the project's instructions (it becomes a ticket, started at once; when its work is done the change is tried on the earlier tickets it was proposed for, so you find the comparison next to it; you merge it, because the instructions file is protected) and which agent or model does the work (the log says what it was before). Proposals backed by fewer than two runs, and everything about what agents may run, budgets, limits, the reviewer and the commands Galley runs, wait for you on the Retro screen. A change of the agent or model can be taken back in one click on the Retro screen (**Undo**), unless you changed that setting again since.
- **Told when it stops.** When a project with a started plan or a goal has nothing running and only you can move it (a ticket waits for your decision, one failed, a budget is used up, a plan needs your approval), Galley says so once, after the stop stood for five minutes: the taskbar button flashes, the window's title carries the line, and Windows plays its notification sound. A goal that ended is said at once. Nothing is sent anywhere outside your computer.
- A plan can name commands the project's agents must be allowed to run (`allow` rules such as `Bash(dotnet:*)`) and the project's setup and check. The card shows them in a yellow box; approving the plan writes them to `projects.json`.
- A ticket that waits in a plan has no Start of its own (the plan starts it in its turn; starting by hand stays possible in the opened row, with a warning). A ticket you stopped before the plan was started is started again by the plan.
- A plan budget of 0 (set by you, not the Assistant) means no limit for the plan.

### Agent profiles and skills
- **Profiles** on the Agents screen: named ways of doing a ticket (agent, model, reviewer, instruction, budget, what it is for), shared by all projects. The Assistant picks one by what it is for.
- A project can have a **default profile** (Project settings on the Agents screen): a ticket's first round gets it unless you pick another.
- **Skills**: folders with a `SKILL.md` in `~/.galley/skills/<name>/` (Claude Code's skill folders work as they are). Tick them in a profile and its runs get them; Galley records which runs opened which skill.
- Neither gives permissions. Read a skill before you tick it: it steers your agents.

### Project map
- **Learn project** asks the Assistant to read the code and propose `.galley/map.md` (layout, how to build and test, conventions). After you approve it, every run and review gets it.
- When the project's setup or check command is missing or wrong, the Assistant asks to set it. Those commands run on your machine, so this always waits for your **Approve**.

### Retro and evaluation
- **Retro** reads the runs since the last one and gives every failure one cause (`spec_gap`, `missing_context`, `missing_procedure`, `missing_check`, `environment`, `model_limit`).
- It proposes at most three changes, each backed by runs. Nothing changes until you accept.
- An instructions change becomes a ticket that edits `.galley/instructions.md` through the usual run and review.
- **Evaluate** repeats the runs the retro cited with the new instructions and compares them with the originals: *better*, *no clear change* or *worse*.
- When runs had different agent profiles, the retro sees them side by side first (runs, failures, later rounds, send backs, refused tools, cost per profile) and says which profile to change; profiles stay yours to edit.

### Models
- Model fields are lists: Claude Code's models, Cursor's from your account, the ones you used first; any id can be typed.
- Effort: `claude-opus-5-5@high` for Claude Code; Cursor has it in the model id (`claude-opus-5-5-high`).

### Other
- `galley mcp` runs Galley as an MCP server, so any agent can use its tools.
- **Ctrl +** / **Ctrl −** zoom the window, **Ctrl 0** resets it.

## Configuration

- Projects and settings: `~/.galley/projects.json` (most of it editable in the app).
- A project's tickets: `.galley/tickets/*.md` in the project; its instructions for agents: `.galley/instructions.md`.
- Event log: `~/.galley/galley.sqlite` (append-only, the source of truth); raw agent output: `~/.galley/runs/<run-id>/`.
- `GALLEY_HOME` moves all of `~/.galley` elsewhere.

Useful per-project keys: `agent`, `model`, `review_agent`, `review_model` (`"off"` turns review off), `setup`, `check`, `profile`, `allow`, `budget_usd`, `base_branch`, `branch_pattern`, `merge_method`, `time_limit_minutes`.

## Build from source

Needs the .NET 10 SDK.

```
dotnet test
dotnet run --project src/Galley.Desktop
powershell -File scripts/publish.ps1    # self-contained build and installer into artifacts/
```

Stack: .NET 10 / C#, Avalonia, SQLite, xUnit. Agents are driven through their CLIs in headless mode with JSON streaming.

## Principles

- **You decide.** Deleting, permissions and going over budget always need your approval; other decisions can be handed over one by one.
- **Adapters.** Each agent tool is a separate adapter; the core does not know which agent it talks to.
- **The event log is the source of truth**; every view is derived from it.
- **Isolation.** Every run in its own worktree; nothing reaches `main` without review.
- **Lightness.** Small steps, no features "just in case".

## Glossary

| Term | Meaning |
|---|---|
| **Ticket** | a piece of work |
| **Intent** | 3–6 checkable lines that show a ticket is really done |
| **Run** | one agent working on one ticket, in its own worktree |
| **Review** | the check command and a reviewer agent, against the intent |
| **Agent profile** | agent, model, instruction, skills and budget to work with |
| **Retro** | proposed changes to instructions, settings and process, with evidence |
| **Assistant** | the agent you talk to, which plans and asks for actions |

## Screenshots

The app on invented demo data.

| | |
|---|---|
| ![All projects](docs/screenshots/app-projects.png) **All projects:** who is working, what needs you, limits and budget | ![Runs](docs/screenshots/app-running.png) **Runs:** a table per project with the branch graph and live output |
| ![Run detail](docs/screenshots/app-run-detail.png) **Run detail:** step by step, where the time went | ![Review](docs/screenshots/app-runs.png) **Review:** intent line by line, findings, the check, your decision |
| ![Retro](docs/screenshots/app-retro.png) **Retro:** proposed changes with evidence | ![Agents](docs/screenshots/app-agents.png) **Agents:** profiles, permissions and track record |
| ![Workflow](docs/screenshots/app-workflow.png) **Workflow:** the stages of work and who decides at each | ![Usage](docs/screenshots/app-usage.png) **Usage:** spend per day, role and project, and limits |

## License

MIT, see [LICENSE](LICENSE).
