# Galley

A personal command center for a crew of AI coding agents (starting with Claude Code and Cursor).

Galley runs agents in parallel, each in its own git worktree. It shows live what they are doing and what it costs, watches for conflicts between them and orders the merges. Every result is checked against the intent behind the ticket, not only against passing tests. Agents also propose improvements to their own instructions. Critical decisions always stay with the human.

> Status: early. `galley run` drives Claude Code or Cursor on one or more tickets in parallel, each isolated in its own worktree; every event is logged and the desktop app follows runs live.

## Install (Windows)

Download `Galley-Setup-<version>.exe` from [Releases](https://github.com/bartoszclapinski/Galley/releases) and run it. The installer asks where to put Galley (by default `%LocalAppData%\Programs\Galley`, about 280 MB; any drive works, but the folder must be new or empty: Galley wants a folder of its own), installs for your user only (no administrator rights), adds Galley to the Start menu, and puts the command line `galley` on your PATH (open a new terminal afterwards). No .NET install is needed. The installer is not code-signed yet, so Windows SmartScreen asks once whether to run it.

Galley offers a newer version in the status bar when one is released; it is installed only when you click, into the same folder. The installer of the next version is downloaded in the background into Galley's data folder (`updates`) and removed once that version runs. An update needs every `galley` command from the install folder to have ended (agents, a terminal, an MCP server another tool started); Galley says so instead of closing. Uninstall from Windows Settings or with `Uninstall Galley.exe` in the install folder. An update unpacks the new version beside the old one first, so a download or a disk that fails leaves the installed version working. An update and the uninstaller remove only the program files Galley installed (each install keeps a list of them); anything else in that folder is left alone, and the folder itself goes only when it is empty. Galley's data (event log, worktrees, the speech model) is separate and usually much larger: it lives in `~/.galley`, or wherever the `GALLEY_HOME` environment variable points; uninstalling leaves it alone.

The app looks for a newer release when it starts and now and then while it runs, downloads it in the background and offers it in the status bar. It is installed only when you click, and never while agents are working. Uninstall from Windows' "Installed apps"; your data in `~/.galley` stays.

Agents need their own CLIs: Claude Code (`claude`), optionally the Cursor CLI (`agent`), and `gh` for pull requests.

To build it yourself:

```
powershell -File scripts/publish.ps1
```

builds `artifacts/galley-win-x64/` (a self-contained folder with `Galley.Desktop.exe` and `galley.exe`, also zipped) and the installer in `artifacts/releases/`. `-Upload` publishes the version from `Galley.Desktop.csproj` as a GitHub release.

## Try it

```
dotnet run --project src/Galley.Cli -- run T-001.md T-002.md --cwd path/to/repo --model haiku --budget 0.50
```

Each ticket runs in its own git worktree (`~/.galley/worktrees/<repo>/<run-id>`) on its own branch, so several tickets can run in parallel. The branch is named after the ticket (`galley/T-002-cache-efficiency`); a project can set its own pattern (`"branch_pattern": "feat/{ticket}-{title}"` in `projects.json`), and you can name a ticket's branch yourself when you start it, in a plan before you approve it, or with `galley run --branch`. A generated name that is taken gets a number; a name you chose must be free. That branch starts from the project's base branch as it is on GitHub at that moment (the repository's default branch, or `"base_branch"` set for the project in `projects.json`), not from whatever is checked out in the project folder, and its pull request goes into the same branch; a project without an `origin` remote starts from the current HEAD. Galley fetches from `origin` for this and never switches branches or pulls in your project folder. If the branch a run started from has since been deleted on GitHub, its pull request goes into the default branch. When a run ends, Galley commits its changes on that branch. Your working directory and existing branches are never touched, and Galley never deletes worktrees or branches on its own: `galley clean` (or **Clean up** in the app) lists the worktrees of merged and dropped tickets and of evaluations, and removes them only after you confirm (`--yes`); merged and evaluation branches are deleted, a dropped ticket keeps its branch, and GitHub is not touched.

A ticket is a Markdown file:

```markdown
---
id: T-001
title: Add multiplication to calc.py
---

## Intent
- calc.py has mul(a, b) returning a * b
- a test covers it and passes
```

Events go to `~/.galley/galley.sqlite` (override with `GALLEY_HOME`); the agent's raw output to `~/.galley/runs/<run-id>/native.ndjson`.

**Models and effort.** In the app every model field is a list: Cursor's comes from its CLI (`agent --list-models`, so it follows your account), Claude Code's names the models of its own picker, from `claude-opus-5-5` and `claude-fable-5-2` back to `claude-opus-4-6` and `claude-sonnet-4-6` (add newer ones under `"models": { "claude-code": ["…"] }` in `projects.json`), models you used before come first, and any other id or alias can still be typed. Next to it you pick the effort. Wherever a model is written (`--model`, `model` and `review_model` in `projects.json`), Claude Code takes the effort after an `@`, e.g. `claude-opus-5-5@high` (low, medium, high, xhigh, max); Cursor has it in the model id itself, e.g. `claude-opus-5-5-high`.

**Agents.** Claude Code (`claude`, the default) or Cursor through the Cursor CLI (`agent`, using the models and limits of your Cursor plan, e.g. `composer-2.5` or `grok-4.7-high`): pick with `--agent cursor` / `--review-agent`, per project (`agent`, `review_agent`) or in the app. Cursor reports tokens but no cost, so a Cursor run is limited by time instead of money (`--time-limit`, `time_limit_minutes`, default 20 minutes) and does not count against the daily USD budget. Runs do not depend on who starts them: Claude Code runs without your personal setup (`--setting-sources project,local`: no user settings such as language, default model, plugins or permissions; `--strict-mcp-config`: no personal MCP servers such as mail or drive connectors; no personal skills or slash commands), while the project's own settings and CLAUDE.md still apply. Cursor's account rules cannot be switched off from its CLI, so Galley tells Cursor that its instructions take precedence. Agents may read and edit only inside their worktree; shell commands run only when allowed (`allow`, translated into Cursor's `.cursor/cli.json` for the run). The Cursor CLI cannot be confined to a directory on Windows, so Galley watches every file operation and stops a Cursor run at the first one outside its worktree.

**Coordination.** Galley watches the open tickets of a project: the files each one changes (live from the worktree while it runs) and, for tickets that change the same files, a merge test in memory (`git merge-tree`) that tells whether merging both would really conflict. The plan marks them (⚠ would conflict, ≈ same files but merges cleanly), the ticket shows the overlap and a suggested merge order (ready first, then the smaller change), the Merge question warns which ticket will conflict afterwards, and **Update with base** starts a round that only merges the latest base and resolves the conflicts. Starting a ticket shows what else is in progress in the project.

**Retro.** `galley retro` (or **Retro** in the app) looks back at a project's runs since the last retro. Galley writes out the facts from the event log (rounds, your notes, checks, the reviewer's verdicts, decisions, refused tools, failures, cost), and a read-only agent on a strong model gives every failure one cause (`spec_gap`, `missing_context`, `missing_procedure`, `missing_check`, `environment`, `model_limit`) and proposes at most three changes, each backed by runs and with a measurable expected effect. Nothing changes until you accept: an instructions change becomes a ticket (`R-001`, …) that edits the project's `.galley/instructions.md` through the usual run, review and pull request; a settings change is applied to `projects.json` after you confirm; process advice is only recorded. Every agent and reviewer gets `.galley/instructions.md` in its prompt, and each run records which version it got. Before merging an instructions change, try it on earlier tickets: **Evaluate** on the R ticket (or `galley evaluate --ticket R-001`) repeats the runs the retro cited, from their starting commits, with the new instructions, and compares them with the originals (finished, check, intent lines met, findings, refused tool calls, cost) into *better*, *no clear change* or *worse*. These runs get their own worktrees and never join the plan; the app shows the cost estimate and always asks first.

**Assistant.** Open **Assistant** in the app (or `galley ask "…"` in a terminal) and talk in your own words: what needs you, what failed and why, how to split a piece of work, draft a ticket, start or stop a run, send work back, open a pull request, run a retro. The Assistant is an agent (Claude Code, `sonnet` by default) that works through Galley's tools: it reads Galley's state and *asks* for actions, and every request waits for your **Approve** in the app. It can also read and search the code of your projects and read their GitHub issues and pull requests (through `gh`, with your login), so it can plan and split work; it cannot change a file, run a command or change anything on GitHub. The Assistant can also run on Cursor (choose it in the model menu of the chat, or `galley ask --agent cursor`). There the limits are kept differently: Cursor cannot give a session only some tools, so Galley writes rules that refuse every write and shell command and allow Galley's tools, and watches the session: if a forbidden tool goes through anyway, or the Assistant reads a file outside your projects, it is stopped at once and you are told. A read outside the projects can be stopped only as it happens, not prevented; on Claude Code it cannot happen at all.

In a message to the Assistant, **@** offers the tickets, retro proposals and projects by name (arrows and Enter pick one), and **Ctrl+V** attaches a picture from the clipboard (a screenshot or copied image files), which the Assistant opens. Asked about a ticket with an open pull request, it also reads the pull request's state on GitHub: checks, conflicts and whether GitHub would merge it now.

**Limits.** All your limits are on the **Usage** screen and work the same way: none unless ticked; tick, type the amount, **Set**. Daily budget, budget per run (what the start field suggests and what the Assistant and plans use), the Assistant per answer, rounds per ticket, time per run.

**Zoom.** Ctrl and + or - makes the whole window bigger or smaller (67% to 200%), Ctrl and 0 goes back to 100%. Galley remembers it (`zoom` in `projects.json`).

**Project map.** **Learn project** on a project asks the Assistant to read its code and propose a map for the agents (`.galley/map.md`: what the project is, its layout, how to build and test it, its conventions). You read the text and approve it; from then on every run and every review of that project gets the map with its ticket, so an agent does not start by finding its way around. **Update map** has the Assistant compare it with the code again. The file is yours: edit it, commit it or not.

**Agent profiles.** On the Agents screen you keep named ways of doing a ticket, shared by all projects: an agent and model, an instruction added to the prompt, a budget, and a line saying what the profile is for. Pick one when you start a run (it fills in the fields, which you can still change) or use `galley run --profile <name>`; the Assistant picks one by what it is for, for the runs and plans it asks for. A later round keeps its profile. A profile gives no permissions: allowed commands and protected files stay the project's.

**Skills.** A skill is a folder with a `SKILL.md` (a `description` in its front matter, then a procedure) and any files it needs, in `~/.galley/skills/<name>/`, shared by all projects; folders made for Claude Code can be copied there as they are. Tick skills in an agent profile and its runs get them: Galley copies them into the run's worktree (`.galley-skills/`, ignored by git, removed before the commit, the check and the review), the prompt lists what each is for, and the agent opens the ones that fit. It works the same for Claude Code and Cursor. The run records which version of each skill it got, and the profile's card shows how many runs opened it. A skill gives no permissions either: a script in it runs only if the project allows that command. Instructions from elsewhere steer your agents, so read a skill before you tick it.

**Plans.** Describe a piece of work and the Assistant proposes a plan: the tickets with their intent, which must be merged before which, and for each ticket the agent, model, effort, review and budget, plus a budget for the whole. You change it by talking and approve it once, which creates the tickets; nothing runs until you press **Start plan**. Galley then starts the runs by itself, up to a few at a time and within the plan's and the day's budget; a ticket that depends on others starts when you have merged them. Merging stays your click. A ticket of a plan that has no amount of its own is held to the plan's budget all the same: it is given an equal share of what is left of the plan among the tickets without amounts that have not run yet, and never more than is left of the day. Set the plan's budget to 0 when you approve it and the plan has no limit of its own: its tickets run with their own amounts, or none, within the day's budget (the Assistant cannot propose that). Opening a plan's ticket shows the plan's settings for it, so **Start** by hand runs it as the plan would. A plan repairs nothing on its own yet: when a run fails or the plan's budget does not cover the next one, it stops and says why; when the day's budget does not cover it, that ticket waits for **Resume paused**. It cannot drop, delete, or change permissions, budgets or instructions. **The Assistant as manager.** By default every action of the Assistant waits for your approval. On the Workflow screen (*Your rules*) you can hand kinds of action over to it, each with its own switch: starting runs, sending work back, opening pull requests, merging them, adding tickets, stopping runs. A request of a delegated kind is carried out as soon as the Assistant asks, and shown as *Done without asking*. Starting the same ticket on its own ends after two starts within a day, and sending back on its own ends at the round limit (round 3 when you set none): past it the request waits for you again. With **Assistant as manager** on, Galley also wakes the Assistant by itself when a run finished or failed: it reads the ticket and takes the next step (pull request, send back with a note, start again, or leave it to you and say why); with merging delegated it is woken once more when the pull request's checks on GitHub have finished. Each wake is a paid answer and counts in the day's budget; when that is used up, nobody is woken. The Assistant is woken once per run, for runs of the last day, in a conversation of its own (**Manager log** in the Assistant panel). All of this happens only while the app is open. **A merge by the Assistant** goes through one gate, whether you delegated merging or approved its request: the latest run was reviewed, the reviewer found every intent line met and no finding is open, the project's check and the pull request's checks passed (at least one of them exists), nothing conflicts, no protected file is changed and GitHub's own rules are met. It merges the commit that was reviewed, with the project's merge method. Anything else is refused with the reason and stays your click: only you can *Merge anyway*. Dropping, permissions and limits cannot be delegated. With adding tickets, starting runs, opening pull requests and merging all delegated, text the Assistant read somewhere (a GitHub issue, a file) can become a ticket, be implemented and be merged with only the reviewer and the checks in between: switch all four on only for projects where that is acceptable. The same tools are available to any agent: `galley mcp` runs Galley as an MCP server on stdio. You can also speak: hold **Hold to talk** (or F8) in the Assistant panel; speech is recognised locally with Whisper (large-v3-turbo, downloaded once into Galley's home, about 1.6 GB; GPU through Vulkan, else CPU), so nothing leaves your computer. Saying "tak, zatwierdzam" / "yes, approve" approves the only waiting request (one word is not enough: it is too easily misheard), except sending back and pull requests, which always take a click. Answers can be read aloud with the Windows voices.

A project's backlog lives in the project itself, in `.galley/tickets/*.md`. Projects are listed in `~/.galley/projects.json` (add them from the desktop app).

Watch everything in the desktop app (Avalonia; reads the same event log and updates live): projects, each project's plan grouped into *needs you / running / planned / failed*, ticket intent, runs and their logs, Claude usage limits and today's cost against a daily budget. Start a ticket with **Run** (the app launches `galley run` in the background, using the project's defaults from `projects.json`) and stop it with **Stop** (the run commits its changes and ends as stopped). Limits are yours and optional: a budget per run (`budget_usd` per project) and a daily budget (`daily_budget_usd`, also on the Usage screen); 0, the default, means no limit, and Galley then only says so. Work that a daily budget does not cover is not refused: a run, a round (send back, update with base), a review done again, a retro or an evaluation then **waits** (the ticket shows *waits · budget*) and starts when you click **Resume paused**, once the budget covers it; **Discard waiting** takes it out of the queue. Lowering the daily budget while a run works pauses the run when the new budget no longer covers what it was started under; raising it never does. That holds whoever asked: you in the app, the Assistant with your approval, an approved plan (its next ticket waits, and the plan goes on from there when you resume), or a `galley` command in a terminal, which then says what waits and ends with exit code 3. In a folder that is not a project in Galley there is no queue to show, so the command is only refused. A run that reaches a limit while it works (its budget, what was left of the day, the time limit) is not failed but **paused**: its changes are committed, and **Resume paused** in the project (or `galley run <ticket> --continue <run-id> --resume`) lets it go on where it stopped, in the same round and the agent's own session. Nothing resumes by itself, not even on a new day. Finished work is reviewed in the app (changed files and diff) and decided through GitHub pull requests: **Open PR**, **Merge** (merge commit by default, `merge_method` per project; when the work is not clean by the rules the Assistant's merge goes by, such as no review, intent not met, open findings or nothing that checked it, the button reads **Merge anyway** and asks first, saying why), **Send back** with a note (a new round on the same branch; on conflicts Galley first merges the latest base branch and the agent resolves them), or **Drop** (closes the PR, keeps the branch). After every completed run Galley checks the work before you see it: it runs the project's `check` command (e.g. `"check": "dotnet test"`) in the worktree, then a reviewer, a second agent on a different model with read-only tools (`review_model` per project, or per run in the app's **Reviewer** field / `--review-model`: automatic by default, `"off"` to turn it off), judges each intent line as met / partly / missed and sorts what else it sees into findings (what must be fixed before a merge) and notes (remarks that do not block it and are not passed to the agent when you send work back; from round 2 on it is given what the earlier reviews said and what the round changed, checks whether its findings were fixed and does not search accepted code again); a finding you mark **Not a problem** is not passed to the agent and not raised again; a **round limit** (Usage screen, 0 = none) makes Galley ask before a ticket is sent back past it), spending only what is left of the run's budget. The results sit next to the decision and in the pull request description; a failing check turns Merge into *Merge anyway* (always confirmed), and Send back passes the failures and findings on to the agent. Merging always takes your click; confirmations (one setting for all projects) are configurable in `projects.json`: A ticket's changed files are shown as a tree. **Open in editor** on a project, and **Files in editor** on a ticket, open the project or that run's worktree (the files as the agent left them) in your editor: VS Code or Cursor, whichever is found, or the command or path in `"editor"` in `projects.json`; **Folder** opens the same place in the file manager.

```
dotnet run --project src/Galley.Desktop
```

![Runs: a finished ticket reviewed against its intent](docs/screenshots/app-runs.png)

More screens under [Screenshots](#screenshots).

## Glossary

| Term | Meaning |
|---|---|
| **Ticket** | a piece of work from the plan |
| **Intent** | 3–6 checkable conditions that show a ticket is really done |
| **Agent profile** | which tool, model, skills, permissions and budget an agent works with |
| **Run** | one agent working on one ticket, in its own worktree |
| **Review** | checks before work is accepted: tests and other gates, a reviewer on another model, comparison with intent |
| **Instructions** | an agent's skills and instruction files |
| **Retro** | agents propose changes to instructions, settings and process, with evidence from past runs |
| **Assistant** | takes commands in text and, later, by voice |

## Principles

- **Adjustable autonomy.** Agents can be given a lot of freedom (each kind of decision is handed to the Assistant with its own switch), but deleting anything, granting permissions and exceeding the budget always require approval, and so does merging to `main` unless you switch it on for work that was reviewed clean with passing checks.
- **Adapters.** Each agent tool is a separate adapter; the core does not know which agent it talks to.
- **The event log is the source of truth** (append-only); views and metrics are derived from it.
- **Isolation.** Every run happens in its own worktree; nothing reaches `main` without review.
- **Lightness.** Small steps, no features built "just in case".

## Plan

1. One ticket, one agent (Claude Code), live log in the terminal.
2. First UI: a read-only desktop app showing runs and their live log.
3. A worktree per run, two agents in parallel.
4. Dashboard: active runs, plan, costs, limits.
5. Review: tests, a reviewer on another model, comparison with intent; accept, send back or drop.
6. Cursor adapter: Cursor CLI as a second agent, chosen per run for the author and the reviewer.
7. Retro: causes of failures and proposals for instructions, settings and process, decided by the owner and tried on earlier tickets.
8. Assistant: commands in plain language, typed or spoken, every action approved by the owner.

Stack: .NET 10 / C#, SQLite, Avalonia (desktop UI for Windows, later Linux and macOS), xUnit. Agents are driven through their CLIs in headless mode with JSON streaming.

## Screenshots

The desktop app on invented demo data (four made-up projects; no real code, costs or accounts).

| | |
|---|---|
| ![All projects](docs/screenshots/app-projects.png) **All projects:** who is working, what needs you, shared limits and budget, the Assistant | ![Runs](docs/screenshots/app-running.png) **Runs:** one table per project with the branch graph; a running ticket shows its steps and live output |
| ![Run detail](docs/screenshots/app-run-detail.png) **Run detail:** step by step, where the time went, redirect or stop | ![Review](docs/screenshots/app-runs.png) **Review:** intent line by line, the reviewer's findings, the check, overlaps, your decision |
| ![Retro](docs/screenshots/app-retro.png) **Retro:** proposed changes with evidence, accepted or rejected by you | ![Agents](docs/screenshots/app-agents.png) **Agents:** who works on the project, what they may do, their instructions and track record |
| ![Workflow](docs/screenshots/app-workflow.png) **Workflow:** the stages of work and who decides at each | ![Usage](docs/screenshots/app-usage.png) **Usage:** spend per day, by role and by project, and the agents' limits |

## License

MIT, see [LICENSE](LICENSE).
