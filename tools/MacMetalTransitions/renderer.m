#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#include "renderer.h"

static const unsigned char source[] = {
#include "tt_shader.inc"
};

@interface TTMetalRenderer : NSObject {
  @public
    id<MTL4CommandQueue> queue;
    id<MTL4CommandAllocator> allocator;
    id<MTL4CommandBuffer> commands;
    id<MTLComputePipelineState> pipeline;
    id<MTLResidencySet> residency;
    id<MTL4ArgumentTable> tables[2];
    id<MTLBuffer> uniforms;
    CVMetalTextureCacheRef cache;
}
@end
@implementation TTMetalRenderer
- (void)dealloc {
    if (cache)
        CFRelease(cache);
}
@end

void *tt_renderer_create(void) {
    @autoreleasepool {
        id<MTLDevice> device = MTLCreateSystemDefaultDevice();
        if (![device supportsFamily:MTLGPUFamilyMetal4])
            return NULL;
        TTMetalRenderer *r = [TTMetalRenderer new];
        MTLCompileOptions *options = [MTLCompileOptions new];
        options.languageVersion = MTLLanguageVersion4_0;
        NSString *shader = [[NSString alloc] initWithBytes:source
                                                    length:sizeof(source)
                                                  encoding:NSUTF8StringEncoding];
        NSError *error = nil;
        id<MTLLibrary> library = [device newLibraryWithSource:shader options:options error:&error];
        id<MTLFunction> fn = [library newFunctionWithName:@"transition"];
        if (fn)
            r->pipeline = [device newComputePipelineStateWithFunction:fn error:&error];
        r->queue = [device newMTL4CommandQueue];
        r->allocator = [device newCommandAllocator];
        r->commands = [device newCommandBuffer];
        r->residency = [device newResidencySetWithDescriptor:[MTLResidencySetDescriptor new] error:&error];
        r->uniforms = [device newBufferWithLength:512 options:MTLResourceStorageModeShared];
        MTL4ArgumentTableDescriptor *desc = [MTL4ArgumentTableDescriptor new];
        desc.maxBufferBindCount = 1;
        desc.maxTextureBindCount = 3;
        for (int p = 0; p < 2; p++) {
            r->tables[p] = [device newArgumentTableWithDescriptor:desc error:&error];
            [r->tables[p] setAddress:r->uniforms.gpuAddress + 256 * p atIndex:0];
        }
        if (!r->pipeline || !r->queue || !r->allocator || !r->commands || !r->residency || !r->uniforms ||
            !r->tables[0] || !r->tables[1] ||
            CVMetalTextureCacheCreate(NULL, NULL, device, NULL, &r->cache) != kCVReturnSuccess) {
            NSLog(@"Cannot initialize Metal 4 transition renderer: %@", error);
            return NULL;
        }
        return (__bridge_retained void *)r;
    }
}

void tt_renderer_destroy(void *renderer) {
    if (renderer)
        (void)CFBridgingRelease(renderer);
}

int tt_renderer_draw(void *renderer, CVPixelBufferRef a, CVPixelBufferRef b, CVPixelBufferRef out,
                     TTParameters params) {
    @autoreleasepool {
        TTMetalRenderer *r = (__bridge TTMetalRenderer *)renderer;
        CVPixelBufferRef buffers[] = {a, b ? b : a, out};
        CVMetalTextureRef refs[6] = {0};
        int ok = 0;
        [r->residency removeAllAllocations];
        [r->residency addAllocation:r->uniforms];
        for (int p = 0; p < 2; p++) {
            params.plane = p;
            memcpy((char *)r->uniforms.contents + 256 * p, &params, sizeof(params));
            for (int k = 0; k < 3; k++) {
                CVPixelBufferRef image = buffers[k];
                if (!image ||
                    CVPixelBufferGetPixelFormatType(image) != kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange)
                    goto cleanup;
                NSDictionary *props = @{
                    (__bridge NSString *)
                    kCVMetalTextureUsage : @(k == 2 ? MTLTextureUsageShaderWrite : MTLTextureUsageShaderRead)
                };
                if (CVMetalTextureCacheCreateTextureFromImage(
                        NULL, r->cache, image, (__bridge CFDictionaryRef)props,
                        p ? MTLPixelFormatRG8Unorm : MTLPixelFormatR8Unorm, CVPixelBufferGetWidthOfPlane(image, p),
                        CVPixelBufferGetHeightOfPlane(image, p), p, &refs[p * 3 + k]))
                    goto cleanup;
                id<MTLTexture> tex = CVMetalTextureGetTexture(refs[p * 3 + k]);
                [r->residency addAllocation:tex];
                [r->tables[p] setTexture:tex.gpuResourceID atIndex:k];
            }
        }
        {
            [r->allocator reset];
            [r->commands beginCommandBufferWithAllocator:r->allocator];
            [r->residency commit];
            [r->commands useResidencySet:r->residency];
            id<MTL4ComputeCommandEncoder> enc = [r->commands computeCommandEncoder];
            [enc setComputePipelineState:r->pipeline];
            for (int p = 0; p < 2; p++) {
                [enc setArgumentTable:r->tables[p]];
                [enc dispatchThreads:MTLSizeMake(CVPixelBufferGetWidthOfPlane(out, p),
                                                 CVPixelBufferGetHeightOfPlane(out, p), 1)
                    threadsPerThreadgroup:MTLSizeMake(16, 16, 1)];
            }
            [enc endEncoding];
            [r->commands endCommandBuffer];
            dispatch_semaphore_t done = dispatch_semaphore_create(0);
            __block BOOL success = NO;
            MTL4CommitOptions *opt = [MTL4CommitOptions new];
            [opt addFeedbackHandler:^(id<MTL4CommitFeedback> feedback) {
              success = feedback.error == nil;
              dispatch_semaphore_signal(done);
            }];
            id<MTL4CommandBuffer> __unsafe_unretained cmds[] = {r->commands};
            [r->queue commit:cmds count:1 options:opt];
            // The textures and argument tables must stay alive until the GPU has completed.
            dispatch_semaphore_wait(done, DISPATCH_TIME_FOREVER);
            ok = success;
        }
    cleanup:
        for (int i = 0; i < 6; i++)
            if (refs[i])
                CFRelease(refs[i]);
        return ok;
    }
}
