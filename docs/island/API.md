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

## Check that the island is there

`GET /island/v1` → `{ "name": "Orange Island", "version": 1 }`
