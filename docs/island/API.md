# Orange Island API

The dynamic island (Settings → Dynamic island) shows *activities* sent by other apps on the same PC: a title,
a clock the island counts by itself, a checklist and buttons. Clicks come back to the app as events.
It also shows the song playing in Windows' media controls; that part needs no API.

- Address: `http://127.0.0.1:47815` (loopback only; the port is `IslandPort` in `settings.json`).
- Every request needs the header `X-Orange-Island: 1`. Requests with an `Origin` header (web pages) are refused.
- `{app}` and `{id}`: letters, digits, `.`, `_`, `-` (1–40 characters). Up to 4 activities per app.

## Show or update an activity

`PUT /island/v1/apps/{app}/activities/{id}` → `204`

```json
{
  "title": "Write the report",
  "subtitle": "Task",
  "accent": "#4A8FE7",
  "timer": { "mode": "countdown", "running": true, "endsAt": 1767225600000, "total": 1800, "overtime": true },
  "details": [ { "id": "s1", "text": "Outline", "done": true }, { "id": "s2", "text": "Draft", "done": false } ],
  "notes": "Optional longer text",
  "actions": [
    { "id": "pause", "label": "❚❚ Pause", "style": "primary" },
    { "id": "stop", "label": "■ Stop", "confirm": true }
  ],
  "ttl": 120
}
```

- `timer.mode`: `countdown` (uses `endsAt` while running, `remaining` seconds while paused) or `stopwatch`
  (`startedAt` while running, `elapsed` seconds while paused). Times are Unix milliseconds. `total` (seconds)
  draws a progress bar. `overtime: true` keeps a countdown going past zero as `+m:ss`, in red.
- Send the activity again only when something changes; the island counts the seconds.
- `ttl` (seconds, 5–3600, default 120): the activity disappears if it is not sent again in time, so a closed
  app doesn't leave it behind. Long-running activities should be re-sent before it runs out.
- `style`: `primary`, `ok` or `danger`. `confirm: true` asks for a second click.
- A `details` item with `done` is a checklist line the user can tick; without `done` it is plain text.
- `image` (optional): the app's own picture, a mascot or logo, as `"data:image/png;base64,…"` (PNG only, up to
  48 KB). It replaces the dot in the collapsed island and on the card; draw it square, about 64–96 px. Panels take
  it too (on their tab and as a header). A missing or invalid picture falls back to the dot or the icon.

## Remove it

`DELETE /island/v1/apps/{app}/activities/{id}` → `204`

## Receive clicks (long-poll)

`GET /island/v1/apps/{app}/events?after={seq}` waits up to 25 s and returns

```json
{ "seq": 12, "events": [
  { "seq": 11, "activity": "timer", "action": "pause", "item": null, "done": null },
  { "seq": 12, "activity": "timer", "action": null, "item": "s2", "done": true }
] }
```

Call it again with `after` set to the returned `seq`. If Orange restarted, `seq` starts over: when the returned
`seq` is lower than the one you sent, use it from then on.

## Add a tab (panel)

Apps can add a tab to the bar under the open island (downloads, tasks, calendar…). Up to 4 panels per app.

`PUT /island/v1/apps/{app}/panels/{id}` → `204` · `DELETE /island/v1/apps/{app}/panels/{id}` → `204`

```json
{
  "title": "Downloads",
  "icon": "download",
  "accent": "#4A8FE7",
  "badge": 1,
  "live": { "text": "video.mp4", "progress": 0.42 },
  "sections": [
    { "title": "In progress", "rows": [
      { "id": "17", "title": "video.mp4", "subtitle": "12 MB / 80 MB · 3.1 MB/s", "progress": 0.15,
        "actions": [ { "id": "pause", "label": "Pause" }, { "id": "cancel", "label": "✕", "confirm": true } ] }
    ] },
    { "title": "Today", "rows": [ { "id": "t1", "title": "Call the bank", "subtitle": "10:00", "done": false } ] }
  ],
  "empty": "No downloads",
  "actions": [ { "id": "clear", "label": "Clear list" } ],
  "ttl": 600
}
```

- A row button may carry `"run": "open"` or `"run": "reveal"` with `"path"` (a full path on a local drive, like
  `C:\Users\…\file.zip`): on click Orange itself opens that file, or shows it selected in its folder, and still sends
  the event. Browser extensions need it: they can't open a download without a click inside the browser.
- `icon`: `download`, `tasks`, `calendar`, `note`, `timer`, `star`, `bell`, `music` (anything else: a generic icon).
- `badge`: a small number on the tab. `live`: shown in the collapsed island while set (`progress` 0–1 draws a ring).
- A row with `done` has a checkbox; `progress` (0–1) draws a bar under it. Up to 4 sections, 40 rows each, 3 buttons per row.
- `calendar` (optional): `{ "marks": ["2026-12-04", …], "selected": "2026-12-04" }` draws a small month beside the
  rows (all sections then go in one list): today filled, `selected` outlined, a dot on each day in `marks`. ‹ › change
  the month inside the island; clicking a day sends `action: "day"` with `item: "yyyy-MM-dd"`, so the app can send
  that day's rows and `selected`.
- `input` (optional): `{ "placeholder": "Write to…" }` adds a text box under the rows. Clicking it gives it the keyboard
  until Enter, Esc or a click elsewhere; Enter (or ➤) sends `action: "input"` with the typed words in `text`
  (up to 2000 characters). The box keeps its text while the panel is re-sent.
- `ttl` (seconds, 5–86400, default 600): like activities, re-send before it runs out.
- Clicks arrive through the same events long-poll, with `activity` = the panel id: a row button gives
  `action` + `item` (the row id), a checkbox gives `item` + `done`, a button under the rows gives `action` only.
- The user can hide any tab in Settings → Dynamic island.

Browser extensions may call the API (their `Origin` is `chrome-extension://…` or `moz-extension://…`); web pages may
not. See `extensions/vivaldi-downloads` for an example.

## Check that the island is there

`GET /island/v1` → `{ "name": "Orange Island", "version": 1 }`

## Claude Code (built in)

With *Claude Code tab* on (Settings → Dynamic island), Orange adds HTTP hooks to `~/.claude/settings.json`
that post Claude Code's events to `POST /island/v1/claude/hook`. A `PermissionRequest` is held until the user
clicks Allow / Deny / Terminal in the island, or until `IslandClaudeWait` seconds pass (then Claude Code asks in
the terminal as usual). The app name `Claude` is reserved: outside apps get `403` when they write to it.
