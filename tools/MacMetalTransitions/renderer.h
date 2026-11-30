#include <CoreVideo/CoreVideo.h>
#include <stdint.h>

typedef struct {
    uint32_t plane, mode, left_prepared, only_second;
    int32_t x, y, width, height;
    float progress, strength;
} TTParameters;

void *tt_renderer_create(void);
void tt_renderer_destroy(void *renderer);
int tt_renderer_draw(void *renderer, CVPixelBufferRef a, CVPixelBufferRef b, CVPixelBufferRef out,
                     TTParameters params);
