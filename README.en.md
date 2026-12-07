# Completion traffic light

A DSH plugin that reports the current task state with a real traffic light. The light shows up in two places:

- **Inside the client window**: a small light in the status strip under the composer (every platform)
- **Outside the window**: an always-on-top window on the desktop (Windows desktop only) that remembers where you put it

Both are clickable: one click brings DeepSeek Harness forward and opens the first Session that waits for you (or the first running Session when none is waiting).

| Running | Waiting for you | Finished |
| --- | --- | --- |
| ![Running](assets/floating-running.png) | ![Waiting](assets/floating-waiting.png) | ![Finished](assets/floating-done.png) |

## What the lights mean

| Light | State | Meaning |
| --- | --- | --- |
| 🔴 Red | Running | At least one session is running a turn (sub-agents count) |
| 🟡 Amber | Waiting for you | An approval or a question is waiting for your answer |
| 🟢 Green | Finished | Every turn is done; the green light stays lit for another 8 seconds after finishing |
| ⚪ Grey | Idle | Nothing has run since this launch |

## Install

```sh
dsh plugin add dsh-completion-traffic-light
```

Restart DeepSeek Harness and the light under the composer appears; on the Windows desktop a floating window also shows up in the bottom-right corner.

You can also install from GitHub:

```sh
dsh plugin add github:LuckYur/completion-traffic-light
```

## Floating window (Windows desktop)

- First appears in the **bottom-right corner**, always on top; once you drag it, it remembers where you put it (`%LOCALAPPDATA%\dsh-completion-traffic-light\window-pos.txt`) and reopens there, snapping back on screen when the saved position is off-screen
- **Custom background picture**: right-click "Choose background picture…" picks a PNG/JPG/BMP/GIF; the card background becomes that picture, scaled to cover and darkened according to its own brightness (bright pictures get a heavier veil) so the three lights and the label stay readable on any image; "Clear background picture" goes back to the gradient
- **Collapses when idle**: with nothing running it shrinks to a 22 px strip hugging the **nearest screen edge** (left half of the screen collapses to the left, right half to the right); hovering expands it back where you left it, and it collapses again 2.5 seconds after the pointer leaves; any running task expands it immediately
- **Drag** it with the left mouse button; releasing saves the position (dragging the collapsed strip does not change where it reopens)
- **Click** it to open DeepSeek Harness and jump to the first waiting Session (or the first running one)
- **Hover** for 0.6 s to see a summary such as "2 sessions running"
- **Right-click menu**: Back to DeepSeek Harness / Choose background picture… / Clear background picture / Show again / Reset position / Close the traffic light
- **Opacity**: `WindowOpacity` in `floating-window.cs` (default `0.92`; `1.0` is fully opaque)
- **"Close the traffic light"**: closes the window; closing it from that menu is intentional and it stays closed
- **Crash recovery**: if the window dies unexpectedly the Host relaunches it with exponential backoff (1 s, 2 s, 4 s, … capped at 30 s) and never gives up; a window that stays healthy for 30 seconds resets the backoff
- The window is a compiled .NET exe: it declares DPI awareness (so it is not bitmap-stretched on a scaled display), appears in well under a second and stays around 35 MB
- The window closes itself when the Host exits, so no orphan window is left behind

## Configuration

Set `window: false` in the profile patch to keep only the in-window light:

```yaml
- id: completion-traffic-light
  name: 'dsh-completion-traffic-light'
  config:
    window: false
```

## Structure

| File | Purpose |
| --- | --- |
| `index.js` | Host side: listens to `api-session/status`, writes the aggregate state file, starts/reaps the window process and serves the two HTTP routes |
| `floating-window.cs` | Window source: C# + WinForms, watches the state file, paints the three lights and writes the click request |
| `floating-window.exe` | Compiled from the source above; this is what the Host launches |
| `client.js` | Client side: registers into `conversation.composer.dock`, draws the in-window light from `useSessionStatus` and keeps one long-poll for clicks |
| `cordis.patch.yml` | The bundle insert row |
| `locale/*.json` | Plugin title/description and light labels |

The window talks to the Host through a `state.txt` file in a temporary directory; the line is `state|runningCount|waitingCount` (for example `running|2|1`), with `:<epoch-ms>` appended when the state is `done` so the finish animation knows where to start. It reads the file when it changes and polls once a second as a fallback, and exits when its parent process disappears.

A click writes `open-request.txt`, which the Host hands to the page through one long-poll (`GET /plugins/completion-traffic-light/open`, 25 s timeout); the page then calls `openSession`. Clicks older than 5 seconds are ignored. The in-window light asks `GET /plugins/completion-traffic-light/target` for its target directly.

The window keeps a log at `%LOCALAPPDATA%\dsh-completion-traffic-light\window.log` (start, state changes, region repair, clicks, exit); it is cleared once it passes 64 KB.

> After editing `floating-window.cs`, rebuild it with: `csc /nologo /target:winexe /codepage:65001 /optimize+ /out:floating-window.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll floating-window.cs`. The .NET Framework compiler that ships with Windows (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) is enough; no SDK install is needed.
>
> The three images above are rendered by the program itself: `floating-window.exe -Snapshot shot.png -State running -Phase 0.18` (`-State` is `running`/`waiting`/`done`/`idle`, `-Phase` is the 0–1 animation phase).

## Known limits

- The floating window only starts on the **Windows desktop**; in the browser you get the in-window light only (the page stops its long-poll when the route is missing instead of retrying forever).
- The remembered position only makes sense on the same monitor; after unplugging a display the window snaps back to the primary screen.
- Every browser tab keeps one long-poll connection (6 per origin); one click makes exactly one page jump.
