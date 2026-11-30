/*
 * Timeline scheduling adapted from FFmpeg vf_xfade.c, Copyright (c) 2020 Paul B Mahol.
 * SPDX-License-Identifier: LGPL-2.1-or-later
 */
#include "filters.h"
#include "video.h"
#include "libavutil/opt.h"
#include "libavutil/hwcontext.h"
#include "renderer.h"

typedef struct {
    const AVClass *class;
    int64_t duration, offset, start_pts, inputs_offset_pts, duration_pts, pts;
    int status[2], mode, x, y, w, h, prepared;
    float strength;
    AVFrame *xf[2];
    void *renderer;
} Transition;

#define OPT (AV_OPT_FLAG_VIDEO_PARAM | AV_OPT_FLAG_FILTERING_PARAM)
#define OFF(field) offsetof(Transition, field)
static const AVOption tttransition_options[] = {
    {"mode", "1=slideleft, 2=fade", OFF(mode), AV_OPT_TYPE_INT, {.i64 = 1}, 1, 2, OPT},
    {"duration", "transition duration", OFF(duration), AV_OPT_TYPE_DURATION, {.i64 = 500000}, 1, 60000000, OPT},
    {"offset", "transition offset", OFF(offset), AV_OPT_TYPE_DURATION, {.i64 = 0}, 0, INT64_MAX, OPT},
    {"x", "crop left", OFF(x), AV_OPT_TYPE_INT, {.i64 = 0}, 0, 8192, OPT},
    {"y", "crop top", OFF(y), AV_OPT_TYPE_INT, {.i64 = 0}, 0, 8192, OPT},
    {"w", "crop width", OFF(w), AV_OPT_TYPE_INT, {.i64 = 1080}, 2, 8192, OPT},
    {"h", "crop height", OFF(h), AV_OPT_TYPE_INT, {.i64 = 1920}, 2, 8192, OPT},
    {"prepared",
     "first input is a previous transition result",
     OFF(prepared),
     AV_OPT_TYPE_BOOL,
     {.i64 = 0},
     0,
     1,
     OPT},
    {"strength", "natural color (final junction only)", OFF(strength), AV_OPT_TYPE_FLOAT, {.dbl = 0}, 0, 1, OPT},
    {NULL}};
AVFILTER_DEFINE_CLASS(tttransition);

static int config_output(AVFilterLink *out) {
    AVFilterLink *a = out->src->inputs[0], *b = out->src->inputs[1];
    FilterLink *al = ff_filter_link(a), *bl = ff_filter_link(b), *ol = ff_filter_link(out);
    Transition *s = out->src->priv;
    if (!al->hw_frames_ctx || !bl->hw_frames_ctx || a->w != b->w || a->h != b->h ||
        av_cmp_q(a->time_base, b->time_base) || !al->frame_rate.num || av_cmp_q(al->frame_rate, bl->frame_rate) ||
        ((s->x | s->y | s->w | s->h) & 1) || s->x + s->w > a->w || s->y + s->h > a->h)
        return AVERROR(EINVAL);
    out->w = a->w;
    out->h = a->h;
    out->time_base = a->time_base;
    out->sample_aspect_ratio = (AVRational){1, 1};
    ol->frame_rate = al->frame_rate;
    // All frames, including the non-overlap parts, are rendered into one compatible pool.
    av_buffer_unref(&ol->hw_frames_ctx);
    ol->hw_frames_ctx = av_buffer_ref(al->hw_frames_ctx);
    if (!ol->hw_frames_ctx)
        return AVERROR(ENOMEM);
    s->start_pts = s->inputs_offset_pts = AV_NOPTS_VALUE;
    s->duration_pts = av_rescale_q(s->duration, AV_TIME_BASE_Q, a->time_base);
    if (s->duration_pts <= 0)
        return AVERROR(EINVAL);
    if (!s->renderer)
        s->renderer = tt_renderer_create();
    return s->renderer ? 0 : AVERROR_EXTERNAL;
}

static int render(AVFilterLink *out, AVFrame *a, AVFrame *b, int64_t pts, float progress, int second) {
    Transition *s = out->src->priv;
    AVFrame *dst = ff_get_video_buffer(out, out->w, out->h);
    if (!dst)
        return AVERROR(ENOMEM);
    int ret = av_frame_copy_props(dst, a);
    TTParameters params = {0, b ? s->mode : 0, s->prepared, second, s->x, s->y, s->w, s->h, progress, s->strength};
    if (ret >= 0 &&
        !tt_renderer_draw(s->renderer, (CVPixelBufferRef)a->data[3], b ? (CVPixelBufferRef)b->data[3] : NULL,
                          (CVPixelBufferRef)dst->data[3], params))
        ret = AVERROR_EXTERNAL;
    if (ret < 0) {
        av_frame_free(&dst);
        return ret;
    }
    dst->pts = pts;
    return ff_filter_frame(out, dst);
}

static int single(AVFilterLink *out, AVFrame **frame, int second) {
    int ret = render(out, *frame, NULL, (*frame)->pts, 0, second);
    av_frame_free(frame);
    return ret;
}
static int forward_frame(Transition *s, AVFilterLink *inlink, AVFilterLink *outlink) {
    int64_t status_pts;
    int ret = 0, status;
    AVFrame *frame = NULL;

    ret = ff_inlink_consume_frame(inlink, &frame);
    if (ret < 0)
        return ret;

    if (ret > 0) {
        // If we do not have an offset yet, it's because we
        // never got a first input. Just offset to 0
        if (s->inputs_offset_pts == AV_NOPTS_VALUE)
            s->inputs_offset_pts = -frame->pts;

        // We got a frame, nothing to do other than adjusting the timestamp
        frame->pts += s->inputs_offset_pts;
        return single(outlink, &frame, 1);
    }

    // Forward status with our timestamp
    if (ff_inlink_acknowledge_status(inlink, &status, &status_pts)) {
        if (s->inputs_offset_pts == AV_NOPTS_VALUE)
            s->inputs_offset_pts = -status_pts;

        ff_outlink_set_status(outlink, status, status_pts + s->inputs_offset_pts);
        return 0;
    }

    // No frame available, request one if needed
    if (ff_outlink_frame_wanted(outlink))
        ff_inlink_request_frame(inlink);

    return 0;
}

static int xfade_activate(AVFilterContext *avctx) {
    Transition *s = avctx->priv;
    AVFilterLink *in_a = avctx->inputs[0];
    AVFilterLink *in_b = avctx->inputs[1];
    AVFilterLink *outlink = avctx->outputs[0];
    int64_t status_pts;

    FF_FILTER_FORWARD_STATUS_BACK_ALL(outlink, avctx);

    // Check if we already transitioned or first input ended prematurely,
    // in which case just forward the frames from second input with adjusted
    // timestamps until EOF.
    if (s->status[0] && !s->status[1])
        return forward_frame(s, in_b, outlink);

    // We did not finish transitioning yet and the first stream
    // did not end either, so check if there are more frames to consume.
    if (ff_inlink_check_available_frame(in_a)) {
        AVFrame *peeked_frame = ff_inlink_peek_frame(in_a, 0);
        s->pts = peeked_frame->pts;

        if (s->start_pts == AV_NOPTS_VALUE)
            s->start_pts = s->pts + av_rescale_q(s->offset, AV_TIME_BASE_Q, in_a->time_base);

        // Check if we are not yet transitioning, in which case
        // just request and forward the input frame.
        if (s->start_pts > s->pts) {
            int ret;

            ret = ff_inlink_consume_frame(in_a, &s->xf[0]);
            if (ret < 0)
                return ret;
            return single(outlink, &s->xf[0], 0);
        }

        // We are transitioning, so we need a frame from second input
        if (ff_inlink_check_available_frame(in_b)) {
            int ret;
            ret = ff_inlink_consume_frame(avctx->inputs[0], &s->xf[0]);
            if (ret < 0)
                return ret;
            ret = ff_inlink_consume_frame(avctx->inputs[1], &s->xf[1]);
            if (ret < 0) {
                av_frame_free(&s->xf[0]);
                return ret;
            }

            // Calculate PTS offset to first input
            if (s->inputs_offset_pts == AV_NOPTS_VALUE)
                s->inputs_offset_pts = s->pts - s->xf[1]->pts;

            // Check if we finished transitioning, in which case we
            // report back EOF to first input as it is no longer needed.
            if (s->pts - s->start_pts > s->duration_pts) {
                s->status[0] = AVERROR_EOF;
                ff_inlink_set_status(in_a, AVERROR_EOF);
            }
            float p = av_clipf(1.f - (float)(s->pts - s->start_pts) / s->duration_pts, 0.f, 1.f);
            ret = render(outlink, s->xf[0], s->xf[1], s->pts, p, 0);
            av_frame_free(&s->xf[0]);
            av_frame_free(&s->xf[1]);
            return ret;
        }

        // We did not get a frame from second input, check its status.
        if (ff_inlink_acknowledge_status(in_b, &s->status[1], &status_pts)) {
            // We should transition, but second input is EOF so just report EOF output now.
            ff_outlink_set_status(outlink, s->status[1], s->pts);
            return 0;
        }

        // We did not get a frame for second input but no EOF either, so just request more.
        if (ff_outlink_frame_wanted(outlink)) {
            ff_inlink_request_frame(in_b);
            return 0;
        }
    }

    // We did not get a frame from first input, check its status.
    if (ff_inlink_acknowledge_status(in_a, &s->status[0], &status_pts)) {
        // No more frames from first input, do not report EOF though, we will just
        // forward the second input frames in the next activate calls.

        ff_filter_set_ready(avctx, 100);
        return 0;
    }

    // We have no frames yet from first input and no EOF, so request some.
    if (ff_outlink_frame_wanted(outlink)) {
        ff_inlink_request_frame(in_a);
        return 0;
    }

    return FFERROR_NOT_READY;
}

static void uninit(AVFilterContext *ctx) {
    Transition *s = ctx->priv;
    tt_renderer_destroy(s->renderer);
}
static const AVFilterPad inputs[] = {{.name = "a", .type = AVMEDIA_TYPE_VIDEO},
                                     {.name = "b", .type = AVMEDIA_TYPE_VIDEO}};
static const AVFilterPad outputs[] = {{.name = "default", .type = AVMEDIA_TYPE_VIDEO, .config_props = config_output}};
const FFFilter ff_vf_tttransition = {.p.name = "tttransition",
                                     .p.description = "Metal 4 slide and fade for local TikTok encoding",
                                     .p.priv_class = &tttransition_class,
                                     .priv_size = sizeof(Transition),
                                     .activate = xfade_activate,
                                     .uninit = uninit,
                                     FILTER_INPUTS(inputs),
                                     FILTER_OUTPUTS(outputs),
                                     FILTER_SINGLE_PIXFMT(AV_PIX_FMT_VIDEOTOOLBOX),
                                     .flags_internal = FF_FILTER_FLAG_HWFRAME_AWARE};
