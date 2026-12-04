# Clip Controls for Medal

<a href="https://macro-deck.app/store/com.justtorood.clip-controls-for-medal">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png">
    <img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Light.png" height="56">
  </picture>
</a>

Unofficial [Macro Deck](https://macro-deck.app) plugin for the [Medal](https://medal.tv) desktop app on Windows.

## Buttons

- **Save clip**: saves the last moments of the game Medal is recording. Pick a length per button; Medal only offers
  the lengths set under *Settings > Capture Hotkeys*, so add a hotkey for each length you want.
- **Take screenshot**
- **Start or stop long recording**: the button turns red with "REC" while recording.
- **Add bookmark**: marks a moment in the running long recording.
- **Open Medal**

If Medal is closed, pressing any Medal button starts it. Buttons turn grey while they can't work: no game is being
recorded, or (for bookmarks) no long recording runs. Clip and screenshot buttons flash green "SAVED" or red "FAILED"
for a few seconds once Medal reports the result.

## Variables

| Variable | Meaning |
|---|---|
| `medal_connected` | Medal is open and answering |
| `medal_can_clip` | Medal is recording a game, so a clip will save |
| `medal_long_recording` | a long recording is running |
| `medal_long_recording_time` | its length, like `5:12` |
| `medal_game` | the game Medal is recording |
| `medal_clips_this_session` | clips saved since Macro Deck started |
| `medal_last_clip_time` | when the last clip saved, like `21:04` |

## How it works

Medal serves its own Stream Deck plugin a WebSocket on `127.0.0.1:12680`. This plugin uses the same connection, so it
talks only to Medal on this PC. Medal allows one such connection at a time: don't run Medal's Stream Deck plugin
alongside this one. The connection is undocumented and a Medal update may change it.

## Build

```
cd MedalDeck
macrodeck-plugin build --output dist
macrodeck-plugin test --artifact dist/com.justtorood.clip-controls-for-medal-1.0.0.macroDeckPlugin
```

With Medal open, `dotnet run --project MedalDeck.Probe` checks the connection; it saves nothing.

Not affiliated with Medal.tv.
