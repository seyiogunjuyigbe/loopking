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
    @Published var typedTempo: String?     // set while a tempo is being typed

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
        typedTempo = nil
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
    /// Return applies what was typed. Anything else leaves the tempo alone, so a half-typed number never plays.
    func applyTyped() {
        let text = (typedTempo ?? "").replacingOccurrences(of: ",", with: ".")
        typedTempo = nil
        if text.isEmpty { return }
        guard let bpm = Double(text), (40...240).contains(bpm) else { status = "Type a tempo from 40 to 240"; return }
        status = ""
        update { $0.target = (bpm * 10).rounded() / 10 }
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

extension Color {
    static let stage = Color(red: 0.055, green: 0.055, blue: 0.065)
    static let side = Color(red: 0.09, green: 0.09, blue: 0.105)
    static let raised = Color.white.opacity(0.08)
    static let hot = Color(red: 1.0, green: 0.58, blue: 0.12)
}

/// Gives a little when pressed, so a tap is felt without looking.
struct Press: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .scaleEffect(configuration.isPressed ? 0.93 : 1)
            .brightness(configuration.isPressed ? 0.12 : 0)
            .animation(.easeOut(duration: 0.1), value: configuration.isPressed)
    }
}

/// Turns off the system highlight and background of the list, which draws its own.
struct PlainSelection: NSViewRepresentable {
    final class Probe: NSView {
        override func viewDidMoveToWindow() { DispatchQueue.main.async { [weak self] in self?.apply() } }
        func apply() {
            var v: NSView? = self
            while let x = v, !(x is NSTableView) { v = x.superview }
            guard let table = v as? NSTableView else { return }
            table.selectionHighlightStyle = .none
            table.backgroundColor = .clear
            table.enclosingScrollView?.drawsBackground = false
        }
    }
    func makeNSView(context: Context) -> Probe { Probe() }
    func updateNSView(_ view: Probe, context: Context) { view.apply() }
}

extension View {
    @ViewBuilder func noSeparator() -> some View {
        if #available(macOS 13, *) { listRowSeparator(.hidden) } else { self }
    }
}

func bpmText(_ bpm: Double) -> String {
    let s = String(format: "%.1f", bpm)
    return s.hasSuffix(".0") ? String(s.dropLast(2)) : s
}

struct ContentView: View {
    @ObservedObject var player: Player
    @State private var importing = false
    @State private var dropping = false

    var body: some View {
        HStack(spacing: 0) {
            sidebar.frame(width: 320).background(Color.side.ignoresSafeArea())
            controls.background(backdrop.ignoresSafeArea())
        }
        .frame(minWidth: 880, minHeight: 640)
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.hot, lineWidth: 3)
            .opacity(dropping ? 1 : 0).ignoresSafeArea().allowsHitTesting(false))
        .onDrop(of: [UTType.fileURL], isTargeted: $dropping) { providers in
            for p in providers {
                _ = p.loadObject(ofClass: URL.self) { url, _ in
                    if let url = url { DispatchQueue.main.async { player.add([url]) } }
                }
            }
            return true
        }
        .preferredColorScheme(.dark)
        .tint(.hot)
        .fileImporter(isPresented: $importing, allowedContentTypes: [.audio], allowsMultipleSelection: true) { result in
            guard case .success(let urls) = result else { return }
            player.add(urls)
        }
    }

    /// Glows while playing, so the state reads at a glance.
    var backdrop: some View {
        ZStack {
            Color.stage
            RadialGradient(colors: [Color.hot.opacity(0.18), .clear], center: .center, startRadius: 0, endRadius: 460)
                .opacity(player.playing ? 1 : 0)
                .animation(.easeOut(duration: 0.35), value: player.playing)
        }
    }

    // MARK: List

    var sidebar: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                small("Open list", "folder") { player.openList() }
                small("Save list", "square.and.arrow.down") { player.saveList() }
                    .disabled(player.paths.isEmpty).opacity(player.paths.isEmpty ? 0.4 : 1)
            }
            if player.paths.isEmpty {
                VStack(spacing: 12) {
                    Image(systemName: "waveform").font(.system(size: 44, weight: .semibold)).foregroundColor(.hot)
                    Text("Drop audio files here").font(.headline).foregroundColor(.secondary)
                }.frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                list
            }
            Button { importing = true } label: {
                Label("Add loops", systemImage: "plus").font(.headline).foregroundColor(.hot)
                    .frame(maxWidth: .infinity).frame(height: 42)
                    .background(RoundedRectangle(cornerRadius: 10).fill(Color.hot.opacity(0.15)))
                    .contentShape(Rectangle())
            }.buttonStyle(Press()).focusable(false)
        }
        .padding(12)
    }

    var list: some View {
        List(selection: Binding<String?>(get: { player.waiting ?? player.selected },
                                         set: { if let p = $0 { player.open(p, play: false) } })) {
            ForEach(player.paths, id: \.self) { path in
                row(path).tag(path).background(PlainSelection()).listRowBackground(rowBack(path)).noSeparator()
            }
            .onMove { player.move($0, $1) }
        }
        .listStyle(.plain)
        .padding(.horizontal, -10)
    }

    func small(_ title: String, _ symbol: String, _ action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Label(title, systemImage: symbol).font(.callout.weight(.medium))
                .frame(maxWidth: .infinity).frame(height: 30)
                .background(RoundedRectangle(cornerRadius: 8).fill(Color.raised))
                .contentShape(Rectangle())
        }.buttonStyle(Press()).focusable(false)
    }

    func rowBack(_ path: String) -> some View {
        let on = path == (player.waiting ?? player.selected)
        return RoundedRectangle(cornerRadius: 10)
            .fill(on ? Color.hot.opacity(0.18) : .clear)
            .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.hot.opacity(on ? 0.7 : 0)))
            .padding(.horizontal, 10).padding(.vertical, 1)
    }

    func row(_ path: String) -> some View {
        let open = path == player.selected
        let noted = !(player.notes[path] ?? "").isEmpty
        return VStack(alignment: .leading, spacing: 3) {
            HStack {
                Image(systemName: open && player.playing ? "speaker.wave.2.fill" : "music.note")
                    .foregroundColor(open ? .hot : .secondary)
                    .frame(width: 18)
                Text(fileName(path)).font(.system(size: 14, weight: .semibold)).foregroundColor(.primary).lineLimit(1)
                Spacer()
                if let loop = player.loops[path] {
                    Text("\(String(format: "%.0f", loop.target)) · \(clockText(Double(loop.left.count) / sampleRate * loop.original / loop.target))")
                        .foregroundColor(open ? .hot : .secondary).monospacedDigit()
                } else if player.failed[path] == nil {
                    LoadingBar(loading: player.loading, path: path).frame(width: 90)
                } else {
                    Text("can't open").foregroundColor(.red)
                }
            }
            .contentShape(Rectangle())
            .simultaneousGesture(TapGesture(count: 2).onEnded { player.open(path, play: true) })
            HStack {
                Image(systemName: "square.and.pencil").font(.system(size: 11))
                    .foregroundColor(noted ? .hot : .secondary).frame(width: 18)
                TextField("Add note", text: Binding(get: { player.notes[path] ?? "" },
                                                    set: { player.notes[path] = $0 }))
                    .textFieldStyle(.plain).font(.system(size: 13, weight: .medium))
                    .foregroundColor(noted ? .hot : .secondary)
            }
        }
        .padding(.vertical, 6).padding(.horizontal, 10)
        .contextMenu { Button("Remove from list") { player.remove(path) } }
    }

    // MARK: Player

    var controls: some View {
        let loop = player.current
        return VStack(spacing: 12) {
            HStack {
                Spacer()
                Image(systemName: "hifispeaker.fill").foregroundColor(.secondary)
                Picker("Output", selection: $player.deviceChoice) {
                    Text("System default").tag(AudioDeviceID(0))
                    ForEach(player.devices) { Text($0.name).tag($0.id) }
                }.labelsHidden().frame(maxWidth: 240).focusable(false)
            }
            Spacer(minLength: 0)
            Text(loop?.name ?? player.waiting.map(fileName) ?? "Pick a loop")
                .font(.system(size: 26, weight: .bold)).lineLimit(1)
                .foregroundColor(loop == nil ? .secondary : .primary)
            if let path = player.selected, let note = player.notes[path], !note.isEmpty {
                Text(note).font(.system(size: 20, weight: .semibold)).foregroundColor(.hot)
                    .multilineTextAlignment(.center).lineLimit(3)
                    .padding(.horizontal, 18).padding(.vertical, 10)
                    .background(RoundedRectangle(cornerRadius: 12).fill(Color.hot.opacity(0.14)))
                    .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Color.hot.opacity(0.45)))
            }
            TempoNumber(player: player, loop: loop)
            .frame(height: 86)
            tempoLine(loop).frame(height: 30)
            if let loop = loop {
                SeekBar(player: player, clock: player.clock,
                        length: Double(loop.left.count) / sampleRate,
                        peaks: loop.peaks,
                        speed: loop.target / loop.original)
                    .padding(.horizontal, 12)
            }
            Spacer(minLength: 0)
            HStack(spacing: 16) {
                step("−5", -5)
                step("−1", -1)
                VStack(spacing: 6) {
                    Button { player.toggle() } label: {
                        Image(systemName: player.playing ? "stop.fill" : "play.fill")
                            .font(.system(size: 42, weight: .bold))
                            .foregroundColor(.black)
                            .frame(width: 108, height: 108)
                            .background(Circle().fill(LinearGradient(colors: [Color(red: 1, green: 0.72, blue: 0.25), .hot],
                                                                     startPoint: .top, endPoint: .bottom)))
                            .shadow(color: Color.hot.opacity(player.playing ? 0.6 : 0), radius: 22)
                            .contentShape(Circle())
                    }
                    .buttonStyle(Press()).focusable(false).padding(.horizontal, 8)
                    .accessibilityLabel(player.playing ? "Stop" : "Play")
                    Text(player.playing ? "Stop" : "Play").font(.system(size: 13, weight: .medium))
                        .foregroundColor(.secondary).accessibilityHidden(true)
                }
                step("+1", 1)
                step("+5", 5)
            }
            .opacity(loop == nil && player.waiting == nil ? 0.35 : 1)
            if let path = player.waiting {
                HStack(spacing: 8) {
                    Text("Loading \(fileName(path))").lineLimit(1).foregroundColor(.secondary)
                    LoadingBar(loading: player.loading, path: path).frame(width: 160)
                }.font(.caption).frame(height: 16)
            } else {
                Text(player.status).foregroundColor(.red).font(.callout).lineLimit(1).frame(height: 16)
            }
        }
        .padding(16)
    }

    /// Detected tempo, and a way back to it once the tempo has been moved.
    func tempoLine(_ loop: Loop?) -> some View {
        HStack(spacing: 12) {
            if let loop = loop {
                Text("Detected tempo \(bpmText(loop.original))").foregroundColor(.secondary)
                if abs(loop.target - loop.original) > 0.001 {
                    Button { player.resetTempo() } label: {
                        Label("Reset speed", systemImage: "arrow.counterclockwise").foregroundColor(.hot)
                            .padding(.horizontal, 12).frame(height: 28)
                            .background(Capsule().fill(Color.hot.opacity(0.15)))
                            .contentShape(Capsule())
                    }.buttonStyle(Press()).focusable(false)
                }
            }
        }.font(.callout.weight(.medium))
    }

    func step(_ title: String, _ delta: Double) -> some View {
        VStack(spacing: 6) {
            Button { player.step(delta) } label: {
                VStack(spacing: -2) {
                    Text(title).font(.system(size: 26, weight: .bold, design: .rounded)).foregroundColor(.white)
                    Text("BPM").font(.system(size: 11, weight: .bold, design: .rounded)).foregroundColor(.secondary)
                }
                .frame(width: 76, height: 76)
                .background(Circle().fill(Color.raised))
                .overlay(Circle().strokeBorder(Color.white.opacity(0.1)))
                .contentShape(Circle())
            }
            .buttonStyle(Press()).focusable(false)
            .accessibilityLabel("\(delta > 0 ? "Faster" : "Slower") by \(Int(abs(delta))) BPM")
            Text(delta > 0 ? "Faster" : "Slower").font(.system(size: 13, weight: .medium)).foregroundColor(.secondary)
                .accessibilityHidden(true)
        }
    }
}

func fileName(_ path: String) -> String {
    URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
}

/// The big tempo. Click it to type one.
struct TempoNumber: View {
    @ObservedObject var player: Player
    let loop: Loop?
    @FocusState private var typing: Bool
    private let face = Font.system(size: 84, weight: .heavy, design: .rounded).monospacedDigit()

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            if player.typedTempo != nil {
                TextField("", text: Binding(get: { player.typedTempo ?? "" },
                                            set: { if player.typedTempo != nil { player.typedTempo = String($0.filter { "0123456789.,".contains($0) }.prefix(5)) } }),
                          prompt: Text(bpmText(loop?.target ?? 0)).foregroundColor(.white.opacity(0.2)))
                    .textFieldStyle(.plain).font(face).foregroundColor(.hot)
                    .multilineTextAlignment(.trailing).frame(width: 230)
                    .focused($typing)
                    .onAppear { DispatchQueue.main.async { typing = true } }
                    .onChange(of: typing) { if !$0 { player.typedTempo = nil } }
                Text("BPM").font(.system(size: 18, weight: .bold, design: .rounded)).foregroundColor(.secondary)
            } else {
                Button { player.typedTempo = "" } label: {
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Text(loop.map { bpmText($0.target) } ?? "–").font(face)
                            .lineLimit(1).minimumScaleFactor(0.5)
                            .foregroundColor(loop == nil ? Color.white.opacity(0.15) : .white)
                        Text("BPM").font(.system(size: 18, weight: .bold, design: .rounded)).foregroundColor(.secondary)
                        if loop != nil { Image(systemName: "square.and.pencil").font(.system(size: 15)).foregroundColor(.secondary) }
                    }.contentShape(Rectangle())
                }
                .buttonStyle(Press()).focusable(false).disabled(loop == nil).help("Click to type a tempo")
            }
        }
    }
}

/// Progress of one file, or "Waiting" until its turn comes.
struct LoadingBar: View {
    @ObservedObject var loading: Loading
    let path: String

    var body: some View {
        if loading.path == path {
            HStack(spacing: 6) {
                ProgressView(value: loading.fraction).controlSize(.small).tint(.hot)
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
                    let count = max(1, min(peaks.count, Int(size.width / 5)))
                    let step = size.width / CGFloat(count)
                    var before = Path(), after = Path()
                    for i in 0..<count {
                        let slice = peaks[(i * peaks.count / count)..<((i + 1) * peaks.count / count)]
                        let x = CGFloat(i) * step
                        let h = max(3, CGFloat(slice.max() ?? 0) * size.height)
                        let bar = CGRect(x: x, y: (size.height - h) / 2, width: 3, height: h)
                        if x < played { before.addRoundedRect(in: bar, cornerSize: CGSize(width: 1.5, height: 1.5)) }
                        else { after.addRoundedRect(in: bar, cornerSize: CGSize(width: 1.5, height: 1.5)) }
                    }
                    context.fill(after, with: .color(.white.opacity(0.22)))
                    context.fill(before, with: .color(.hot))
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
            .frame(height: 100)
            HStack {
                Text(clockText(clock.seconds / speed)).monospacedDigit()
                Spacer()
                Text(clockText(length / speed)).monospacedDigit()
            }.font(.system(size: 15, weight: .semibold, design: .rounded)).foregroundColor(.secondary)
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
                if [36, 76, 53].contains(event.keyCode) {
                    if event.keyCode == 53 { player.typedTempo = nil } else if player.typedTempo != nil { player.applyTyped() }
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
            .windowStyle(.hiddenTitleBar)
    }
}
