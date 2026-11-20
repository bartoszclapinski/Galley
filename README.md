# Galley

A personal command center for a crew of AI coding agents (starting with Claude Code and Cursor).

Galley runs agents in parallel, each in its own git worktree. It shows live what they are doing and what it costs, watches for conflicts between them and orders the merges. Every result is checked against the intent behind the ticket, not only against passing tests. Agents also propose improvements to their own instructions. Critical decisions always stay with the human.

> Status: design phase. No code yet; stage 1 is being prepared.

![The Line: what's happening now](docs/screenshots/concept-3a-line.png)

## Glossary

The product speaks the language of a kitchen brigade.

| Term | Meaning |
|---|---|
| **Ticket** | a piece of work from the plan |
| **Intent** | 3–6 checkable conditions that show a ticket is really done |
| **Station** | an agent profile: tool, model, skills, permissions |
| **Cook** | one agent run on a ticket, in its own worktree |
| **Line** | everything working right now |
| **The Pass** | quality check: tests, review by another model, comparison with intent |
| **Recipe** | an agent's skill or instructions |
| **Debrief** | retrospective: agents propose changes to recipes, settings and process |
| **Sous** | the assistant (voice, eventually) that takes commands |

## Principles

- **Adjustable autonomy.** Agents can be given a lot of freedom, but merging to `main`, deleting anything, granting permissions and exceeding the budget always require approval.
- **Adapters.** Each agent tool is a separate adapter; the core does not know which agent it talks to.
- **The event log is the source of truth** (append-only); views and metrics are derived from it.
- **Isolation.** Every cook runs in its own worktree; nothing reaches `main` without The Pass.
- **Lightness.** Small steps, no features built "just in case".

## Plan

1. One ticket, one station (Claude Code), live log in the terminal.
2. A worktree per cook, two stations in parallel.
3. Cursor adapter.
4. Dashboard: line, plan, costs.
5. The Pass: tests, a reviewer on another model, comparison with intent.
6. Debrief: recipe change proposals, validated on earlier tickets.
7. Sous: voice control.

Stack (proposed): .NET 10 / C#, SQLite, ASP.NET Core + SignalR, xUnit. Agents are driven through their CLIs in headless mode with JSON streaming.

## UI design

Mockups of the direction chosen after three rounds of concepts: a live table of cooks with a built-in branch graph.

| | |
|---|---|
| ![Cook detail](docs/screenshots/concept-3b-cook-detail.png) **Cook:** step by step, stop with confirmation | ![Judge](docs/screenshots/concept-3c-judge.png) **Judge:** intent mapped to commits, review, decision |
| ![Debrief](docs/screenshots/concept-3d-debrief.png) **Debrief:** change proposals with evidence | ![Stations](docs/screenshots/concept-3e-stations.png) **Stations:** agent profiles and their recipes |

Clickable prototype:

| | |
|---|---|
| ![All projects](docs/screenshots/prototype-projects.png) **Projects:** many projects, shared limits, Sous panel | ![Line](docs/screenshots/prototype-line.png) **Line:** work within one project |

![Workflow](docs/screenshots/prototype-workflow.png)
**Workflow:** the stages of work and who decides at each stage.
