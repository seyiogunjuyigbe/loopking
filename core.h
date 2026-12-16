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
int lp_is_playing(LPCore *);
/* Position in the file, in frames. */
void lp_seek(LPCore *, long frame);
long lp_position(LPCore *);
/* Audio thread. */
void lp_render(LPCore *, float *left, float *right, int frames);
/* Estimate from the audio alone. Returns 0 if it cannot tell. */
double lp_detect_bpm(const float *left, const float *right, long frames, int sampleRate);
#ifdef __cplusplus
}
#endif
