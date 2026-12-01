# Completion traffic light

A DSH plugin that reports the current task state with a real traffic light. The light shows up in two places:

- **Inside the client window**: a small light in the status strip under the composer (every platform)
- **Outside the window**: an always-on-top window in the bottom-right corner of the desktop (Windows desktop only)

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

- Sits in the **bottom-right corner**, always on top
- **Collapses when idle**: with nothing running it shrinks to a 14 px strip on the right edge that only shows a status dot; hover expands it, and it collapses again 2.5 seconds after the pointer leaves; any running task expands it immediately
- **Drag** it with the left mouse button
- **Opacity**: `WindowOpacity` in `floating-window.cs` (`1.0` is fully opaque, the default is `0.92`)
- **Double-click or "Back to DeepSeek Harness"**: bring the main window to the front
- **"Close the traffic light"**: closes the window; closing it from that menu is intentional and it stays closed
- **Crash recovery**: if the window dies unexpectedly the Host relaunches it with exponential backoff (1 s, 2 s, 4 s, … capped at 30 s) and never gives up; a window that stays healthy for 30 seconds resets the backoff
- The window is a compiled .NET exe: it appears in well under a second and stays around 35 MB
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
| `index.js` | Host side: listens to `api-session/status`, writes the aggregate state file and starts/reaps the window process |
| `floating-window.cs` | Window source: C# + WinForms, watches the state file and paints the three lights |
| `floating-window.exe` | Compiled from the source above; this is what the Host launches |
| `client.js` | Client side: registers into `conversation.composer.dock` and draws the in-window light from `useSessionStatus` |
| `cordis.patch.yml` | The bundle insert row |
| `locale/*.json` | Plugin title/description and light labels |

The window talks to the Host through a `state.txt` file in a temporary directory (`running` / `waiting` / `done:<epoch-ms>` / `idle`); it also polls that file once a second as a fallback and exits when its parent process disappears.

> After editing `floating-window.cs`, rebuild it with: `csc /nologo /target:winexe /codepage:65001 /optimize+ /out:floating-window.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll floating-window.cs`. The .NET Framework compiler that ships with Windows (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) is enough; no SDK install is needed.
>
> The three images above are rendered by the program itself: `floating-window.exe -Snapshot shot.png -State running -Phase 0.18` (`-State` is `running`/`waiting`/`done`/`idle`, `-Phase` is the 0–1 animation phase).

## Known limits

- The floating window only starts on the **Windows desktop**; in the browser you get the in-window light only.
- The window position is not remembered; a restart puts it back in the bottom-right corner.
