#include <metal_stdlib>
using namespace metal;

struct Parameters {
    uint plane, mode, leftPrepared, onlySecond;
    int x, y, width, height;
    float progress, strength;
};

static float cubic(float v) {
    float t = abs(v), a = -0.6f;
    return t < 1 ? ((a+2)*t-(a+3))*t*t+1 : t < 2 ? ((a*t-5*a)*t+8*a)*t-4*a : 0;
}

static float4 spatial(texture2d<float, access::read> src, uint2 g, uint2 target,
                      constant Parameters &p, bool prepared) {
    int divisor = p.plane ? 2 : 1;
    int2 size = int2(p.width,p.height)/divisor, origin = int2(p.x,p.y)/divisor;
    if (prepared) return src.read(g);
    if (all(uint2(size) == target)) return src.read(g + uint2(origin));
    float2 q = (float2(g)+0.5f)*float2(size)/float2(target)-0.5f;
    int2 b = int2(floor(q)); float2 f = q-float2(b); float4 sum = 0;
    for (int j=-1;j<=2;j++) for (int i=-1;i<=2;i++)
        sum += src.read(uint2(origin+clamp(b+int2(i,j),int2(0),size-1))) * cubic(i-f.x)*cubic(j-f.y);
    return clamp(round(sum*255),0.f,255.f)/255.f;
}

kernel void transition(texture2d<float,access::read> a [[texture(0)]],
                       texture2d<float,access::read> b [[texture(1)]],
                       texture2d<float,access::write> out [[texture(2)]],
                       constant Parameters &p [[buffer(0)]], uint2 g [[thread_position_in_grid]]) {
    uint2 size(out.get_width(),out.get_height());
    if (any(g >= size)) return;
    float4 v;
    if (p.mode == 0) v = spatial(a,g,size,p,p.leftPrepared && !p.onlySecond);
    else if (p.mode == 1) {
        int sx = int(g.x)-int(p.progress*size.x);
        uint2 q((sx+int(size.x))%int(size.x),g.y);
        v = sx < 0 ? spatial(a,q,size,p,p.leftPrepared) : spatial(b,q,size,p,false);
    } else {
        v = floor(0.0001f+255.f*mix(spatial(b,g,size,p,false),spatial(a,g,size,p,p.leftPrepared),p.progress))/255.f;
    }
    if (p.strength > 0) {
        float s = p.strength;
        if (!p.plane) v.r = min(255.f,floor(256.f*pow(max(0.f,(1+.03f*s)*(v.r-.5f)+.5f+.005f*s),1.f/(1+.01f*s))))/255.f;
        else {
            int contrast=int((1+.04f*s)*4096);
            v=clamp(floor(round(v*255)*contrast/4096.f)+float(127-contrast/32),0.f,255.f)/255.f;
        }
    }
    out.write(v,g);
}
