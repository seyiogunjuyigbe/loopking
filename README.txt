LoopKing
Version 1.7
Loop an audio file on stage and change its tempo live without changing pitch.

Install
1. Unzip LoopKing-app.zip and drag "LoopKing" into Applications.
2. Open it. macOS will block it the first time because it is not notarised.
3. Go to System Settings > Privacy & Security, scroll down and click "Open Anyway".
   (On older macOS: right-click the app and choose Open.)

Keys
Space play/stop, P pause/resume, up/down or +/- 1 BPM (no shift needed), left/right 5 BPM.
Click a loop to get it ready at 0:00, then press play. Double-click plays it straight away.
While a loop plays, a click only lines up the next one. Stop, and the next one is ready.
With Autoplay on, one click plays it.
To listen to a loop before it goes live, choose a Preview output under the list, then click
the headphones on that loop. Choose "Same as output" and the audience hears it too.
If the preview output is unplugged, Preview turns off.
Stop goes back to the start. Pause holds your place: play carries on from there.
Click a paused loop to take it back to 0:00.
Click the big tempo to type one (40 to 240), then press Return. Esc cancels.
Tap T, or the Tap button, on the beat to set the tempo.

Fades and metronome
Fade in and Fade out take 3 seconds. With Fade out on, changing loop fades the old one out first.
The metronome clicks while the loop plays, in the same output, so the audience hears it too.
It follows the detected tempo. If that was read wrong, use /2, x2 or type the right one.

Multitrack
Put the stems of one song in a folder, switch to Multitrack and add the folder. It plays as one loop.
- Stems must all start together on beat 1. WAV files are best: MP3 and M4A can add a small gap.
- Leave a full mix out of the folder, or everything sounds twice.
- Show stems as buttons (on or off) or as tracks (mute, solo, volume).
- "Sync to" brings stems recorded at different tempos to one tempo. Correct a misread stem first.
- Up to 32 stems. All go to one output.
Every load starts with all stems on at full volume.

Licence
Copyright (C) 2026 Seyi Ogunjuyigbe.
Free software under the GNU General Public License, version 2 or later, with NO WARRANTY.
See LICENSE. Uses the Rubber Band Library (C) Particular Programs Ltd, GPL v2 or later.
Source code is in LoopKing-source.zip, shared alongside the app.

Build from source
xcode-select --install, then: bash build.sh
