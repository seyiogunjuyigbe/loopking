# LoopKing

Native macOS app for looping an audio file on stage and changing tempo live without changing pitch.
GPL v2 or later. Built with `bash build.sh` (swiftc + clang, universal arm64/x86_64, macOS 12+). No Xcode project.

## Layout
- `App.swift`: SwiftUI screen, CoreAudio output selection, file decoding, keyboard keys.
- `core.cpp`, `core.h`: C API around Rubber Band (real-time, R3 engine): gapless loop, tempo glide (8 BPM/s), seek, BPM detection.
- `third_party/`: Rubber Band 4.0.0, compiled from `single/RubberBandSingle.cpp`. Do not edit.
- `docs/index.html`: GitHub Pages download page. Links to the latest release asset `LoopKing-app.zip`.
- `build.sh` writes `dist/LoopKing-app.zip` and `dist/LoopKing-source.zip`. Release both (GPL).

## Decisions from the owner
- One list of files, one loop playing at a time. Lists are saved only on demand (`.looplist`: path, tab, note).
- Nothing else persists. Every launch starts empty; every load starts at 0:00, original speed.
- Never read tempo from filenames. Detected tempo is informational only: no correction controls.
- Tempo moves in 1 and 5 BPM steps: arrow keys (page-turner pedals) and buttons. Space plays/stops.
- No length limit on files. Keep audio in memory only for files in the list and the loaded loop.
- Smoothness on stage matters most.

## State at 1.1
- The C++ core was tested on Linux (pitch stable across tempo changes, seek correct).
  BPM detection was right on synthetic loops from 75 to 141 BPM and read 65 to 72 as double.
- The 1.1 UI (waveform, SF Symbols, dark theme) had not been built on a Mac when this was written.
- Still to check on the Mac: output device switching mid-play, drag to reorder, typing notes while playing.
- Possible next steps: switch loops on the bar instead of cutting straight over; stream long files from disk.
- Releases: bump `CFBundleShortVersionString` in `build.sh`, run it, then `gh release create vX.Y dist/*.zip`.
