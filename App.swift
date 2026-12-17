import SwiftUI
import AVFoundation
import CoreAudio
import AudioToolbox
import UniformTypeIdentifiers

let sampleRate = 48000.0
let fadeSeconds = 3.0

/// A folder of files that play as one loop. The audio itself lives in the core.
final class Stems {
    let raw = lp_stems_create(Int32(sampleRate))!
    let names: [String]
    var peaks: [[Float]] = []           // one waveform per stem, on a common scale
    init(_ names: [String]) { self.names = names }
    deinit { lp_stems_destroy(raw) }
}

/// What was asked of one entry: a corrected tempo, and for stems a tempo to bring them all to.
struct Setup: Equatable {
    var tempo: Double?
    var sync: Double?
    var own: [String: Double] = [:]     // corrected tempo of one stem, by name
}

/// A time signature. In 6/8 and 12/8 the tempo counts dotted quarters, so three clicks make a beat.
struct Meter: Hashable {
    let name: String, perBeat: Int32, perBar: Int32
    static let common = Meter(name: "4/4", perBeat: 1, perBar: 4)
    static let all = [Meter(name: "2/4", perBeat: 1, perBar: 2), Meter(name: "3/4", perBeat: 1, perBar: 3), common,
                      Meter(name: "5/4", perBeat: 1, perBar: 5), Meter(name: "6/8", perBeat: 3, perBar: 6),
                      Meter(name: "7/8", perBeat: 2, perBar: 7), Meter(name: "12/8", perBeat: 3, perBar: 12)]
}

/// How one stem is heard.
struct Mix: Equatable {
    var on = true
    var solo = false
    var level = 1.0                     // slider, 0...1
}

struct Loop: Identifiable {
    let id = UUID()
    let name: String
    var left: [Float] = []
    var right: [Float] = []
    var stems: Stems?                   // instead of left and right
    var mix: [Mix] = []
    /// While any stem is soloed, only soloed ones sound.
    var heard: [Bool] {
        let solo = mix.contains { $0.solo }
        return mix.map { solo ? $0.solo : $0.on }
    }
    let frames: Int
    var detected: Double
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

enum Field: Equatable { case target, detected, sync, stem(Int) }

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
        let text = s.takeRetainedValue() as String
        if text.hasPrefix("CADefaultDeviceAggregate") { return nil }      // the system's own helper, not an output
        return OutputDevice(id: id, name: text)
    }
}

/// Plays one loop on an output of its own, apart from the player, for a listen before it goes live.
final class Preview {
    private let core = lp_create(Int32(sampleRate))!
    private let engine = AVAudioEngine()
    private var device: AudioDeviceID
    private var observer: NSObjectProtocol?

    init(_ loop: Loop, on device: AudioDeviceID, lost: @escaping () -> Void) throws {
        self.device = device
        if let stems = loop.stems { lp_load_stems(core, stems.raw) } else { lp_load(core, loop.left, loop.right, loop.frames) }
        lp_set_tempo(core, loop.original, loop.target)
        let format = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 2)!
        let source = AVAudioSourceNode(format: format) { [core] _, _, frames, list in
            let b = UnsafeMutableAudioBufferListPointer(list)
            lp_render(core, b[0].mData!.assumingMemoryBound(to: Float.self),
                      b[1].mData!.assumingMemoryBound(to: Float.self), Int32(frames))
            return noErr
        }
        try aim()
        engine.attach(source)
        engine.connect(source, to: engine.mainMixerNode, format: format)
        try engine.start()
        lp_play(core)
        observer = NotificationCenter.default.addObserver(
            forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main
        ) { [weak self] _ in
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) {
                guard let self = self, !self.engine.isRunning else { return }
                do { try self.aim(); try self.engine.start() } catch { lost() }
            }
        }
    }
    deinit {
        if let o = observer { NotificationCenter.default.removeObserver(o) }
        engine.stop()
        lp_destroy(core)
    }

    /// This output or none: a preview must never turn up in the PA by itself.
    private func aim() throws {
        guard let unit = engine.outputNode.audioUnit,
              outputDevices().contains(where: { $0.id == device }),
              AudioUnitSetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                   &device, UInt32(MemoryLayout<AudioDeviceID>.size)) == noErr else {
            throw NSError(domain: "LoopKing", code: 2, userInfo: [NSLocalizedDescriptionKey: "that output is not available"])
        }
    }

    /// Ends without a click, then lets go of the audio.
    func stop() {
        lp_pause(core)
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { withExtendedLifetime(self) {} }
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
    @Published var next: String?                    // clicked while another loop plays: opens when that one stops
    @Published var autoplay = false                 // a click on a loop also starts it
    private var switchBy: Date?                     // set while the old loop fades out before the next one
    @Published var playing = false
    @Published var paused = false                   // holding its place: play carries on from there
    @Published var devices: [OutputDevice] = []
    @Published var deviceChoice: AudioDeviceID = 0 { didSet { restartEngine() } }   // 0 = system default
    @Published var previewChoice: AudioDeviceID? { didSet { stopPreview() } }       // nil = off, 0 = same as the output
    @Published var previewing: String?
    private var preview: Preview?
    private var outputID = AudioDeviceID(0)         // where the sound goes now
    @Published var status = ""
    @Published var typedTempo: String?     // set while a tempo is being typed
    @Published var typingInto = Field.target
    @Published var multitrack = false
    @Published var tracks = false          // Multitrack view: rows with waveforms instead of buttons
    @Published var fadeIn = false { didSet { setFades() } }
    @Published var fadeOut = false { didSet { setFades() } }
    private func setFades() { lp_set_fades(core, fadeIn ? fadeSeconds : 0, fadeOut ? fadeSeconds : 0) }
    @Published var metronome = false { didSet { sendClick() } }
    @Published private var meters: [String: Meter] = [:]    // by path, forgotten on quit
    var meter: Meter {
        get { selected.flatMap { meters[$0] } ?? .common }
        set { if let path = selected { meters[path] = newValue; sendClick() } }
    }
    private func sendClick() { lp_set_click(core, meter.perBeat, metronome ? meter.perBar : 0) }
    private var taps: [TimeInterval] = []
    @Published var setups: [String: Setup] = [:]    // by path, forgotten on quit
    @Published var stale: Set<String> = []          // to be read again with a new setup

    let clock = Clock()
    private var timer: Timer?
    private let core = lp_create(Int32(sampleRate))!
    private var engine = AVAudioEngine()
    private var observer: NSObjectProtocol?

    init() {
        let t = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            guard let self = self else { return }
            self.finishSwitch()
            if self.clock.dragging { return }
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
                if let p = self.previewChoice, p != 0, !self.devices.contains(where: { $0.id == p }) { self.previewChoice = nil }
                if self.deviceChoice != 0 && !self.devices.contains(where: { $0.id == self.deviceChoice }) {
                    self.deviceChoice = 0      // unplugged: fall back to the system output
                } else if !self.engine.isRunning || self.outputID != (self.deviceChoice != 0 ? self.deviceChoice : defaultOutput()) {
                    self.restartEngine()       // otherwise plugging in headphones would interrupt the loop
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
        if id != outputID && previewChoice == 0 { stopPreview() }
        outputID = id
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

    func togglePreview(_ path: String) {
        let stopping = previewing == path
        stopPreview()
        guard !stopping, let choice = previewChoice, let loop = loops[path] else { return }
        do {
            preview = try Preview(loop, on: choice != 0 ? choice : outputID) { [weak self] in self?.stopPreview() }
            previewing = path
            status = ""
        } catch { status = "Preview failed: \(error.localizedDescription)" }
    }
    func stopPreview() {
        preview?.stop()
        preview = nil
        previewing = nil
    }

    var current: Loop? { selected.flatMap { loops[$0] } }
    func add(_ urls: [URL]) {
        if !multitrack && urls.contains(where: \.hasDirectoryPath) { status = "Switch to Multitrack to add a folder of stems" }
        for url in urls where (multitrack || !url.hasDirectoryPath) && !paths.contains(url.path) {
            paths.append(url.path)
        }
        for url in urls { failed[url.path] = nil }
        preload()
    }
    func remove(_ path: String) {
        paths.removeAll { $0 == path }
        notes[path] = nil
        setups[path] = nil
        meters[path] = nil
        stale.remove(path)
        if waiting == path { waiting = nil }
        if next == path { next = nil }
        if previewing == path { stopPreview() }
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
        setups = [:]
        meters = [:]
        stale = []
        waiting = nil
        next = nil
        stopPreview()
        let entries = text.split(separator: "\n").map {
            $0.split(separator: "\t", maxSplits: 1).map(String.init)
        }
        for e in entries where e.count == 2 { notes[e[0]] = e[1] }
        let urls = entries.compactMap { $0.first }.map { URL(fileURLWithPath: $0) }
        if urls.contains(where: \.hasDirectoryPath) { multitrack = true }
        add(urls)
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
        func unread(_ p: String) -> Bool { (loops[p] == nil && failed[p] == nil) || stale.contains(p) }
        guard let path = waiting.flatMap({ unread($0) ? $0 : nil }) ?? selected.flatMap({ stale.contains($0) ? $0 : nil }) ?? next.flatMap({ unread($0) ? $0 : nil }) ?? paths.first(where: unread) else { return }
        loading.fraction = 0
        loading.path = path
        let setup = setups[path] ?? Setup()
        decoder.async { [weak self] in
            guard let self = self else { return }
            let result = Result {
                try self.decode(URL(fileURLWithPath: path), setup) { f in
                    DispatchQueue.main.async { self.loading.fraction = f }
                }
            }
            DispatchQueue.main.async {
                self.loading.path = nil
                // the list may have changed while reading
                if self.paths.contains(path) {
                    if setup == self.setups[path] ?? Setup() { self.stale.remove(path) }
                    switch result {
                    case .success(let loop):
                        if let old = self.loops[path] { self.replace(old, loop, path) } else { self.loops[path] = loop }
                    case .failure(let error) where self.loops[path] != nil:
                        self.stale.remove(path)
                        self.status = "Could not read it again: \(error.localizedDescription)"
                    case .failure(let error): self.failed[path] = error.localizedDescription
                    }
                    if self.waiting == path { self.go(path, play: self.playWhenReady) }
                    if self.failed[path] != nil && self.next == path { self.next = nil }
                }
                self.preload()
            }
        }
    }

    /// Same loop with a new setup: keeps its place, its mix and, if the tempo is the same, its speed.
    private func replace(_ old: Loop, _ new: Loop, _ path: String) {
        var loop = new
        if old.mix.count == loop.mix.count { loop.mix = old.mix }
        if loop.detected == old.detected { loop.target = old.target }
        loops[path] = loop
        guard path == selected else { return }
        let place = Double(lp_position(core)) / Double(old.frames)
        load(loop)
        lp_seek(core, Int(place * Double(loop.frames)))
        if playing && switchBy == nil { lp_resume(core) }
    }

    private func load(_ loop: Loop) {
        if let stems = loop.stems { lp_load_stems(core, stems.raw) } else { lp_load(core, loop.left, loop.right, loop.frames) }
        sendMix(loop)
        sendClick()
        lp_set_tempo(core, loop.original, loop.target)
    }

    /// The slider is squared so that half way sounds about half as loud.
    private func sendMix(_ loop: Loop) {
        for (i, on) in loop.heard.enumerated() { lp_set_stem(core, Int32(i), on ? Float(loop.mix[i].level * loop.mix[i].level) : 0) }
    }

    private func fail(_ m: String) -> NSError { NSError(domain: "LoopKing", code: 1, userInfo: [NSLocalizedDescriptionKey: m]) }

    /// Only these carry encoder padding. Silence in a WAV is part of the loop.
    private func padded(_ url: URL) -> Bool { ["mp3", "m4a", "aac", "mp4"].contains(url.pathExtension.lowercased()) }

    private func decodeFolder(_ url: URL, _ setup: Setup, progress: @escaping (Double) -> Void) throws -> Loop {
        let files = try FileManager.default.contentsOfDirectory(at: url, includingPropertiesForKeys: nil, options: .skipsHiddenFiles)
            .filter { UTType(filenameExtension: $0.pathExtension)?.conforms(to: .audio) == true }
            .sorted { $0.lastPathComponent.localizedStandardCompare($1.lastPathComponent) == .orderedAscending }
        if files.isEmpty { throw fail("no audio files in this folder") }
        if files.count > Int(LP_MAX_STEMS) { throw fail("more than \(LP_MAX_STEMS) stems") }
        let stems = Stems(files.map { $0.deletingPathExtension().lastPathComponent })
        let reading = setup.sync == nil ? 0.9 : 0.3
        for (i, file) in files.enumerated() {
            do {
                let (l, r) = try read(file) { progress(reading * (Double(i) + $0) / Double(files.count)) }
                if lp_stems_add(stems.raw, l, r, l.count) == 0 { throw fail("empty file") }
            } catch { throw fail("\(file.lastPathComponent): \(error.localizedDescription)") }
        }
        final class Report { let tell: (Double) -> Void; var last = 0.0; init(_ f: @escaping (Double) -> Void) { tell = f } }
        let report = Report { progress(reading + (1 - reading) * $0) }
        let own = stems.names.map { setup.own[$0] ?? 0 }
        let fine = withExtendedLifetime(report) {
            lp_stems_finish(stems.raw, files.allSatisfy(padded) ? 1 : 0, setup.sync ?? 0, own, { context, f in
                let r = Unmanaged<Report>.fromOpaque(context!).takeUnretainedValue()
                if f - r.last >= 0.01 { r.last = f; r.tell(f) }
            }, Unmanaged.passUnretained(report).toOpaque())
        }
        if fine == 0 { throw fail("shorter than one second") }
        var peaks = [Float](repeating: 0, count: 600)
        lp_stems_peaks(stems.raw, &peaks, 600)
        stems.peaks = files.indices.map { i in
            var p = [Float](repeating: 0, count: 600)
            lp_stems_stem_peaks(stems.raw, Int32(i), &p, 600)
            return p
        }
        let loudest = max(stems.peaks.compactMap { $0.max() }.max() ?? 1, 0.001)
        stems.peaks = stems.peaks.map { $0.map { $0 / loudest } }
        let bpm = setup.sync ?? setup.tempo ?? lp_stems_bpm(stems.raw)
        return Loop(name: url.lastPathComponent, stems: stems, mix: files.map { _ in Mix() }, frames: lp_stems_frames(stems.raw),
                    detected: bpm, peaks: peaks, original: bpm, target: bpm)
    }

    private func read(_ url: URL, progress: (Double) -> Void) throws -> ([Float], [Float]) {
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
            let now = Double(file.framePosition) / Double(file.length)
            if now - shown >= 0.01 { shown = now; progress(now) }
            if state == .endOfStream || state == .error || got == 0 { break }
        }
        return (l, r)
    }

    private func decode(_ url: URL, _ setup: Setup, progress: @escaping (Double) -> Void) throws -> Loop {
        if url.hasDirectoryPath { return try decodeFolder(url, setup, progress: progress) }
        // the last quarter is tempo detection and the waveform
        var (l, r) = try read(url) { progress(0.75 * $0) }
        let n = l.count

        // Trim encoder padding only: near-silence, at most 100 ms per end.
        let limit = padded(url) ? Int(sampleRate / 10) : 0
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
        return Loop(name: url.deletingPathExtension().lastPathComponent, left: l, right: r, frames: l.count,
                    detected: bpm, peaks: peaks, original: bpm, target: bpm)
    }

    /// Click gets a loop ready at 0:00, double-click (or Autoplay) also plays it.
    /// While another loop plays, a click only lines it up: the music carries on.
    func open(_ path: String, play: Bool) {
        NSApp.keyWindow?.makeFirstResponder(nil)    // hand the keys back to playback
        if !play && playing && path != selected && path != waiting {
            if let reason = failed[path] { status = "Cannot open this file: \(reason)"; return }
            status = ""
            next = path
            return
        }
        go(path, play: play)
    }

    /// If the file is still loading this happens when it is ready, and whatever is playing carries on until then.
    private func go(_ path: String, play: Bool) {
        next = nil
        // the list may send the same pick twice; that must not undo a double-click
        let play = play || (waiting == path && playWhenReady)
        waiting = nil
        if loops[path] == nil {
            if let reason = failed[path] { status = "Cannot open this file: \(reason)"; return }
            status = ""
            waiting = path
            playWhenReady = play
            return
        }
        if path == selected {
            if switchBy != nil { switchBy = nil; if playing { lp_resume(core) } }     // changed your mind: stay
            if paused { paused = false; seek(0) }
        } else if switchBy != nil || (fadeOut && selected != nil && lp_is_sounding(core) != 0) {
            waiting = path
            playWhenReady = play
            if !play { playing = false }
            if switchBy == nil { switchBy = Date().addingTimeInterval(fadeSeconds + 1); lp_stop(core) }
            return
        } else {
            if !play { playing = false }
            select(path)
        }
        if play && !playing { toggle() }
    }

    /// The old loop has faded out, so the one that was picked can start.
    private func finishSwitch() {
        guard let by = switchBy, lp_is_sounding(core) == 0 || Date() > by else { return }
        switchBy = nil
        guard let path = waiting else { playing = false; return }
        guard loops[path] != nil else { return }      // opens when it has loaded
        waiting = nil
        select(path)
        if playWhenReady && !playing { toggle() }
    }

    private func select(_ path: String) {
        // every load starts fresh: detected tempo, normal speed, from the top
        for (p, var l) in loops {
            l.original = l.detected; l.target = l.detected
            l.mix = l.mix.map { _ in Mix() }; loops[p] = l
        }
        guard let loop = loops[path] else { return }
        status = ""
        typedTempo = nil
        paused = false
        if previewing == path { stopPreview() }      // it is live now
        selected = path
        release()
        let resume = playing
        load(loops[path] ?? loop)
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
        let after = playing ? next : nil
        next = nil
        if let path = after, loops[path] != nil { go(path, play: false); return }
        playing.toggle()
        playWhenReady = playing      // also for a loop still loading or waiting for a fade
        if switchBy == nil { if !playing { lp_stop(core) } else if paused { lp_resume(core) } else { lp_play(core) } }
        paused = false
        if let path = after { waiting = path }      // still loading
    }

    /// Holds the place in the loop. Again, or play, carries on from there.
    func pause() {
        guard playing, switchBy == nil else { if paused { toggle() }; return }
        playing = false
        playWhenReady = false
        paused = true
        lp_pause(core)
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
    /// Sets the tempo from the third tap on. A pause of two seconds starts a new count.
    func tap(at time: TimeInterval) {
        if let last = taps.last, time - last > 2 || time <= last { taps = [] }
        taps = taps.suffix(7) + [time]
        guard taps.count > 2 else { return }
        let bpm = 60 * Double(taps.count - 1) / (time - taps[0])
        update { $0.target = min(240, max(40, bpm.rounded())) }
    }
    /// Return applies what was typed. Anything else leaves the tempo alone, so a half-typed number never plays.
    func applyTyped() {
        let text = (typedTempo ?? "").replacingOccurrences(of: ",", with: ".")
        typedTempo = nil
        if text.isEmpty { return }
        let field = typingInto
        guard let bpm = Double(text), (40...240).contains(bpm) else { status = "Type a tempo from 40 to 240"; return }
        status = ""
        let value = (bpm * 10).rounded() / 10
        switch field {
        case .target: update { $0.target = value }
        case .detected: correct(value)
        case .sync: setUp { $0.sync = value }
        case .stem(let i): correctStem(i, value)
        }
    }
    func type(_ field: Field) { typingInto = field; typedTempo = "" }

    // MARK: Multitrack

    private func remix(_ change: (inout Loop) -> Void) {
        update(change)
        if let loop = current { sendMix(loop) }
    }
    /// Turns this stem on or off as heard and leaves the rest alone, so a solo becomes plain mutes first.
    func toggleStem(_ i: Int) {
        remix { l in
            for (k, on) in l.heard.enumerated() { l.mix[k].on = on; l.mix[k].solo = false }
            l.mix[i].on.toggle()
        }
    }
    func mute(_ i: Int) { remix { $0.mix[i].on.toggle() } }
    func solo(_ i: Int) { remix { $0.mix[i].solo.toggle() } }
    func setLevel(_ i: Int, _ level: Double) { remix { $0.mix[i].level = level } }
    /// The tempo was misread. The sound does not change, only the numbers.
    func correct(_ bpm: Double) {
        guard let path = selected, (30...300).contains(bpm) else { return }
        setups[path, default: Setup()].tempo = bpm
        update { $0.target *= bpm / $0.original; $0.original = bpm; $0.detected = bpm }
    }
    func correctStem(_ i: Int, _ bpm: Double) {
        guard let name = current?.stems?.names[i], (30...300).contains(bpm) else { return }
        setUp { $0.own[name] = bpm }
    }
    func stemTempo(_ i: Int) -> Double {
        guard let path = selected, let stems = current?.stems else { return 0 }
        return setups[path]?.own[stems.names[i]] ?? lp_stems_own_bpm(stems.raw, Int32(i))
    }
    var sync: Double? { selected.flatMap { setups[$0]?.sync } }
    /// Stretches the stems again in the background. What is playing carries on until that is ready.
    func setUp(_ change: (inout Setup) -> Void) {
        guard let path = selected, paths.contains(path), current?.stems != nil else { return }
        change(&setups[path, default: Setup()])
        stale.insert(path)
        preload()
    }
    var typedText: Binding<String> {
        Binding(get: { self.typedTempo ?? "" },
                set: { if self.typedTempo != nil { self.typedTempo = String($0.filter { "0123456789.,".contains($0) }.prefix(5)) } })
    }
    func resetTempo() { update { $0.target = $0.original } }

    /// Arrow keys and space, so a page-turner pedal works. Plus and minus need no shift.
    func key(_ event: NSEvent) -> Bool {
        switch event.charactersIgnoringModifiers {
        case "=", "+": step(1); return true
        case "-", "_": step(-1); return true
        case "t", "T": if !event.isARepeat { tap(at: event.timestamp) }; return true
        case "p", "P": if !event.isARepeat { pause() }; return true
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

/// A real button, so the list does not take the click for a pick.
struct PreviewButton: NSViewRepresentable {
    let on: Bool
    let action: () -> Void
    final class Target: NSObject { var action = {}; @objc func press() { action() } }
    func makeCoordinator() -> Target { Target() }
    func makeNSView(context: Context) -> NSButton {
        let b = NSButton(title: "", target: context.coordinator, action: #selector(Target.press))
        b.isBordered = false
        b.imagePosition = .imageOnly
        b.refusesFirstResponder = true
        return b
    }
    func updateNSView(_ b: NSButton, context: Context) {
        context.coordinator.action = action
        b.isEnabled = context.environment.isEnabled
        b.image = NSImage(systemSymbolName: on ? "stop.circle.fill" : "headphones", accessibilityDescription: on ? "Stop preview" : "Preview")
        b.contentTintColor = on ? NSColor(Color.hot) : .secondaryLabelColor
        b.toolTip = on ? "Stop the preview" : "Listen to this loop in the preview output"
    }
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
    @State private var sideWidth: CGFloat = 320
    @State private var dragFrom: CGFloat?

    var body: some View {
        GeometryReader { area in
            // the player side never gets narrower than its buttons
            let widest = min(area.size.width / 2, area.size.width - 560), side = min(max(240, sideWidth), widest)
            HStack(spacing: 0) {
                sidebar.frame(width: side).background(Color.side.ignoresSafeArea())
                controls.frame(maxWidth: .infinity, maxHeight: .infinity).background(backdrop.ignoresSafeArea())
            }
            .overlay(divider(side, widest).offset(x: side - 4), alignment: .leading)
        }
        .frame(minWidth: 880, minHeight: player.multitrack ? 780 : 680)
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
        .fileImporter(isPresented: $importing, allowedContentTypes: player.multitrack ? [.audio, .folder] : [.audio], allowsMultipleSelection: true) { result in
            guard case .success(let urls) = result else { return }
            player.add(urls)
        }
    }

    /// The edge of the list. Drag it to make the list wider or narrower.
    func divider(_ side: CGFloat, _ widest: CGFloat) -> some View {
        Color.clear.frame(width: 8).contentShape(Rectangle())
            .onHover { if $0 { NSCursor.resizeLeftRight.push() } else { NSCursor.pop() } }
            .gesture(DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged {
                    if dragFrom == nil { dragFrom = side }
                    sideWidth = min(max(240, dragFrom! + $0.translation.width), widest)
                }
                .onEnded { _ in dragFrom = nil })
            .accessibilityHidden(true)
    }

    /// Glows while playing, so the state reads at a glance.
    var backdrop: some View {
        ZStack {
            Color.stage
            RadialGradient(colors: [Color.hot.opacity(0.18), .clear], center: .center, startRadius: 0, endRadius: 460)
                .opacity(player.playing ? 1 : 0)
                .animation(.easeOut(duration: (player.playing ? player.fadeIn : player.fadeOut) ? fadeSeconds : 0.35), value: player.playing)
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
                    Text(player.multitrack ? "Drop audio files or\nfolders of stems here" : "Drop audio files here").multilineTextAlignment(.center).font(.headline).foregroundColor(.secondary)
                }.frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                list
            }
            HStack(spacing: 8) {
                Image(systemName: "headphones").foregroundColor(player.previewChoice == nil ? .secondary : .hot)
                Text("Preview").font(.system(size: 13, weight: .medium)).foregroundColor(.secondary).fixedSize()
                Picker("Preview output", selection: $player.previewChoice) {
                    Text("Off").tag(AudioDeviceID?.none)
                    Text("Same as output").tag(AudioDeviceID?.some(0))
                    ForEach(player.devices) { Text($0.name).tag(AudioDeviceID?.some($0.id)) }
                }.labelsHidden().focusable(false)
            }
            .padding(.horizontal, 4)
            .help("Where to listen to a loop before it goes live. Adds a headphone button to every loop in the list")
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
                                         set: { if let p = $0, !clickedControl { player.open(p, play: player.autoplay) } })) {
            ForEach(player.paths, id: \.self) { path in
                row(path).tag(path).background(PlainSelection()).listRowBackground(rowBack(path)).noSeparator()
            }
            .onMove { player.move($0, $1) }
        }
        .listStyle(.plain)
        .padding(.horizontal, -10)
    }

    /// Writing a note on another loop, or previewing it, must not touch the one that is playing.
    var clickedControl: Bool {
        guard let e = NSApp.currentEvent, [.leftMouseDown, .leftMouseUp].contains(e.type) else { return false }
        var view = e.window?.contentView?.hitTest(e.locationInWindow)
        while let v = view { if v is NSTextField || v is NSTextView || v is NSButton { return true }; view = v.superview }
        return false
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
            HStack(spacing: 6) {
            HStack {
                Image(systemName: open && player.playing ? "speaker.wave.2.fill" : player.loops[path]?.stems != nil ? "square.stack.3d.up.fill" : "music.note")
                    .foregroundColor(open ? .hot : .secondary)
                    .frame(width: 18)
                Text(fileName(path)).font(.system(size: 14, weight: .semibold)).foregroundColor(.primary).lineLimit(1)
                Spacer(minLength: 4)
                if player.next == path {
                    Text("NEXT").font(.system(size: 10, weight: .heavy)).foregroundColor(.black).fixedSize()
                        .padding(.horizontal, 6).padding(.vertical, 2).background(Capsule().fill(Color.hot))
                }
                if let loop = player.loops[path], !player.stale.contains(path) {
                    Text("\(String(format: "%.0f", loop.target)) · \(clockText(Double(loop.frames) / sampleRate * loop.original / loop.target))")
                        .foregroundColor(open ? .hot : .secondary).monospacedDigit()
                } else if player.failed[path] == nil {
                    LoadingBar(loading: player.loading, path: path).frame(width: 90)
                } else {
                    Text("can't open").foregroundColor(.red)
                }
            }
            .contentShape(Rectangle())
            .simultaneousGesture(TapGesture(count: 2).onEnded { player.open(path, play: true) })
            // the list says nothing when the row it has selected is clicked again
            .simultaneousGesture(TapGesture().onEnded { if player.autoplay || player.next != nil || path != (player.waiting ?? player.selected) { player.open(path, play: player.autoplay) } })
            if player.previewChoice != nil {
                PreviewButton(on: player.previewing == path) { player.togglePreview(path) }
                    .frame(width: 26, height: 20).disabled(player.loops[path] == nil).opacity(player.loops[path] == nil ? 0.3 : 1)
            }
            }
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
                Picker("Mode", selection: $player.multitrack) {
                    Text("Simple").tag(false)
                    Text("Multitrack").tag(true)
                }.pickerStyle(.segmented).labelsHidden().frame(width: 180).focusable(false)
                if player.multitrack {
                    Picker("View", selection: $player.tracks) {
                        Image(systemName: "square.grid.2x2.fill").accessibilityLabel("Buttons").tag(false)
                        Image(systemName: "list.bullet").accessibilityLabel("Tracks").tag(true)
                    }.pickerStyle(.segmented).labelsHidden().frame(width: 76).focusable(false).help("Stems as buttons or as tracks")
                }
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
                if player.multitrack, player.tracks, let stems = loop.stems {
                    StemTracks(player: player, stems: stems, loop: loop)
                } else {
                    SeekBar(player: player, clock: player.clock,
                            length: Double(loop.frames) / sampleRate,
                            peaks: loop.peaks,
                            speed: loop.target / loop.original,
                            height: player.multitrack && loop.stems != nil ? 64 : 100)
                        .padding(.horizontal, 12)
                }
                if let stems = loop.stems {
                    if player.multitrack {
                        if !player.tracks { StemButtons(player: player, stems: stems, on: loop.heard) }
                        if lp_stems_uneven(stems.raw) != 0 {
                            Text("Stems have different lengths").font(.caption).foregroundColor(.hot)
                        }
                    } else if loop.heard.contains(false) {
                        let n = loop.heard.filter { !$0 }.count
                        Text("\(n) stem\(n == 1 ? "" : "s") muted").font(.callout.weight(.medium)).foregroundColor(.hot)
                    }
                }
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
                    Button { player.pause() } label: {
                        HStack(spacing: 6) {
                            Text(player.paused ? "Resume" : "Pause").foregroundColor(player.paused ? .black : .white)
                            Text("P").foregroundColor(player.paused ? .black.opacity(0.55) : .secondary)
                        }
                        .font(.system(size: 13, weight: .semibold)).fixedSize()
                        .frame(width: 96, height: 28)
                        .background(Capsule().fill(player.paused ? Color.hot : Color.raised)).contentShape(Capsule())
                    }
                    .buttonStyle(Press()).focusable(false).disabled(!player.playing && !player.paused)
                    .opacity(player.playing || player.paused ? 1 : 0.4)
                    .help("Hold your place in the loop, or press P").accessibilityLabel(player.paused ? "Resume" : "Pause")
                }
                step("+1", 1)
                step("+5", 5)
            }
            .opacity(loop == nil && player.waiting == nil ? 0.35 : 1)
            HStack(spacing: 10) {
                pill("Metronome", $player.metronome).help("Click along with the loop, in the same output")
                Picker("Time signature", selection: $player.meter) {
                    ForEach(Meter.all, id: \.self) { Text($0.name).tag($0) }
                }.labelsHidden().frame(width: 70).focusable(false).disabled(loop == nil).help("Time signature")
                pill("Autoplay", $player.autoplay).help("Clicking a loop starts it. Off: it waits for play")
                pill("Fade in", $player.fadeIn).help("Fade in over \(Int(fadeSeconds)) seconds")
                pill("Fade out", $player.fadeOut).help("Fade out over \(Int(fadeSeconds)) seconds")
            }
            if let path = player.waiting {
                HStack(spacing: 8) {
                    let ready = player.loops[path] != nil
                    Text("\(ready ? "Next:" : "Loading") \(fileName(path))").lineLimit(1).foregroundColor(.secondary)
                    if !ready { LoadingBar(loading: player.loading, path: path).frame(width: 160) }
                }.font(.caption).frame(height: 16)
            } else if let path = player.next, player.status.isEmpty {
                HStack(spacing: 6) {
                    Text("Next:").foregroundColor(.hot)
                    Text(nextText(path)).foregroundColor(.white)
                }.font(.system(size: 13, weight: .semibold)).lineLimit(1).frame(height: 16)
            } else {
                Text(player.status).foregroundColor(.red).font(.callout).lineLimit(1).frame(height: 16)
            }
        }
        .padding(16)
    }

    func nextText(_ path: String) -> String {
        var parts = [fileName(path)]
        if let l = player.loops[path] { parts += [bpmText(l.target) + " BPM", clockText(Double(l.frames) / sampleRate * l.original / l.target)] } else { parts.append("loading") }
        if let note = player.notes[path], !note.isEmpty { parts.append(note) }
        return parts.joined(separator: " · ")
    }

    /// Detected tempo, and a way back to it once the tempo has been moved.
    func tempoLine(_ loop: Loop?) -> some View {
        HStack(spacing: 12) {
            if let loop = loop {
                if !player.multitrack && !player.metronome {
                    Text("Detected tempo \(bpmText(loop.original))").foregroundColor(.secondary)
                } else if player.sync == nil {
                    Text("Detected").foregroundColor(.secondary)
                    TempoFix(player: player, field: .detected, bpm: loop.original) { player.correct($0) }
                }
                if player.multitrack, loop.stems != nil {
                    Text(player.sync == nil ? "Sync to" : "Synced to").foregroundColor(.secondary)
                    SmallTempo(player: player, field: .sync, shown: player.sync.map(bpmText) ?? "Off")
                    if player.sync != nil {
                        Button { player.setUp { $0.sync = nil } } label: { Image(systemName: "xmark.circle.fill").foregroundColor(.secondary) }
                            .buttonStyle(Press()).focusable(false).help("Turn sync off").accessibilityLabel("Turn sync off")
                    }
                }
                if abs(loop.target - loop.original) > 0.001 {
                    Button { player.resetTempo() } label: {
                        Label("Reset speed", systemImage: "arrow.counterclockwise").foregroundColor(.hot).fixedSize()
                            .padding(.horizontal, 12).frame(height: 28)
                            .background(Capsule().fill(Color.hot.opacity(0.15)))
                            .contentShape(Capsule())
                    }.buttonStyle(Press()).focusable(false)
                }
            }
        }.font(.callout.weight(.medium))
    }

    func pill(_ title: String, _ on: Binding<Bool>) -> some View {
        Button { on.wrappedValue.toggle() } label: {
            Text(title).font(.system(size: 13, weight: .semibold)).foregroundColor(on.wrappedValue ? .black : .secondary)
                .padding(.horizontal, 16).frame(height: 28)
                .background(Capsule().fill(on.wrappedValue ? Color.hot : Color.raised)).contentShape(Capsule())
        }
        .buttonStyle(Press()).focusable(false)
        .accessibilityValue(on.wrappedValue ? "On" : "Off")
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
    let url = URL(fileURLWithPath: path)
    return url.hasDirectoryPath ? url.lastPathComponent : url.deletingPathExtension().lastPathComponent
}

/// A small tempo you can click and type over.
struct SmallTempo: View {
    @ObservedObject var player: Player
    let field: Field
    let shown: String
    @FocusState private var typing: Bool

    var body: some View {
        Group {
            if player.typedTempo != nil && player.typingInto == field {
                TextField("", text: player.typedText, prompt: Text("BPM"))
                    .textFieldStyle(.plain).multilineTextAlignment(.center).foregroundColor(.hot).frame(width: 44)
                    .focused($typing)
                    .onAppear { DispatchQueue.main.async { typing = true } }
                    .onChange(of: typing) { if !$0 && player.typingInto == field { player.typedTempo = nil } }
            } else {
                Button { player.type(field) } label: {
                    Text(shown).foregroundColor(.primary).monospacedDigit().frame(minWidth: 44).contentShape(Rectangle())
                }.buttonStyle(Press()).focusable(false).help("Click to type a tempo")
            }
        }
        .padding(.horizontal, 4).frame(height: 24)
        .background(RoundedRectangle(cornerRadius: 6).fill(Color.raised))
    }
}

/// A tempo read from the audio, with ways to put it right.
struct TempoFix: View {
    @ObservedObject var player: Player
    let field: Field
    let bpm: Double
    let set: (Double) -> Void

    var body: some View {
        HStack(spacing: 4) {
            button("÷2", "Half", bpm / 2)
            SmallTempo(player: player, field: field, shown: bpmText(bpm))
            button("×2", "Double", bpm * 2)
        }
    }
    func button(_ title: String, _ spoken: String, _ value: Double) -> some View {
        Button { set(value) } label: {
            Text(title).foregroundColor(.secondary).frame(width: 26, height: 24)
                .background(RoundedRectangle(cornerRadius: 6).fill(Color.raised)).contentShape(Rectangle())
        }.buttonStyle(Press()).focusable(false).accessibilityLabel("\(spoken) the detected tempo")
    }
}

/// Lit is heard.
struct StemButton: View {
    let player: Player
    let name: String
    let index: Int
    let on: Bool

    var body: some View {
        Button { player.toggleStem(index) } label: {
            Text(name).font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                .foregroundColor(on ? .black : .secondary)
                .padding(.horizontal, 8).frame(maxWidth: .infinity).frame(height: 36)
                .background(RoundedRectangle(cornerRadius: 9).fill(on ? Color.hot : Color.raised))
                .contentShape(Rectangle())
        }
        .buttonStyle(Press()).focusable(false).help(name)
        .accessibilityLabel(name).accessibilityValue(on ? "On" : "Muted")
    }
}

/// The stems stacked, each with its own waveform. Any of them can be clicked to jump.
struct StemTracks: View {
    @ObservedObject var player: Player
    let stems: Stems
    let loop: Loop

    var body: some View {
        let length = Double(loop.frames) / sampleRate, speed = loop.target / loop.original, heard = loop.heard
        VStack(spacing: 4) {
            ScrollView {
                LazyVStack(spacing: 8) {
                    ForEach(loop.mix.indices, id: \.self) { i in
                        HStack(spacing: 12) {
                            controls(i, loop.mix[i]).frame(width: player.sync == nil ? 170 : 220)
                            Waveform(player: player, clock: player.clock, length: length, peaks: stems.peaks[i], lit: heard[i])
                        }.frame(height: 52)
                    }
                }
            }
            .frame(height: min(CGFloat(loop.mix.count), 4.4) * 60 - 8)
            Times(clock: player.clock, length: length, speed: speed)
        }.padding(.horizontal, 12)
    }

    private func controls(_ i: Int, _ mix: Mix) -> some View {
        let name = stems.names[i]
        return VStack(spacing: 4) {
            HStack(spacing: 6) {
                Text(name).font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                    .foregroundColor(loop.heard[i] ? .white : .secondary).help(name)
                Spacer(minLength: 0)
                if player.sync != nil {
                    TempoFix(player: player, field: .stem(i), bpm: player.stemTempo(i)) { player.correctStem(i, $0) }
                        .font(.caption.weight(.medium))
                }
            }.frame(height: 24)
            HStack(spacing: 6) {
                key("M", "Mute", name, mix.on ? nil : .white) { player.mute(i) }
                key("S", "Solo", name, mix.solo ? .hot : nil) { player.solo(i) }
                Slider(value: Binding(get: { mix.level }, set: { player.setLevel(i, $0) }), in: 0...1)
                    .controlSize(.small).tint(.hot).focusable(false)
                    .help("Volume \(Int((mix.level * 100).rounded()))%").accessibilityLabel("\(name) volume")
            }.frame(height: 24)
        }
    }

    private func key(_ letter: String, _ title: String, _ name: String, _ lit: Color?, _ action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(letter).font(.system(size: 12, weight: .bold)).foregroundColor(lit == nil ? .secondary : .black)
                .frame(width: 30, height: 24)
                .background(RoundedRectangle(cornerRadius: 6).fill(lit ?? Color.raised))
                .contentShape(Rectangle())
        }
        .buttonStyle(Press()).focusable(false).help(title)
        .accessibilityLabel("\(title) \(name)").accessibilityValue(lit == nil ? "Off" : "On")
    }
}

/// One button per stem.
struct StemButtons: View {
    @ObservedObject var player: Player
    let stems: Stems
    let on: [Bool]

    var body: some View {
            ScrollView {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 124), spacing: 8)], spacing: 8) {
                    ForEach(on.indices, id: \.self) { i in
                        VStack(spacing: 4) {
                            StemButton(player: player, name: stems.names[i], index: i, on: on[i])
                            if player.sync != nil {
                                TempoFix(player: player, field: .stem(i), bpm: player.stemTempo(i)) { player.correctStem(i, $0) }
                                    .font(.caption.weight(.medium))
                            }
                        }
                    }
                }.padding(.horizontal, 12)
            }
            .frame(height: height)
    }
    /// Two rows show and a third peeks out, so it is clear there is more to scroll to.
    var height: CGFloat {
        let one: CGFloat = player.sync == nil ? 36 : 64
        return on.count > 6 ? one * 2.4 + 16 : on.count > 3 ? one * 2 + 8 : one
    }
}

/// The big tempo. Click it to type one.
struct TempoNumber: View {
    @ObservedObject var player: Player
    let loop: Loop?
    @FocusState private var typing: Bool
    private let face = Font.system(size: 84, weight: .heavy, design: .rounded).monospacedDigit()

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            if player.typedTempo != nil && player.typingInto == .target {
                TextField("", text: player.typedText,
                          prompt: Text(bpmText(loop?.target ?? 0)).foregroundColor(.white.opacity(0.2)))
                    .textFieldStyle(.plain).font(face).foregroundColor(.hot)
                    .multilineTextAlignment(.trailing).frame(width: 230)
                    .focused($typing)
                    .onAppear { DispatchQueue.main.async { typing = true } }
                    .onChange(of: typing) { if !$0 && player.typingInto == .target { player.typedTempo = nil } }
                Text("BPM").font(.system(size: 18, weight: .bold, design: .rounded)).foregroundColor(.secondary)
            } else {
                Button { player.type(.target) } label: {
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Text(loop.map { bpmText($0.target) } ?? "–").font(face)
                            .lineLimit(1).minimumScaleFactor(0.5)
                            .foregroundColor(loop == nil ? Color.white.opacity(0.15) : .white)
                        Text("BPM").font(.system(size: 18, weight: .bold, design: .rounded)).foregroundColor(.secondary)
                        if loop != nil { Image(systemName: "square.and.pencil").font(.system(size: 15)).foregroundColor(.secondary) }
                    }.contentShape(Rectangle())
                }
                .buttonStyle(Press()).focusable(false).disabled(loop == nil).help("Click to type a tempo")
                Button { player.tap(at: NSApp.currentEvent?.timestamp ?? ProcessInfo.processInfo.systemUptime) } label: {
                    HStack(spacing: 6) {
                        Text("Tap").foregroundColor(.white)
                        Text("T").foregroundColor(.secondary)
                    }
                    .font(.system(size: 15, weight: .bold, design: .rounded))
                        .frame(width: 68, height: 40)
                        .background(RoundedRectangle(cornerRadius: 10).fill(Color.raised)).contentShape(Rectangle())
                }
                .buttonStyle(Press()).focusable(false).disabled(loop == nil).help("Tap the beat to set the tempo, or press T")
                .accessibilityLabel("Tap tempo")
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

struct SeekBar: View {
    let player: Player
    let clock: Clock
    let length: Double
    let peaks: [Float]
    let speed: Double
    let height: CGFloat

    var body: some View {
        VStack(spacing: 4) {
            Waveform(player: player, clock: clock, length: length, peaks: peaks).frame(height: height)
            Times(clock: clock, length: length, speed: speed)
        }
    }
}

/// Place and length as you hear them, so they change with the tempo.
struct Times: View {
    @ObservedObject var clock: Clock
    let length: Double
    let speed: Double

    var body: some View {
        HStack {
            Text(clockText(clock.seconds / speed)).monospacedDigit()
            Spacer()
            Text(clockText(length / speed)).monospacedDigit()
        }.font(.system(size: 15, weight: .semibold, design: .rounded)).foregroundColor(.secondary)
    }
}

/// Waveform with the played part lit. Click or drag to jump.
struct Waveform: View {
    let player: Player
    @ObservedObject var clock: Clock
    let length: Double
    let peaks: [Float]
    var lit = true

    var body: some View {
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
                    context.fill(before, with: .color(lit ? .hot : .white.opacity(0.3)))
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
