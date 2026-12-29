# Retainer Price Adjuster

A [Dalamud](https://github.com/goatcorp/Dalamud) plugin for FINAL FANTASY XIV that adjusts retainer
sell prices to undercut the current lowest market board listing by a flat amount of gil — with
failsafes so an aggressive undercut can never happen by accident.

Open your retainer list at an arranger (or summoning bell) and press **Adjust all prices**. The
plugin walks your retainers one by one, checks each listed item against the market board, and
re-prices it to one gil below the lowest competing listing (excluding your own, if that option is
on).

## Features

- **One button, all retainers** — a dock button pinned next to the retainer list, plus `/rpa` and
  a full options window.
- **Failsafes** — never undercuts below a configurable minimum price, never drops a price by more
  than a configurable percentage in one step, and can ask for approval instead of skipping when a
  drop would be unusually large.
- **Dry run mode** — log exactly what would change without touching any price.
- **Auto-repeat** — optionally re-run every N hours while the retainer list is open. The next run
  time is persisted, so the schedule survives leaving the retainers, plugin reloads and game
  restarts: if the interval expired while you were away, it runs as soon as a retainer list is
  open; otherwise it counts down to the stored time (shown next to the Auto-repeat checkbox).
- **Skips empty retainers** — retainers with nothing on the market board are skipped using the
  same game data the list's selling indicator reads, so runs stay fast.
- **Price cache** — reuses the lowest price found for an item for a few minutes instead of
  re-querying the market board on every run.
- **AutoRetainer courtesy yield** — if AutoRetainer is loaded and not suppressed, automatic runs
  are held for a configurable window around your retainers' venture completions so AutoRetainer
  gets space to do its thing. The options window shows whether AutoRetainer was detected.
- **Collision guards** — waits for the retainer list to be open, never fights a sell dialog that
  is already open, and stops cleanly if the retainer price dialog switches item mid-run.

## How it works

Per retainer: `RetainerList` → open retainer menu → "Sell listings" → `RetainerSellList` → per
item → context menu → "Adjust Price" → `RetainerSell` → set asking price → confirm. Market data
comes from the game's own market board interface; no external service is used.

## Installation

1. Build or take the released `RetainerPriceAdjuster.dll` + `RetainerPriceAdjuster.json` (the
   manifest must sit next to the DLL).
2. Copy both into a dev plugin location, e.g. `~/.xlcore/devPlugins/` (Linux) or your
   `devPlugins` folder (Windows).
3. In game: `/xlsettings` → Experimental → Dev Plugin Locations → add the DLL path (or the folder)
   and enable it, then enable the plugin under `/xlplugins` → Dev.

## Usage

- `/rpa` opens the options window; the dock button starts a run directly.
- **Adjust all prices** requires the retainer list window to be open (an arranger must be
  nearby).
- **Auto-repeat** re-runs on your interval while the list is open; the countdown next to the
  checkbox shows time until the next run, or "due" when it is waiting for a clear moment.

## Configuration highlights

| Option | Default | Meaning |
| --- | --- | --- |
| Undercut (gil) | 1 | Gil below the lowest listing to set the price. |
| Max drop % | 25 | Skip an item whose new price is more than this % below its old price. |
| Minimum price | 100 | Never price below this. |
| Ask on large drop | on | Show an approve/skip dialog instead of skipping on big drops. |
| Ignore own listings | on | Don't count your own retainers' listings as competition. |
| Dry run | off | Log changes without applying them. |
| Auto-repeat / interval | off / 1 h | Repeat runs while the list is open; schedule is persisted. |
| Price cache (minutes) | 10 | Reuse a recent lowest price instead of re-querying. |
| Yield around AutoRetainer venture ends | 5 min | Hold auto-runs around venture completions; 0 disables. |
| Sell menu entry index | 2 | Which retainer menu entry is "Sell listings"; adjust if runs stall there. |

Behaviour timings (action delay, step timeouts, listing timeout) are also configurable.

## Building

```
dotnet build -c Release
```

Copy `bin/Release/RetainerPriceAdjuster.dll` **and** `RetainerPriceAdjuster.json` to the dev
plugins folder. Dalamud 15+ refuses dev plugins whose manifest is missing.

## Troubleshooting

- "Open your retainer list first" — talk to an arranger or use a summoning bell, then press again.
- Run stops right after selecting a retainer — the sell menu moved; adjust *Sell menu entry index*.
- Auto-repeat silent — check the retainer list is open, and that AutoRetainer isn't inside its
  yield window (the log says so).