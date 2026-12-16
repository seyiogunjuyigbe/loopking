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

struct LPCore {
    int sr;
    std::mutex lock;
    std::vector<float> l, r;
    std::unique_ptr<RubberBandStretcher> rb;
    std::atomic<double> orig{120}, target{120};
    std::atomic<bool> wantPlay{false};
    double current = 120;      // gliding tempo, audio thread only
    long pos = 0;              // next input frame
    bool active = false, stretching = false;
    float gain = 0;
    std::atomic<long> seekTo{-1}, shown{0};
    double heard = 0;          // file position of what is coming out now
    long discard = 0;
    float inL[BLOCK], inR[BLOCK], outL[BLOCK], outR[BLOCK];
    float fadeL[BLOCK], fadeR[BLOCK];
    int fadeLeft = 0;          // raw audio still to crossfade out

    void readLoop(float *a, float *b, int n, long &p) {
        long len = (long)l.size();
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
    void block(float *a, float *b, int n) {
        bool want = wantPlay;
        if (!active) {
            if (!want || l.empty()) { std::memset(a, 0, 4 * n); std::memset(b, 0, 4 * n); return; }
            long at = seekTo.exchange(-1);
            pos = (at >= 0) ? at % (long)l.size() : 0;
            heard = pos; shown = pos;
            active = true; gain = 0; fadeLeft = 0; stretching = false;
            current = target;
            if (std::fabs(current - orig) > 1e-6) startStretching();
        }
        long at = seekTo.exchange(-1);
        if (at >= 0) {
            pos = at % (long)l.size(); heard = pos; gain = 0; fadeLeft = 0;
            if (stretching) startStretching();
        }
        // glide at 8 BPM per second
        double step = 8.0 * n / sr, diff = target - current;
        current += std::max(-step, std::min(step, diff));

        if (!stretching && std::fabs(current - orig) > 1e-6) {
            // leave the untouched path: keep a short raw tail to crossfade from
            long p = pos;
            readLoop(fadeL, fadeR, BLOCK, p);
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
        heard = std::fmod(heard + n * (stretching ? current / orig : 1.0), (double)l.size());
        shown = (long)heard;
        float ramp = 1.0f / (0.008f * sr);
        for (int i = 0; i < n; i++) {
            gain = want ? std::min(1.0f, gain + ramp) : std::max(0.0f, gain - ramp);
            a[i] *= gain; b[i] *= gain;
        }
        if (!want && gain <= 0) { active = false; shown = 0; }
    }
};

LPCore *lp_create(int sampleRate) {
    LPCore *c = new LPCore();
    c->sr = sampleRate;
    c->rb.reset(new RubberBandStretcher(sampleRate, 2,
        RubberBandStretcher::OptionProcessRealTime |
        RubberBandStretcher::OptionEngineFiner |
        RubberBandStretcher::OptionChannelsTogether));
    c->rb->setMaxProcessSize(BLOCK);
    return c;
}
void lp_destroy(LPCore *c) { delete c; }

void lp_load(LPCore *c, const float *left, const float *right, long frames) {
    std::vector<float> l(left, left + frames), r(right, right + frames);
    // 1 ms fades so the loop seam cannot click
    long f = std::min<long>(c->sr / 1000, frames / 2);
    for (long i = 0; i < f; i++) {
        float g = (float)i / f;
        l[i] *= g; r[i] *= g; l[frames - 1 - i] *= g; r[frames - 1 - i] *= g;
    }
    std::lock_guard<std::mutex> hold(c->lock);
    c->l.swap(l); c->r.swap(r);
    c->wantPlay = false; c->active = false; c->pos = 0;
    c->seekTo = -1; c->shown = 0;
}
void lp_set_tempo(LPCore *c, double o, double t) {
    if (o > 0 && t > 0) { c->orig = o; c->target = t; }
}
void lp_play(LPCore *c) { c->wantPlay = true; }
void lp_stop(LPCore *c) { c->wantPlay = false; }
int lp_is_playing(LPCore *c) { return c->wantPlay ? 1 : 0; }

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
