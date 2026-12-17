#pragma once
#ifdef __cplusplus
extern "C" {
#endif
typedef struct LPCore LPCore;
LPCore *lp_create(int sampleRate);
void lp_destroy(LPCore *);
/* Copies the audio in and stops playback. */
void lp_load(LPCore *, const float *left, const float *right, long frames);
void lp_set_tempo(LPCore *, double originalBpm, double targetBpm);
void lp_play(LPCore *);
void lp_stop(LPCore *);
/* Cuts at once, whatever the fade, and keeps its place. Carry on with lp_resume. */
void lp_pause(LPCore *);
int lp_is_playing(LPCore *);
/* Play without fading in. */
void lp_resume(LPCore *);
/* Still playing or fading out. */
int lp_is_sounding(LPCore *);
/* Seconds to fade on play and on stop, 0 = straight in or out. */
void lp_set_fades(LPCore *, double in, double out);
/* Position in the file, in frames. */
void lp_seek(LPCore *, long frame);
long lp_position(LPCore *);
/* Audio thread. */
void lp_render(LPCore *, float *left, float *right, int frames);
/* Stems: files that start together and play as one loop. Add each file, then finish once. */
#define LP_MAX_STEMS 32
typedef struct LPStems LPStems;
LPStems *lp_stems_create(int sampleRate);
/* Safe while the stems are playing: the player keeps the audio until the next load. */
void lp_stems_destroy(LPStems *);
int lp_stems_add(LPStems *, const float *left, const float *right, long frames);
/* syncBpm 0 leaves the audio as it is. Otherwise every stem is stretched from its own tempo to syncBpm;
   own holds one tempo per stem, 0 = detect. trim cuts encoder padding, by the same amount for every stem.
   Returns 0 if the result is shorter than a second. */
int lp_stems_finish(LPStems *, int trim, double syncBpm, const double *own,
                    void (*progress)(void *, double), void *context);
long lp_stems_frames(LPStems *);
/* Tempo of the whole, or of one stem before it was stretched (known only after a sync). */
double lp_stems_bpm(LPStems *);
double lp_stems_own_bpm(LPStems *, int stem);
int lp_stems_uneven(LPStems *);   /* lengths differ by more than a quarter second */
void lp_stems_peaks(LPStems *, float *out, int count);
/* Loudest sample of one stem in each slice of the loop, not scaled. */
void lp_stems_stem_peaks(LPStems *, int stem, float *out, int count);
/* A metronome over the loop, which is taken to start on beat 1. perBar 0 = off.
   perBeat is clicks to one beat of the tempo: 1 in 4/4, 2 in 7/8, 3 in 6/8. */
void lp_set_click(LPCore *, int perBeat, int perBar);
/* Like lp_load, with every stem at full level. */
void lp_load_stems(LPCore *, LPStems *);
/* 0 = silent, 1 = as recorded. Moves without a click. */
void lp_set_stem(LPCore *, int stem, float level);
/* Estimate from the audio alone. Returns 0 if it cannot tell. */
double lp_detect_bpm(const float *left, const float *right, long frames, int sampleRate);
#ifdef __cplusplus
}
#endif
