# LoopKing

Native macOS app for looping an audio file on stage and changing tempo live without changing pitch.
GPL v2 or later. Built with `bash build.sh` (swiftc + clang, universal arm64/x86_64, macOS 12+). No Xcode project.

## Layout
- `App.swift`: SwiftUI screen, CoreAudio output selection, file decoding, keyboard keys.
- `core.cpp`, `core.h`: C API around Rubber Band (real-time, R3 engine): gapless loop, tempo glide (8 BPM/s), seek, BPM detection.
- `windows/`: the same app for Windows (Avalonia, .NET 10) on the same core. `Player.cs` mirrors `Player` in `App.swift`: change both. `windows/test` drives its window without a screen.
- `third_party/`: Rubber Band 4.0.0, compiled from `single/RubberBandSingle.cpp`. Do not edit.
- `docs/index.html`: GitHub Pages download page. Links to the latest release asset `LoopKing-app.zip`.
- `build.sh` writes `dist/LoopKing-app.zip` and `dist/LoopKing-source.zip`. Release both (GPL).

## Decisions from the owner
- One list of files, one loop playing at a time. Lists are saved only on demand (`.looplist`: path, tab, note).
- Nothing else persists. Every launch starts empty; every load starts at 0:00, original speed.
- Never read tempo from filenames. Detected tempo is informational only, except in Multitrack and while the metronome is on, where it can be corrected.
- Tempo moves in 1 and 5 BPM steps: arrow keys (page-turner pedals) and buttons. Space plays/stops.
- Simple/Multitrack switch, always launches in Simple. A folder is one loop made of stems. Every load starts with all stems on, full level, no solo. Switching mode never interrupts playback.
- Multitrack has two views, buttons and tracks (mute, solo, volume). Solo beats mute. Sync tempo is per folder. No separate outputs.
- Clicking a loop gets it ready at 0:00. While another plays, a click only lines it up as Next; stopping opens it. Double-click plays. Autoplay (off at launch) makes a click play.
- Preview plays one loop next to the live one, on an output the owner picks (off at launch, may be the same as the main one). If that output goes away, preview turns off: it never moves to the PA.
- Pause (P) holds the place. Stop goes back to 0:00.
- Fade in/out (3 s) are off at launch and also apply when switching loops. The metronome shares the loop's output.
- Tempo corrections and time signatures last until quit; they are not saved in lists.
- Keep it simple: a small, effective tool, not a DAW.
- No length limit on files. Keep audio in memory only for files in the list and the loaded loop.
- Smoothness on stage matters most.

## State at 1.1
- The C++ core was tested on Linux (pitch stable across tempo changes, seek correct).
  BPM detection was right on synthetic loops from 75 to 141 BPM and read 65 to 72 as double.
- The 1.1 UI (waveform, SF Symbols, dark theme) had not been built on a Mac when this was written.
- Still to check on the Mac: output device switching mid-play, drag to reorder, typing notes while playing.
- Possible next steps: switch loops on the bar instead of cutting straight over; stream long files from disk.
- Releases: bump `CFBundleShortVersionString` in `build.sh`, run it, then `gh release create vX.Y dist/*.zip`.
