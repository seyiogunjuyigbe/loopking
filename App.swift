import SwiftUI
import AVFoundation
import CoreAudio
import AudioToolbox
import UniformTypeIdentifiers

let sampleRate = 48000.0

struct Loop: Identifiable {
    let id = UUID()
    let name: String
    let left: [Float]
    let right: [Float]
    let detected: Double
    let peaks: [Float]     // waveform outline, 0...1
    var original: Double
    var target: Double
}

/// Kept apart from Player so the ticking position does not redraw the list.
final class Clock: ObservableObject {
    @Published var seconds = 0.0      // position in the file
    var dragging = false
}

/// The file being read. Kept apart from Player for the same reason.
final class Loading: ObservableObject {
    @Published var path: String?
    @Published var fraction = 0.0
}

func clockText(_ s: Double) -> String { String(format: "%d:%02d", Int(s) / 60, Int(s) % 60) }

struct OutputDevice: Identifiable, Hashable {
    let id: AudioDeviceID
    let name: String
}

// MARK: - CoreAudio helpers

func address(_ selector: AudioObjectPropertySelector,
             _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: 0)
}

func defaultOutput() -> AudioDeviceID {
    var a = address(kAudioHardwarePropertyDefaultOutputDevice)
    var id = AudioDeviceID(0)
    var size = UInt32(MemoryLayout<AudioDeviceID>.size)
    AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &a, 0, nil, &size, &id)
    return id
}

func outputDevices() -> [OutputDevice] {
    let system = AudioObjectID(kAudioObjectSystemObject)
    var a = address(kAudioHardwarePropertyDevices)
    var size = UInt32(0)
    AudioObjectGetPropertyDataSize(system, &a, 0, nil, &size)
    var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
    AudioObjectGetPropertyData(system, &a, 0, nil, &size, &ids)
    return ids.compactMap { id in
        var streams = address(kAudioDevicePropertyStreams, kAudioObjectPropertyScopeOutput)
        var bytes = UInt32(0)
        AudioObjectGetPropertyDataSize(id, &streams, 0, nil, &bytes)
        if bytes == 0 { return nil }
        var n = address(kAudioObjectPropertyName)
        var name: Unmanaged<CFString>?
        var len = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(id, &n, 0, nil, &len, &name) == noErr, let s = name else { return nil }
        return OutputDevice(id: id, name: s.takeRetainedValue() as String)
    }
}

// MARK: - Player

final class Player: ObservableObject {
    @Published var paths: [String] = []             // the list on the side
    @Published var notes: [String: String] = [:]    // by file path, saved with the list
    @Published var loops: [String: Loop] = [:]      // decoded audio, by file path
    @Published var failed: [String: String] = [:]
    @Published var selected: String?                // path of the loop in the player
    private let decoder = DispatchQueue(label: "decode", qos: .userInitiated)
    let loading = Loading()
    @Published var waiting: String?                 // picked while still loading: opens when ready
    private var playWhenReady = false
    @Published var playing = false
    @Published var devices: [OutputDevice] = []
    @Published var deviceChoice: AudioDeviceID = 0 { didSet { restartEngine() } }   // 0 = system default
    @Published var status = ""

    let clock = Clock()
    private var timer: Timer?
    private let core = lp_create(Int32(sampleRate))!
    private var engine = AVAudioEngine()
    private var observer: NSObjectProtocol?

    init() {
        let t = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            guard let self = self, !self.clock.dragging else { return }
            let now = Double(lp_position(self.core)) / sampleRate
            if now != self.clock.seconds { self.clock.seconds = now }
        }
        RunLoop.main.add(t, forMode: .common)
        timer = t
        devices = outputDevices()
        let system = AudioObjectID(kAudioObjectSystemObject)
        for selector in [kAudioHardwarePropertyDevices, kAudioHardwarePropertyDefaultOutputDevice] {
            var a = address(selector)
            AudioObjectAddPropertyListenerBlock(system, &a, DispatchQueue.main) { [weak self] _, _ in
                guard let self = self else { return }
                self.devices = outputDevices()
                if self.deviceChoice != 0 && !self.devices.contains(where: { $0.id == self.deviceChoice }) {
                    self.deviceChoice = 0      // unplugged: fall back to the system output
                } else {
                    self.restartEngine()
                }
            }
        }
        restartEngine()
    }

    /// Rebuilds the audio graph. The core keeps its place in the loop.
    func restartEngine() {
        if let o = observer { NotificationCenter.default.removeObserver(o) }
        engine.stop()
        engine = AVAudioEngine()

        var id = deviceChoice != 0 ? deviceChoice : defaultOutput()
        if let unit = engine.outputNode.audioUnit {
            AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                 &id, UInt32(MemoryLayout<AudioDeviceID>.size))
        }
        let format = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 2)!
        let core = self.core
        let source = AVAudioSourceNode(format: format) { _, _, frames, list in
            let b = UnsafeMutableAudioBufferListPointer(list)
            lp_render(core, b[0].mData!.assumingMemoryBound(to: Float.self),
                      b[1].mData!.assumingMemoryBound(to: Float.self), Int32(frames))
            return noErr
        }
        engine.attach(source)
        engine.connect(source, to: engine.mainMixerNode, format: format)
        do {
            try engine.start()
            status = ""
        } catch {
            status = "Audio output failed: \(error.localizedDescription)"
        }
        observer = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main
        ) { [weak self] _ in
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) {
                if self?.engine.isRunning == false { self?.restartEngine() }
            }
        }
    }

    var current: Loop? { selected.flatMap { loops[$0] } }
    func add(_ urls: [URL]) {
        for url in urls where !url.hasDirectoryPath && !paths.contains(url.path) {
            paths.append(url.path)
        }
        for url in urls { failed[url.path] = nil }
        preload()
    }
    func remove(_ path: String) {
        paths.removeAll { $0 == path }
        notes[path] = nil
        if waiting == path { waiting = nil }
        release()
    }
    func move(_ from: IndexSet, _ to: Int) { paths.move(fromOffsets: from, toOffset: to) }

    /// Saving is optional: a list file holds only the file locations, nothing else.
    func saveList() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "My set.looplist"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            // one file per line: location, then a tab and the note if there is one
            let lines = paths.map { p -> String in
                let note = (notes[p] ?? "").replacingOccurrences(of: "\t", with: " ")
                return note.isEmpty ? p : p + "\t" + note
            }
            try lines.joined(separator: "\n").write(to: url, atomically: true, encoding: .utf8)
            status = ""
        } catch {
            status = "Could not save the list: \(error.localizedDescription)"
        }
    }
    func openList() {
        let panel = NSOpenPanel()
        panel.message = "Choose a saved .looplist file"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        guard url.pathExtension == "looplist", let text = try? String(contentsOf: url, encoding: .utf8) else {
            status = "That is not a saved list"
            return
        }
        paths = []
        notes = [:]
        waiting = nil
        let entries = text.split(separator: "\n").map {
            $0.split(separator: "\t", maxSplits: 1).map(String.init)
        }
        for e in entries where e.count == 2 { notes[e[0]] = e[1] }
        add(entries.compactMap { $0.first }.map { URL(fileURLWithPath: $0) })
    }

    /// Holds audio only for the files in the list, plus whatever is loaded in the player.
    private func release() {
        let keep = Set(paths)
        loops = loops.filter { keep.contains($0.key) || $0.key == selected }
    }

    /// Reads the listed files in the background, one at a time, so selecting one is instant.
    /// A file picked before it is ready goes next.
    private func preload() {
        release()
        guard loading.path == nil else { return }
        func unread(_ p: String) -> Bool { loops[p] == nil && failed[p] == nil }
        guard let path = waiting.flatMap({ unread($0) ? $0 : nil }) ?? paths.first(where: unread) else { return }
        loading.fraction = 0
        loading.path = path
        decoder.async { [weak self] in
            guard let self = self else { return }
            let result = Result {
                try self.decode(URL(fileURLWithPath: path)) { f in
                    DispatchQueue.main.async { self.loading.fraction = f }
                }
            }
            DispatchQueue.main.async {
                self.loading.path = nil
                // the list may have changed while reading
                if self.paths.contains(path) {
                    switch result {
                    case .success(let loop): self.loops[path] = loop
                    case .failure(let error): self.failed[path] = error.localizedDescription
                    }
                    if self.waiting == path { self.open(path, play: self.playWhenReady) }
                }
                self.preload()
            }
        }
    }

    private func decode(_ url: URL, progress: (Double) -> Void) throws -> Loop {
        func fail(_ m: String) -> NSError { NSError(domain: "LoopKing", code: 1, userInfo: [NSLocalizedDescriptionKey: m]) }
        let file = try AVAudioFile(forReading: url)
        let inFormat = file.processingFormat
        if file.length <= 0 { throw fail("empty file") }
        let channels = min(inFormat.channelCount, 2)
        let outFormat = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: channels)!
        let chunk = AVAudioFrameCount(65536)
        guard let converter = AVAudioConverter(from: inFormat, to: outFormat),
              let input = AVAudioPCMBuffer(pcmFormat: inFormat, frameCapacity: chunk),
              let output = AVAudioPCMBuffer(pcmFormat: outFormat, frameCapacity: chunk) else {
            throw fail("unsupported format")
        }
        var l: [Float] = [], r: [Float] = []
        let expected = Int(Double(file.length) * sampleRate / inFormat.sampleRate) + 4096
        l.reserveCapacity(expected); r.reserveCapacity(expected)
        var readError: Error?
        var shown = 0.0
        while true {
            var error: NSError?
            let state = converter.convert(to: output, error: &error) { _, status in
                do {
                    if file.framePosition < file.length {
                        try file.read(into: input, frameCount: chunk)
                        if input.frameLength > 0 { status.pointee = .haveData; return input }
                    }
                } catch { readError = error }
                status.pointee = .endOfStream
                return nil
            }
            if let e = readError ?? error { throw e }
            let got = Int(output.frameLength)
            l.append(contentsOf: UnsafeBufferPointer(start: output.floatChannelData![0], count: got))
            r.append(contentsOf: UnsafeBufferPointer(start: output.floatChannelData![channels > 1 ? 1 : 0], count: got))
            // the last quarter is tempo detection and the waveform
            let now = 0.75 * Double(file.framePosition) / Double(file.length)
            if now - shown >= 0.01 { shown = now; progress(now) }
            if state == .endOfStream || state == .error || got == 0 { break }
        }
        let n = l.count

        // Trim encoder padding only: near-silence, at most 100 ms per end.
        let limit = Int(sampleRate / 10)
        func quiet(_ i: Int) -> Bool { abs(l[i]) < 0.001 && abs(r[i]) < 0.001 }
        var start = 0, end = n
        while start < min(limit, n) && quiet(start) { start += 1 }
        while n - end < limit && end > start && quiet(end - 1) { end -= 1 }
        l = Array(l[start..<end]); r = Array(r[start..<end])
        if l.count < Int(sampleRate) { throw fail("shorter than one second") }

        var bpm = lp_detect_bpm(l, r, l.count, Int32(sampleRate))
        if bpm <= 0 { bpm = 100 }
        // loudest sample in each of 600 slices, for the waveform
        var peaks = [Float](repeating: 0, count: 600)
        for i in 0..<l.count {
            let k = i * 600 / l.count
            peaks[k] = max(peaks[k], abs(l[i]), abs(r[i]))
        }
        let loudest = max(peaks.max() ?? 1, 0.001)
        peaks = peaks.map { $0 / loudest }
        return Loop(name: url.deletingPathExtension().lastPathComponent, left: l, right: r,
                    detected: bpm, peaks: peaks, original: bpm, target: bpm)
    }

    /// Click opens, double-click also plays. If the file is still loading this happens when it is ready,
    /// and whatever is playing carries on until then.
    func open(_ path: String, play: Bool) {
        NSApp.keyWindow?.makeFirstResponder(nil)    // hand the keys back to playback
        waiting = nil
        if loops[path] == nil {
            if let reason = failed[path] { status = "Cannot open this file: \(reason)"; return }
            status = ""
            waiting = path
            playWhenReady = play
            return
        }
        if path != selected { select(path) }
        if play && !playing { toggle() }
    }

    private func select(_ path: String) {
        // every load starts fresh: detected tempo, normal speed, from the top
        for (p, var l) in loops {
            l.original = l.detected; l.target = l.detected; loops[p] = l
        }
        guard let loop = loops[path] else { return }
        status = ""
        selected = path
        release()
        let resume = playing
        lp_load(core, loop.left, loop.right, loop.left.count)
        lp_set_tempo(core, loop.original, loop.target)
        if resume { lp_play(core) }
    }

    func seek(_ seconds: Double) {
        clock.seconds = seconds
        lp_seek(core, Int(seconds * sampleRate))
    }

    func toggle() {
        guard current != nil else {
            if waiting != nil { playWhenReady = true }
            return
        }
        playing.toggle()
        if !playing { playWhenReady = false }      // stop means stop, also for a loop still loading
        if playing { lp_play(core) } else { lp_stop(core) }
    }

    private func update(_ change: (inout Loop) -> Void) {
        guard let path = selected, var loop = loops[path] else { return }
        change(&loop)
        loops[path] = loop
        lp_set_tempo(core, loop.original, loop.target)
    }

    /// Live tempo step. Lands on whole BPM numbers.
    func step(_ delta: Double) {
        update { $0.target = min(240, max(40, ($0.target + delta).rounded())) }
    }
    func resetTempo() { update { $0.target = $0.original } }

    /// Arrow keys and space, so a page-turner pedal works. Plus and minus need no shift.
    func key(_ event: NSEvent) -> Bool {
        switch event.charactersIgnoringModifiers {
        case "=", "+": step(1); return true
        case "-", "_": step(-1); return true
        default: break
        }
        switch event.keyCode {
        case 49: toggle()          // space
        case 126: step(1)          // up
        case 125: step(-1)         // down
        case 124: step(5)          // right
        case 123: step(-5)         // left
        default: return false
        }
        return true
    }
}

// MARK: - Screen

struct ContentView: View {
    @ObservedObject var player: Player
    @State private var importing = false

    var body: some View {
        HStack(spacing: 0) {
            sidebar.frame(width: 320)
            Divider()
            controls
        }
        .frame(minWidth: 880, minHeight: 640)
        .preferredColorScheme(.dark)
        .fileImporter(isPresented: $importing, allowedContentTypes: [.audio], allowsMultipleSelection: true) { result in
            guard case .success(let urls) = result else { return }
            player.add(urls)
        }
    }

    var sidebar: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Button { player.openList() } label: { Label("Open list", systemImage: "folder") }
                Spacer()
                Button { player.saveList() } label: { Label("Save list", systemImage: "square.and.arrow.down") }.disabled(player.paths.isEmpty)
            }
            List(selection: Binding<String?>(get: { player.waiting ?? player.selected },
                                             set: { if let p = $0 { player.open(p, play: false) } })) {
                ForEach(player.paths, id: \.self) { path in row(path).tag(path) }
                    .onMove { player.move($0, $1) }
            }
            .overlay(Group {
                if player.paths.isEmpty {
                    VStack(spacing: 10) {
                        Image(systemName: "music.note.list").font(.system(size: 40))
                        Text("Drop audio files here")
                    }.foregroundColor(.secondary)
                }
            })
            Button { importing = true } label: {
                Label("Add loops", systemImage: "plus.circle.fill").frame(maxWidth: .infinity)
            }.controlSize(.large)
        }
        .padding(10)
        .onDrop(of: [UTType.fileURL], isTargeted: nil) { providers in
            for p in providers {
                _ = p.loadObject(ofClass: URL.self) { url, _ in
                    if let url = url { DispatchQueue.main.async { player.add([url]) } }
                }
            }
            return true
        }
    }

    func row(_ path: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
        HStack {
            Image(systemName: path == player.selected && player.playing ? "speaker.wave.2.fill" : "music.note")
                .foregroundColor(path == player.selected ? .orange : .secondary)
                .frame(width: 18)
            Text(fileName(path)).lineLimit(1)
            Spacer()
            if let loop = player.loops[path] {
                Text("\(String(format: "%.0f", loop.target)) · \(clockText(Double(loop.left.count) / sampleRate * loop.original / loop.target))")
                    .foregroundColor(.secondary).monospacedDigit()
            } else {
                if player.failed[path] == nil {
                    LoadingBar(loading: player.loading, path: path).frame(width: 90)
                } else {
                    Text("can't open").foregroundColor(.secondary)
                }
            }
        }
        .contentShape(Rectangle())
        .simultaneousGesture(TapGesture(count: 2).onEnded { player.open(path, play: true) })
            TextField("Add note", text: Binding(get: { player.notes[path] ?? "" },
                                                set: { player.notes[path] = $0 }))
                .textFieldStyle(.plain).font(.caption).foregroundColor(.secondary)
                .padding(.leading, 24)
        }
        .padding(.vertical, 4)
        .contextMenu { Button("Remove from list") { player.remove(path) } }
    }

    var controls: some View {
        VStack(spacing: 14) {
            HStack {
                Spacer()
                Image(systemName: "hifispeaker.fill").foregroundColor(.secondary)
                Picker("Output", selection: $player.deviceChoice) {
                    Text("System default").tag(AudioDeviceID(0))
                    ForEach(player.devices) { Text($0.name).tag($0.id) }
                }.frame(maxWidth: 280)
            }
            Spacer()
            Text(player.current?.name ?? player.waiting.map(fileName) ?? "Pick a loop").font(.title2).lineLimit(1)
            if let path = player.selected, let note = player.notes[path], !note.isEmpty {
                Text(note).font(.title3).foregroundColor(.orange).multilineTextAlignment(.center)
            }
            VStack(spacing: 2) {
                readout("BPM", player.current?.target, .primary)
                Text(player.current.map { String(format: "Detected tempo: %.0f BPM", $0.original) } ?? " ")
                    .font(.title3).foregroundColor(.orange)
            }
            if let loop = player.current {
                SeekBar(player: player, clock: player.clock,
                        length: Double(loop.left.count) / sampleRate,
                        peaks: loop.peaks,
                        speed: loop.target / loop.original)
            }
            HStack(spacing: 22) {
                round("chevron.left.2", "5 BPM") { player.step(-5) }
                round("minus", "1 BPM") { player.step(-1) }
                Button { player.toggle() } label: {
                    Image(systemName: player.playing ? "stop.fill" : "play.fill")
                        .font(.system(size: 38, weight: .bold))
                        .foregroundColor(.black)
                        .frame(width: 100, height: 100)
                        .background(Circle().fill(Color.orange))
                        .contentShape(Circle())
                }.buttonStyle(.plain)
                round("plus", "1 BPM") { player.step(1) }
                round("chevron.right.2", "5 BPM") { player.step(5) }
            }
            Button { player.resetTempo() } label: { Label("Reset speed", systemImage: "arrow.counterclockwise") }
            if let path = player.waiting {
                HStack(spacing: 8) {
                    Text("Loading \(fileName(path))").lineLimit(1).foregroundColor(.secondary)
                    LoadingBar(loading: player.loading, path: path).frame(width: 160)
                }.font(.caption).frame(height: 16)
            } else {
                Text(player.status).foregroundColor(.red).font(.caption).frame(height: 16)
            }
        }
        .padding()
    }

    func readout(_ label: String, _ bpm: Double?, _ color: Color) -> some View {
        VStack(spacing: 2) {
            Text(label).font(.headline).foregroundColor(.secondary)
            Text(bpm.map { String(format: "%.1f", $0) } ?? "–")
                .font(.system(size: 60, weight: .bold, design: .rounded)).monospacedDigit()
                .foregroundColor(color)
        }
    }

    func round(_ symbol: String, _ caption: String, _ action: @escaping () -> Void) -> some View {
        VStack(spacing: 6) {
            Button(action: action) {
                Image(systemName: symbol)
                    .font(.system(size: 24, weight: .bold))
                    .frame(width: 66, height: 66)
                    .background(Circle().fill(Color.gray.opacity(0.25)))
                    .contentShape(Circle())
            }.buttonStyle(.plain)
            Text(caption).font(.caption).foregroundColor(.secondary)
        }
    }
}

func fileName(_ path: String) -> String {
    URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
}

/// Progress of one file, or "Waiting" until its turn comes.
struct LoadingBar: View {
    @ObservedObject var loading: Loading
    let path: String

    var body: some View {
        if loading.path == path {
            HStack(spacing: 6) {
                ProgressView(value: loading.fraction).controlSize(.small).tint(.orange)
                Text("\(Int(loading.fraction * 100))%").font(.caption).foregroundColor(.secondary)
                    .monospacedDigit().frame(width: 32, alignment: .trailing)
            }
        } else {
            Text("Waiting").foregroundColor(.secondary).frame(maxWidth: .infinity, alignment: .trailing)
        }
    }
}

/// Waveform with the played part lit. Click or drag to jump.
/// Times are shown as you hear them, so they change with the tempo.
struct SeekBar: View {
    let player: Player
    @ObservedObject var clock: Clock
    let length: Double
    let peaks: [Float]
    let speed: Double

    var body: some View {
        VStack(spacing: 4) {
            GeometryReader { geo in
                Canvas { context, size in
                    let played = CGFloat(min(clock.seconds / length, 1)) * size.width
                    let step = size.width / CGFloat(peaks.count)
                    for (i, peak) in peaks.enumerated() {
                        let x = CGFloat(i) * step
                        let h = max(2, CGFloat(peak) * size.height)
                        let bar = CGRect(x: x, y: (size.height - h) / 2, width: max(1, step * 0.7), height: h)
                        context.fill(Path(bar), with: .color(x < played ? .orange : .gray.opacity(0.4)))
                    }
                    context.fill(Path(CGRect(x: played - 1, y: 0, width: 2, height: size.height)), with: .color(.white))
                }
                .contentShape(Rectangle())
                .gesture(DragGesture(minimumDistance: 0)
                    .onChanged { drag in
                        clock.dragging = true
                        clock.seconds = length * Double(min(max(drag.location.x / geo.size.width, 0), 1))
                    }
                    .onEnded { _ in
                        clock.dragging = false
                        player.seek(min(clock.seconds, length - 0.01))
                    })
            }
            .frame(height: 90)
            HStack {
                Text(clockText(clock.seconds / speed)).monospacedDigit()
                Spacer()
                Text(clockText(length / speed)).monospacedDigit()
            }.foregroundColor(.secondary)
        }
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    let player = Player()
    func applicationDidFinishLaunching(_ note: Notification) {
        NSApp.activate(ignoringOtherApps: true)
        NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [player] event in
            // leave shortcuts and open-file panels alone
            if !event.modifierFlags.intersection([.command, .control, .option]).isEmpty { return event }
            if NSApp.keyWindow is NSSavePanel || NSApp.keyWindow?.sheetParent != nil { return event }
            if NSApp.keyWindow?.firstResponder is NSTextView {
                // Return or Esc finishes typing, so space and arrows work again
                if event.keyCode == 36 || event.keyCode == 53 {
                    NSApp.keyWindow?.makeFirstResponder(nil)
                    return nil
                }
                return event
            }
            return player.key(event) ? nil : event
        }
    }
    func applicationShouldTerminateAfterLastWindowClosed(_ app: NSApplication) -> Bool { true }
}

@main
struct LoopKingApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) var delegate
    var body: some Scene {
        WindowGroup("LoopKing") { ContentView(player: delegate.player) }
    }
}
