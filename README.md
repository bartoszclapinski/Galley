# Galley

Osobiste centrum dowodzenia zespołem agentów AI do programowania (na start: Claude Code i Cursor).

Galley uruchamia agentów równolegle, każdego we własnym git worktree, pokazuje na żywo, co robią i ile to kosztuje, pilnuje konfliktów między nimi i układa kolejność scalania. Wynik każdej pracy jest sprawdzany względem zamierzenia (intent), a nie tylko tego, czy przechodzą testy. Agenci proponują też ulepszenia swoich instrukcji. Decyzje krytyczne zawsze należą do człowieka.

> Status: projektowanie. Kodu jeszcze nie ma; trwa przygotowanie etapu 1.

![The Line: co się dzieje teraz](docs/screenshots/concept-3a-line.png)

## Słownik

Produkt mówi językiem brygady kuchennej.

| Pojęcie | Znaczenie |
|---|---|
| **Ticket** | zadanie z planu |
| **Intent** | 3–6 sprawdzalnych warunków, po których poznać, że ticket jest naprawdę zrobiony |
| **Station** | profil agenta: narzędzie, model, skille, uprawnienia |
| **Cook** | jeden przebieg agenta na tickecie, we własnym worktree |
| **Line** | wszystko, co pracuje teraz |
| **The Pass** | kontrola jakości: testy, review innym modelem, porównanie z intent |
| **Recipe** | skill lub instrukcja agenta |
| **Debrief** | retro: agenci proponują zmiany w recipes, ustawieniach i procesie |
| **Sous** | asystent (docelowo głosowy), który przyjmuje polecenia |

## Zasady

- **Regulowana autonomia.** Agentom można oddać dużo, ale merge do `main`, usuwanie, nadawanie uprawnień i przekroczenie budżetu zawsze wymagają akceptacji.
- **Adaptery.** Każde narzędzie agentowe to osobny adapter; rdzeń nie wie, z kim rozmawia.
- **Log zdarzeń jest źródłem prawdy** (append-only); widoki i metryki są z niego pochodne.
- **Izolacja.** Każdy cook we własnym worktree; nic nie trafia do `main` bez The Pass.
- **Lekkość.** Małe kroki, żadnych funkcji na zapas.

## Plan

1. Jeden ticket, jedna stacja (Claude Code), log na żywo w terminalu.
2. Worktree na cook, dwie stacje równolegle.
3. Adapter Cursora.
4. Dashboard: line, plan, koszty.
5. The Pass: testy, reviewer na innym modelu, porównanie z intent.
6. Debrief: propozycje zmian recipes sprawdzane na wcześniejszych ticketach.
7. Sous: sterowanie głosowe.

Stack (propozycja): .NET 10 / C#, SQLite, ASP.NET Core + SignalR, xUnit. Agenci sterowani przez ich CLI w trybie headless ze strumieniem JSON.

## Projekt UI

Makiety kierunku wybranego po trzech rundach koncepcji: tabela cooków na żywo z wbudowanym grafem gałęzi.

| | |
|---|---|
| ![Szczegóły cooka](docs/screenshots/concept-3b-cook-detail.png) **Cook:** krok po kroku, zatrzymanie z potwierdzeniem | ![Judge](docs/screenshots/concept-3c-judge.png) **Judge:** intent powiązany z commitami, review, decyzja |
| ![Debrief](docs/screenshots/concept-3d-debrief.png) **Debrief:** propozycje zmian z dowodami | ![Stations](docs/screenshots/concept-3e-stations.png) **Stations:** profile agentów i ich recipes |

Klikalny prototyp:

| | |
|---|---|
| ![Wszystkie projekty](docs/screenshots/prototype-projects.png) **Projects:** wiele projektów, wspólne limity, panel Sous | ![Line](docs/screenshots/prototype-line.png) **Line:** praca w jednym projekcie |

![Workflow](docs/screenshots/prototype-workflow.png)
**Workflow:** etapy pracy i to, kto na którym etapie decyduje.

## Inspiracje

- [T3 Code](https://github.com/pingdotgg/t3code): adaptery agentów, worktree na wątek, strumieniowanie zdarzeń do UI.
