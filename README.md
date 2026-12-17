<p align="center"><img src="icon.png" width="110" alt=""></p>
<h1 align="center">LoopKing</h1>
<p align="center">Loop your backing tracks on stage and change the tempo while they play. The pitch stays put.</p>
<p align="center">
  <a href="https://github.com/seyiogunjuyigbe/loopking/releases/latest/download/LoopKing-app.zip"><b>Download for Mac</b></a> &nbsp;·&nbsp;
  <a href="https://github.com/seyiogunjuyigbe/loopking/releases/latest/download/LoopKing-windows.exe"><b>Download for Windows (beta)</b></a> &nbsp;·&nbsp;
  <a href="https://seyiogunjuyigbe.github.io/loopking/">Website and video</a>
</p>

![LoopKing playing a loop at 125 BPM](docs/simple.png)

LoopKing is for the band leader with a laptop on stage. The band speeds up, you tap a key, and the loop follows. It is a small tool that does one job, not a DAW.

## What it does

- **Tempo while it plays.** Step by 1 or 5 BPM, type a number or tap it in. The loop glides to the new speed.
- **Your set in one list.** Drag files in, reorder them, add notes and save the list.
- **Stems, if you have them.** A folder of stems plays as one loop. Mute, solo or turn down any of them.
- **Metronome and fades.** Play a click along with the loop, and fade in or out over 3 seconds.
- **Line up the next loop.** Click a loop while another plays and it waits as Next. Nothing stops until you do.
- **Preview.** Listen to any loop in your headphones while another plays to the room.
- **Any output.** Send the sound to any audio device on your computer.

![Four stems playing together, each with mute, solo and volume](docs/tracks.png)

## Keys

Most page-turner pedals send arrow keys, so they work too.

| Key | Does |
| --- | --- |
| <kbd>Space</kbd> | Play, or stop and go back to the start |
| <kbd>P</kbd> | Pause, or carry on from the same place |
| <kbd>↑</kbd> <kbd>↓</kbd> or <kbd>+</kbd> <kbd>-</kbd> | 1 BPM faster or slower |
| <kbd>→</kbd> <kbd>←</kbd> | 5 BPM faster or slower |
| <kbd>T</kbd> | Tap the tempo |

## Install

The apps are not signed, so your computer asks before opening one the first time.

**Mac** (macOS 12 or later, Apple silicon or Intel): unzip, drag LoopKing into Applications and open it. Then go to System Settings → Privacy & Security, scroll down and click **Open Anyway**.

**Windows** (10 or 11, 64-bit): open the download. If Windows says it protected your PC, click **More info**, then **Run anyway**.

Older versions are on the [releases page](https://github.com/seyiogunjuyigbe/loopking/releases).

## Build it yourself

**Mac:** install Apple's command line tools with `xcode-select --install`, then run `bash build.sh`.

**Windows:** you need the .NET 10 SDK and the Visual Studio C++ tools. From an x64 Native Tools command prompt, run `windows\build.cmd`.

Both apps share one audio core, `core.cpp`. The Mac screen is `App.swift` (SwiftUI) and the Windows one is in `windows/app` (Avalonia).

## Feedback

Found a bug or tried it at a gig? [Open an issue](https://github.com/seyiogunjuyigbe/loopking/issues). Reports from Windows users are especially useful while that version is in beta.

## License

© 2026 Seyi Ogunjuyigbe. Free software under the [GNU GPL](LICENSE), version 2 or later, with no warranty. Tempo changes use the [Rubber Band Library](https://breakfastquay.com/rubberband/).
