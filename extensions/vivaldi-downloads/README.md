# Orange Island — downloads (Vivaldi / Chromium)

Shows the browser's downloads as a **Downloads** tab in Orange's dynamic island: progress, speed and time left,
with Pause / Resume / Cancel, and Open / Folder when done. While a download runs, the collapsed island shows it
with a small progress ring.

## Install

1. Turn on the dynamic island in Orange (Settings → Dynamic island).
2. In Vivaldi open `vivaldi://extensions` (Chrome: `chrome://extensions`, Edge: `edge://extensions`).
3. Turn on **Developer mode**, click **Load unpacked** and pick this folder (`extensions/vivaldi-downloads`).

It talks only to Orange on `127.0.0.1:47815` (Orange's `IslandPort`). If you changed that port, change `PORT`
at the top of `background.js`.
