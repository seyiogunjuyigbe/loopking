#include "core.h"
#include <rubberband/RubberBandStretcher.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <memory>
#include <mutex>
#include <vector>
using RubberBand::RubberBandStretcher;

static const int BLOCK = 256;

/// 16 bit to keep a folder of long stems small in memory.
struct Stem {
    std::vector<int16_t> l, r;     // r stays empty when both sides are the same
    const std::vector<int16_t> &right() const { return r.empty() ? l : r; }
};
struct StemSet {
    std::vector<Stem> stems;       // a stem may end before the loop does; the rest is silence
    long start = 0, frames = 0;    // the common part that is played
    float scale = 1.0f / 32768;    // lower if all stems together would clip
    /// Adds n frames of one stem from loop position p, gain moving from g by dg per frame.
    void add(const Stem &s, float *a, float *b, int n, long p, float g, float dg) const {
        const int16_t *x = s.l.data(), *y = s.right().data();
        long size = (long)s.l.size() - start;
        for (int i = 0; i < n; i++) {
            if (p < size) { a[i] += x[start + p] * scale * g; b[i] += y[start + p] * scale * g; }
            g += dg;
            if (++p >= frames) p = 0;
        }
    }
};

struct LPCore {
    int sr;
    std::mutex lock;
    std::vector<float> l, r;
    std::shared_ptr<StemSet> set;                  // instead of l and r when stems are loaded
    std::atomic<float> stemLevel[LP_MAX_STEMS];
    float stemGain[LP_MAX_STEMS];                  // audio thread only
    std::unique_ptr<RubberBandStretcher> rb;
    std::atomic<double> orig{120}, target{120};
    std::atomic<bool> wantPlay{false};
    double current = 120;      // gliding tempo, audio thread only
    long pos = 0;              // next input frame
    std::atomic<bool> active{false};
    bool stretching = false;
    float gain = 0;            // quick, against clicks
    float fade = 1;            // slow, when a fade is asked for
    std::atomic<double> fadeIn{0}, fadeOut{0};
    std::atomic<bool> straightOn{false};
    std::atomic<bool> holding{false};       // paused: the next play carries on from here
    std::atomic<long> seekTo{-1}, shown{0};
    double heard = 0;          // file position of what is coming out now
    double late = 0;           // frames before a new tempo comes out of the stretcher
    struct Past { double tempo; int n; } past[64];
    int pastAt = 0;
    /// The tempo of what is coming out now, not of what is going in.
    double heardTempo(int n) {
        pastAt = (pastAt + 1) % 64; past[pastAt] = {current, n};
        double back = late;
        for (int i = 0; i < 64; i++) {
            const Past &q = past[(pastAt + 64 - i) % 64];
            if ((back -= q.n) < 0) return q.tempo;
        }
        return past[(pastAt + 1) % 64].tempo;
    }
    long discard = 0;
    float inL[BLOCK], inR[BLOCK], outL[BLOCK], outR[BLOCK];
    float fadeL[BLOCK], fadeR[BLOCK];
    int fadeLeft = 0;          // raw audio still to crossfade out

    std::atomic<int> click{1 << 8};                // clicks per beat << 8 | clicks per bar
    double clickStep = 0;      // file frames from one click to the next
    long lastClick = -1;
    int clickAge = 0;          // frames since it started
    float clickPitch = 0, clickLoud = 0;

    /// Adds the metronome. "from" is the file position of the first frame, moving on by rate.
    void addClick(float *a, float *b, int n, double from, double rate, bool want) {
        int set = click, perBeat = set >> 8, perBar = set & 255;
        double len = (double)length(), step = 60.0 * sr / orig / perBeat;
        // A loop holds whole clicks. Fit them exactly, or a tempo rounded to 0.1 would drift over a long file.
        double clicks = len / step, whole = std::round(clicks);
        bool fits = whole >= 1 && std::fabs(clicks - whole) < 0.25;
        if (fits) step = len / whole;
        long count = fits ? (long)whole : (long)std::ceil(clicks);
        double p = from;
        if (step != clickStep) {                   // new grid: wait for its next click
            clickStep = step;
            if (lastClick >= 0) lastClick = std::min(count - 1, (long)(p / step));
        }
        for (int i = 0; i < n; i++) {
            long k = std::min(count - 1, (long)(p / step));
            if (k != lastClick) {
                lastClick = k;
                if (perBar > 0 && want) {
                    long place = k % perBar;
                    clickAge = 0;
                    clickPitch = place == 0 ? 1760.0f : 1175.0f;
                    bool light = place % perBeat || (place == perBar - 1 && perBar % perBeat);   // 7/8 counts 2 + 2 + 3
                    clickLoud = place == 0 ? 0.5f : light ? 0.16f : 0.32f;
                }
            }
            if (clickLoud > 0) {
                float t = (float)clickAge++ / sr;
                float x = clickLoud * (want ? 1 : gain) * std::min(1.0f, t * 2000) * std::exp(-t * 90) * std::sin(2 * (float)M_PI * clickPitch * t);
                a[i] = std::max(-1.0f, std::min(1.0f, a[i] + x));
                b[i] = std::max(-1.0f, std::min(1.0f, b[i] + x));
                if (t > 0.08f) clickLoud = 0;
            }
            p += rate;
            if (p >= len) p -= len;
        }
    }

    long length() const { return set ? set->frames : (long)l.size(); }
    void readLoop(float *a, float *b, int n, long &p, bool peek = false) {
        long len = length();
        if (set) {
            // Stems are mixed before stretching, so one stretcher serves any number of them.
            std::memset(a, 0, sizeof(float) * n); std::memset(b, 0, sizeof(float) * n);
            float most = n / (0.015f * sr);        // from full to silent takes 15 ms
            for (size_t k = 0; k < set->stems.size(); k++) {
                float from = stemGain[k], goal = stemLevel[k];
                float to = peek ? from : from + std::max(-most, std::min(most, goal - from));
                if (from > 0 || to > 0) set->add(set->stems[k], a, b, n, p, from, (to - from) / n);
                stemGain[k] = to;
            }
            p = (p + n) % len;
            return;
        }
        for (int i = 0; i < n; i++) {
            a[i] = l[p]; b[i] = r[p];
            if (++p >= len) p = 0;
        }
    }
    void feed(int n, bool silence) {
        if (silence) { std::memset(inL, 0, sizeof(float) * n); std::memset(inR, 0, sizeof(float) * n); }
        else readLoop(inL, inR, n, pos);
        const float *in[2] = {inL, inR};
        rb->process(in, n, false);
    }
    void startStretching() {
        rb->reset();
        rb->setTimeRatio(orig / current);
        long pad = (long)rb->getPreferredStartPad();
        while (pad > 0) { int n = (int)std::min<long>(pad, BLOCK); feed(n, true); pad -= n; }
        discard = (long)rb->getStartDelay();
        late = discard + 2 * BLOCK;         // measured: within 3 ms while gliding
        for (Past &q : past) q = {current, BLOCK};
        stretching = true;
    }
    void stretched(float *a, float *b, int n) {
        int done = 0, guard = 0;
        while (done < n && guard++ < 4096) {
            int avail = rb->available();
            if (avail <= 0) {
                int need = (int)rb->getSamplesRequired();
                feed(std::max(1, std::min(need ? need : BLOCK, BLOCK)), false);
                continue;
            }
            float *out[2] = {outL, outR};
            if (discard > 0) {
                int k = (int)std::min<long>({discard, (long)avail, (long)BLOCK});
                discard -= (long)rb->retrieve(out, k);
                continue;
            }
            int k = std::min({avail, n - done, BLOCK});
            int got = (int)rb->retrieve(out, k);
            std::memcpy(a + done, outL, sizeof(float) * got);
            std::memcpy(b + done, outR, sizeof(float) * got);
            done += got;
        }
        for (; done < n; done++) a[done] = b[done] = 0;
    }
    /// After a jump: click at once only if it landed on a beat.
    void cue() {
        clickLoud = 0; clickStep = 0;
        lastClick = pos == 0 ? -1 : 0;
    }
    void block(float *a, float *b, int n) {
        bool want = wantPlay, hold = holding;
        if (!active) {
            if (!want || length() == 0) { std::memset(a, 0, 4 * n); std::memset(b, 0, 4 * n); return; }
            long at = seekTo.exchange(-1);
            pos = (at >= 0) ? at % length() : 0;
            for (int k = 0; k < LP_MAX_STEMS; k++) stemGain[k] = stemLevel[k];
            heard = pos; shown = pos; cue();
            active = true; gain = 0; fade = fadeIn > 0 && !straightOn ? 0 : 1; straightOn = false; fadeLeft = 0; stretching = false;
            current = target;
            if (std::fabs(current - orig) > 1e-6) startStretching();
        }
        long at = seekTo.exchange(-1);
        if (at >= 0) {
            pos = at % length(); heard = pos; cue(); gain = 0; fadeLeft = 0;
            if (stretching) startStretching();
        }
        // glide at 8 BPM per second
        double step = 8.0 * n / sr, diff = target - current;
        current += std::max(-step, std::min(step, diff));

        if (!stretching && std::fabs(current - orig) > 1e-6) {
            // leave the untouched path: keep a short raw tail to crossfade from
            long p = pos;
            readLoop(fadeL, fadeR, BLOCK, p, true);
            startStretching();
            fadeLeft = BLOCK;
        }
        if (stretching) {
            rb->setTimeRatio(orig / current);
            stretched(a, b, n);
            for (int i = 0; i < n && fadeLeft > 0; i++, fadeLeft--) {
                float t = (float)fadeLeft / BLOCK; int j = BLOCK - fadeLeft;
                a[i] = a[i] * (1 - t) + fadeL[j] * t;
                b[i] = b[i] * (1 - t) + fadeR[j] * t;
            }
        } else {
            readLoop(a, b, n, pos);
        }
        double from = heard, rate = stretching ? heardTempo(n) / orig : 1.0;
        heard = std::fmod(heard + n * rate, (double)length());
        shown = (long)heard;
        float ramp = 1.0f / (0.008f * sr);
        double in = fadeIn, out = fadeOut;
        float up = in > 0 ? (float)(1 / (in * sr)) : ramp, down = out > 0 && !hold ? (float)(1 / (out * sr)) : 0;
        for (int i = 0; i < n; i++) {
            fade = want ? std::min(1.0f, fade + up) : std::max(0.0f, fade - down);
            gain = want || down > 0 ? std::min(1.0f, gain + ramp) : std::max(0.0f, gain - ramp);
            a[i] *= gain * fade * fade; b[i] *= gain * fade * fade;
        }
        addClick(a, b, n, from, rate, want);
        if (!want && (gain <= 0 || fade <= 0)) {
            active = false;
            long none = -1, here = (long)heard;
            if (!hold) shown = 0;
            else if (seekTo.compare_exchange_strong(none, here)) shown = here;
        }
    }
};

LPCore *lp_create(int sampleRate) {
    LPCore *c = new LPCore();
    c->sr = sampleRate;
    for (int k = 0; k < LP_MAX_STEMS; k++) { c->stemLevel[k] = 1; c->stemGain[k] = 1; }
    c->rb.reset(new RubberBandStretcher(sampleRate, 2,
        RubberBandStretcher::OptionProcessRealTime |
        RubberBandStretcher::OptionEngineFiner |
        RubberBandStretcher::OptionChannelsTogether));
    c->rb->setMaxProcessSize(BLOCK);
    return c;
}
void lp_destroy(LPCore *c) { delete c; }

struct LPStems {
    int sr;
    std::shared_ptr<StemSet> set = std::make_shared<StemSet>();
    std::vector<double> own;
    double bpm = 0;
    bool uneven = false;
    std::vector<float> mixL, mixR;      // only while finishing
};

/// Takes the new audio in; the old audio is freed by the caller, outside the lock.
static void swapIn(LPCore *c, std::vector<float> &l, std::vector<float> &r, std::shared_ptr<StemSet> set) {
    std::lock_guard<std::mutex> hold(c->lock);
    c->l.swap(l); c->r.swap(r); c->set.swap(set);
    for (int k = 0; k < LP_MAX_STEMS; k++) { c->stemLevel[k] = 1; c->stemGain[k] = 1; }
    c->wantPlay = false; c->holding = false; c->active = false; c->pos = 0;
    c->seekTo = -1; c->shown = 0;
}

void lp_load(LPCore *c, const float *left, const float *right, long frames) {
    std::vector<float> l(left, left + frames), r(right, right + frames);
    // 1 ms fades so the loop seam cannot click
    long f = std::min<long>(c->sr / 1000, frames / 2);
    for (long i = 0; i < f; i++) {
        float g = (float)i / f;
        l[i] *= g; r[i] *= g; l[frames - 1 - i] *= g; r[frames - 1 - i] *= g;
    }
    swapIn(c, l, r, nullptr);
}
void lp_load_stems(LPCore *c, LPStems *s) {
    std::vector<float> l, r;
    swapIn(c, l, r, s->set);
}
void lp_set_stem(LPCore *c, int stem, float level) {
    if (stem >= 0 && stem < LP_MAX_STEMS) c->stemLevel[stem] = std::max(0.0f, std::min(1.0f, level));
}
void lp_set_click(LPCore *c, int perBeat, int perBar) {
    c->click = std::max(1, std::min(8, perBeat)) << 8 | std::max(0, std::min(64, perBar));
}
void lp_set_tempo(LPCore *c, double o, double t) {
    if (o > 0 && t > 0) { c->orig = o; c->target = t; }
}
void lp_play(LPCore *c) { c->holding = false; c->straightOn = false; c->wantPlay = true; }
void lp_resume(LPCore *c) { c->holding = false; c->straightOn = true; c->wantPlay = true; }
int lp_is_sounding(LPCore *c) { return c->wantPlay || c->active ? 1 : 0; }
void lp_stop(LPCore *c) { c->holding = false; c->wantPlay = false; }
void lp_pause(LPCore *c) { c->holding = true; c->wantPlay = false; }
int lp_is_playing(LPCore *c) { return c->wantPlay ? 1 : 0; }
void lp_set_fades(LPCore *c, double in, double out) { c->fadeIn = in; c->fadeOut = out; }

void lp_seek(LPCore *c, long frame) {
    if (frame < 0) frame = 0;
    c->seekTo = frame; c->shown = frame;
}
long lp_position(LPCore *c) { return c->shown; }

void lp_render(LPCore *c, float *a, float *b, int frames) {
    std::unique_lock<std::mutex> hold(c->lock, std::try_to_lock);
    if (!hold.owns_lock()) { std::memset(a, 0, 4 * frames); std::memset(b, 0, 4 * frames); return; }
    for (int done = 0; done < frames; done += BLOCK)
        c->block(a + done, b + done, std::min(BLOCK, frames - done));
}

double lp_detect_bpm(const float *l, const float *r, long frames, int sr) {
    const int hop = 256;
    long n = frames / hop;
    if (n < 4 * sr / hop) return 0;
    // onset strength: rises in log energy of low, mid and high bands
    std::vector<double> env(n, 0.0);
    double lo = 0, mid = 0, prev[3] = {0, 0, 0};
    double a1 = 1 - std::exp(-2 * M_PI * 200 / sr), a2 = 1 - std::exp(-2 * M_PI * 2500 / sr);
    for (long i = 0; i < n; i++) {
        double e[3] = {0, 0, 0};
        for (int k = 0; k < hop; k++) {
            double x = 0.5 * (l[i * hop + k] + r[i * hop + k]);
            lo += a1 * (x - lo); mid += a2 * (x - mid);
            double m = mid - lo, h = x - mid;
            e[0] += lo * lo; e[1] += m * m; e[2] += h * h;
        }
        for (int b = 0; b < 3; b++) {
            double v = std::log1p(1000 * std::sqrt(e[b] / hop));
            if (i) env[i] += std::max(0.0, v - prev[b]);
            prev[b] = v;
        }
    }
    double mean = 0; for (double v : env) mean += v; mean /= n;
    if (mean <= 0) return 0;
    for (double &v : env) v -= mean;

    double fps = (double)sr / hop;
    long maxLag = std::min<long>(n - 1, (long)(fps * 60 / 60 * 4) + 4);
    std::vector<double> ac(maxLag + 1, 0.0);
    for (long lag = 0; lag <= maxLag; lag++) {   // circular: the file is a loop
        double s = 0;
        for (long i = 0; i < n - lag; i++) s += env[i] * env[i + lag];
        for (long i = n - lag; i < n; i++) s += env[i] * env[i + lag - n];
        ac[lag] = s / n;
    }
    auto at = [&](double x) {
        long i = (long)x; if (i + 1 > maxLag) return 0.0;
        return ac[i] + (ac[i + 1] - ac[i]) * (x - i);
    };
    // A loop normally holds whole bars, so only tempos that fit the file are candidates.
    double secs = (double)frames / sr, best = 0, bestScore = -1e300;
    auto score = [&](double bpm) {
        double lag = fps * 60 / bpm;
        double s = at(lag) + 0.5 * at(2 * lag) + 0.25 * at(4 * lag);
        double oct = std::log2(bpm / 105.0);
        return s * std::exp(-0.5 * oct * oct / (0.6 * 0.6));
    };
    for (int beats = 4; beats * 60 / secs <= 180; beats += 4) {
        double bpm = beats * 60 / secs;
        if (bpm < 60) continue;
        double s = score(bpm);
        if (s > bestScore) { bestScore = s; best = bpm; }
    }
    // odd-length file: search freely
    double freeBest = 0, freeScore = -1e300;
    for (double bpm = 60; bpm <= 180; bpm += 0.1) {
        double s = score(bpm);
        if (s > freeScore) { freeScore = s; freeBest = bpm; }
    }
    if (best == 0 || bestScore < 0.5 * freeScore) { best = freeBest; bestScore = freeScore; }
    return bestScore > 0 ? best : 0;
}

// MARK: stems

static int16_t to16(float x) { return (int16_t)std::lrint(std::max(-1.0f, std::min(1.0f, x)) * 32767); }

LPStems *lp_stems_create(int sampleRate) { LPStems *s = new LPStems(); s->sr = sampleRate; return s; }
void lp_stems_destroy(LPStems *s) { delete s; }

int lp_stems_add(LPStems *s, const float *l, const float *r, long frames) {
    if (s->set->stems.size() >= LP_MAX_STEMS || frames <= 0) return 0;
    Stem stem;
    stem.l.resize(frames);
    for (long i = 0; i < frames; i++) stem.l[i] = to16(l[i]);
    if (std::memcmp(l, r, sizeof(float) * frames) != 0) {
        stem.r.resize(frames);
        for (long i = 0; i < frames; i++) stem.r[i] = to16(r[i]);
    }
    s->set->stems.push_back(std::move(stem));
    return 1;
}

/// Encoder padding only: near-silence in every given stem, at most 100 ms per end.
static void trimmed(const Stem *stems, size_t count, int sr, bool trim, long &start, long &end) {
    long n = 0;
    for (size_t k = 0; k < count; k++) n = std::max(n, (long)stems[k].l.size());
    auto quiet = [&](long i) {
        for (size_t k = 0; k < count; k++) {
            const Stem &s = stems[k];
            if (i < (long)s.l.size() && (std::abs(s.l[i]) >= 33 || std::abs(s.right()[i]) >= 33)) return false;
        }
        return true;
    };
    long limit = sr / 10;
    start = 0; end = n;
    if (!trim) return;
    while (start < std::min(limit, n) && quiet(start)) start++;
    while (n - end < limit && end > start && quiet(end - 1)) end--;
}

static double detect(const Stem *stems, size_t count, int sr, bool trim) {
    long start, end;
    trimmed(stems, count, sr, trim, start, end);
    std::vector<float> l(end - start, 0.0f), r(end - start, 0.0f);
    for (size_t k = 0; k < count; k++) {
        const Stem &s = stems[k];
        for (long i = start; i < std::min(end, (long)s.l.size()); i++) {
            l[i - start] += s.l[i] / 32768.0f; r[i - start] += s.right()[i] / 32768.0f;
        }
    }
    return lp_detect_bpm(l.data(), r.data(), end - start, sr);
}

/// One pass over the whole file. Output is exactly ratio times as long and starts in the same place.
template <class P> static void stretch(Stem &s, double ratio, int sr, P progress) {
    const int chunk = 4096;
    int channels = s.r.empty() ? 1 : 2;
    long n = (long)s.l.size(), want = std::lround(n * ratio);
    RubberBandStretcher rb(sr, channels, RubberBandStretcher::OptionProcessOffline |
        RubberBandStretcher::OptionEngineFiner | RubberBandStretcher::OptionChannelsTogether, ratio);
    rb.setExpectedInputDuration(n);
    rb.setMaxProcessSize(chunk);
    std::vector<float> a(chunk), b(chunk);
    float *io[2] = {a.data(), b.data()};
    auto fill = [&](long at) {
        int k = (int)std::min<long>(chunk, n - at);
        for (int i = 0; i < k; i++) {
            a[i] = s.l[at + i] / 32768.0f;
            if (channels > 1) b[i] = s.r[at + i] / 32768.0f;
        }
        return k;
    };
    for (long at = 0; at < n; at += chunk) {
        int k = fill(at);
        rb.study(io, k, at + k >= n);
        progress(0.2 * at / n);
    }
    Stem out;
    out.l.reserve(want + chunk); if (channels > 1) out.r.reserve(want + chunk);
    for (long at = 0; at < n; at += chunk) {
        int k = fill(at);
        rb.process(io, k, at + k >= n);
        int avail;
        while ((avail = rb.available()) > 0) {
            int got = (int)rb.retrieve(io, std::min(avail, chunk));
            for (int i = 0; i < got; i++) {
                out.l.push_back(to16(a[i]));
                if (channels > 1) out.r.push_back(to16(b[i]));
            }
        }
        progress(0.2 + 0.8 * at / n);
    }
    out.l.resize(want); if (channels > 1) out.r.resize(want);
    s = std::move(out);
}

int lp_stems_finish(LPStems *s, int trim, double sync, const double *own, void (*progress)(void *, double), void *context) {
    StemSet &set = *s->set;
    size_t count = set.stems.size();
    if (count == 0) return 0;
    auto lengths = [&](long &least, long &most) {
        least = most = (long)set.stems[0].l.size();
        for (const Stem &k : set.stems) { least = std::min(least, (long)k.l.size()); most = std::max(most, (long)k.l.size()); }
    };
    long least, most;
    s->own.assign(count, 0);
    if (sync > 0) {
        // Equal lengths mean one song in parts: a tempo read from all of it is surer than from a vocal alone.
        lengths(least, most);
        double all = most - least < s->sr / 20 ? detect(set.stems.data(), count, s->sr, trim) : 0;
        for (size_t k = 0; k < count; k++) {
            double bpm = own && own[k] > 0 ? own[k] : all > 0 ? all : detect(&set.stems[k], 1, s->sr, trim);
            if (bpm <= 0) bpm = sync;      // cannot tell: leave this one alone
            s->own[k] = bpm;
            if (std::fabs(bpm - sync) > 1e-6)
                stretch(set.stems[k], bpm / sync, s->sr, [&](double f) { if (progress) progress(context, (k + f) / count); });
        }
    }
    lengths(least, most);
    s->uneven = most - least > s->sr / 4;
    long end;
    trimmed(set.stems.data(), count, s->sr, trim, set.start, end);
    set.frames = end - set.start;
    if (set.frames < s->sr) return 0;

    // 1 ms fades so neither the loop seam nor a stem ending early can click
    long f = s->sr / 1000;
    for (Stem &k : set.stems) {
        long stop = std::min(end, (long)k.l.size());
        for (long i = 0; i < f; i++)
            for (auto *side : {&k.l, &k.r}) {
                if (side->empty()) continue;
                if (set.start + i < stop) (*side)[set.start + i] = (int16_t)((*side)[set.start + i] * i / f);
                if (stop - 1 - i >= set.start) (*side)[stop - 1 - i] = (int16_t)((*side)[stop - 1 - i] * i / f);
            }
    }
    s->mixL.assign(set.frames, 0); s->mixR.assign(set.frames, 0);
    for (const Stem &k : set.stems)
        for (long at = 0; at < set.frames; at += 1 << 20)
            set.add(k, &s->mixL[at], &s->mixR[at], (int)std::min<long>(1 << 20, set.frames - at), at, 1, 0);
    float peak = 0;
    for (long i = 0; i < set.frames; i++) peak = std::max({peak, std::fabs(s->mixL[i]), std::fabs(s->mixR[i])});
    if (peak > 1) set.scale /= peak;
    s->bpm = sync > 0 ? sync : lp_detect_bpm(s->mixL.data(), s->mixR.data(), set.frames, s->sr);
    if (s->bpm <= 0) s->bpm = 100;
    return 1;
}
long lp_stems_frames(LPStems *s) { return s->set->frames; }
double lp_stems_bpm(LPStems *s) { return s->bpm; }
double lp_stems_own_bpm(LPStems *s, int k) { return k >= 0 && k < (int)s->own.size() ? s->own[k] : 0; }
int lp_stems_uneven(LPStems *s) { return s->uneven ? 1 : 0; }

/// Loudest sample in each slice, 0...1. Frees the mix, so call it once, after finishing.
void lp_stems_peaks(LPStems *s, float *out, int count) {
    std::fill(out, out + count, 0.0f);
    long n = (long)s->mixL.size();
    float loudest = 0.001f;
    for (long i = 0; i < n; i++) {
        float &p = out[(long long)i * count / n];
        p = std::max({p, std::fabs(s->mixL[i]), std::fabs(s->mixR[i])});
        loudest = std::max(loudest, p);
    }
    for (int i = 0; i < count; i++) out[i] /= loudest;
    std::vector<float>().swap(s->mixL); std::vector<float>().swap(s->mixR);
}

void lp_stems_stem_peaks(LPStems *s, int stem, float *out, int count) {
    std::fill(out, out + count, 0.0f);
    if (stem < 0 || stem >= (int)s->set->stems.size()) return;
    const Stem &k = s->set->stems[stem];
    long start = s->set->start, frames = s->set->frames, n = std::min(frames, (long)k.l.size() - start);
    for (long i = 0; i < n; i++) {
        float &p = out[(long long)i * count / frames];
        p = std::max({p, std::abs(k.l[start + i]) / 32768.0f, std::abs(k.right()[start + i]) / 32768.0f});
    }
}
