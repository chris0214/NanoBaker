// Copyright 2026 克里斯提亚娜
// A zero header marks a non-metallic submesh. UV0 is already transformed for
// alpha-tested geometry. The additional UV transform is for opaque meshes.
float4 Texel(uint base, int side, int2 at) {
    uint2 p=uint2(at)&uint(side-1);
    uint bits=Push.materials[base+5+p.y*side+p.x];
    return float4(bits&255u,(bits>>8)&255u,(bits>>16)&255u,bits>>24)/255.0;
}
float4 PlaneAt(uint base,uint start,int side,float2 uv) {
    if(side<=1)return Texel(start,1,int2(0,0));
    float2 st=asfloat(uint2(Push.materials[base+1],Push.materials[base+2]));
    float2 offset=asfloat(uint2(Push.materials[base+3],Push.materials[base+4]));
    float2 coord=frac(uv*st+offset)*side-.5;
    int2 q=int2(floor(coord));
    float2 f=frac(coord);
    return lerp(lerp(Texel(start,side,q),Texel(start,side,q+int2(1,0)),f.x),
                lerp(Texel(start,side,q+int2(0,1)),Texel(start,side,q+1),f.x),f.y);
}

float4 MaterialAt(uint base,float2 uv) {
    return PlaneAt(base,base,int(Push.materials[base]&65535u),uv);
}

bool ReadGloss(uint base, uint tri, float2 bary, Surface hit, float3 v,
               out float2 uv, out float4 mat, out float3 n) {
    n=hit.N;
    float2 uv0=Push.rt.mainUVs[tri*3].xy;
    float2 du=Push.rt.mainUVs[tri*3+1].xy-uv0;
    float2 dv=Push.rt.mainUVs[tri*3+2].xy-uv0;
    uv=uv0+bary.x*du+bary.y*dv;
    mat=MaterialAt(base,uv);
    if(mat.x<.065 || mat.y<.18)return false;
    float det=du.x*dv.y-dv.x*du.y;
    float2 xy=(mat.zw*255.0-128.0)/127.0;
    if(abs(det)>1e-10 && dot(xy,xy)>1e-6) {
        Vertex[3] vert=TriangleVertices(tri);
        float3 e=vert[1].position-vert[0].position;
        float3 f=vert[2].position-vert[0].position;
        float3 t=(e*dv.y-f*du.y)*sign(det);
        t-=n*dot(n,t);
        if(dot(t,t)>1e-14) {
            t=normalize(t);
            float3 b=cross(n,t)*sign(det);
            float3 mapped=normalize(t*xy.x+b*xy.y+n*sqrt(saturate(1-dot(xy,xy))));
            if(dot(v,mapped)>0.001)n=mapped;
        }
    }
    return true;
}

float3 MetalTint(uint base,float2 uv) {
    uint layoutBits=Push.materials[base];
    if(layoutBits==0u)
        return saturate(asfloat(uint3(Push.materials[base+1],Push.materials[base+2],Push.materials[base+3])));
    uint side=layoutBits&65535u;
    float3 t=PlaneAt(base,base+side*side,int(layoutBits>>16),uv).rgb;
    return t*t;
}

// Visible GGX normals in the frame of the shading normal. Sample a disk on
// the stretched hemisphere, then transform the normal back to world space.
float3 GlossDirection(float3 v,float3 n,float alpha,float2 u) {
    if(alpha<=.001) return reflect(-v,n);
    float3 t=normalize(cross(abs(n.z)<.999?float3(0,0,1):float3(0,1,0),n));
    float3 b=cross(n,t);
    float3 eye=normalize(float3(dot(t,v)*alpha,dot(b,v)*alpha,max(1e-5,dot(n,v))));
    float3 a=eye.z<.99999?normalize(float3(-eye.y,eye.x,0)):float3(1,0,0);
    float3 c=cross(eye,a);
    float r=sqrt(u.x), phi=2*float.getPi()*u.y;
    float x=r*cos(phi);
    float y=lerp(sqrt(saturate(1-x*x)),r*sin(phi),.5*(1+eye.z));
    float3 h=x*a+y*c+sqrt(saturate(1-x*x-y*y))*eye;
    float3 normal=normalize(alpha*(h.x*t+h.y*b)+max(0.0,h.z)*n);
    return reflect(-v,normal);
}

// Density of the reflected direction for a visible GGX normal: D(h) *
// G1(v) / (4 n.v). The Unity material still owns the BRDF response.
float GlossDensity(float3 v,float3 n,float3 d,float alpha) {
    float nv=dot(n,v);
    if(nv<=0 || dot(n,d)<=0)return 0;
    float nh=saturate(dot(n,normalize(v+d)));
    float a2=alpha*alpha;
    float f=(1-nh*nh)+nh*nh*a2;
    return a2/(2*float.getPi()*f*f*(nv+sqrt(a2+(1-a2)*nv*nv)));
}
float SunArea(Light sun) {
    return 2*float.getPi()*(1-cos(.5*sun.ShadowRadiusOrAngle));
}

// Local lights are sampled over their apparent solid angle. For tiny bulbs
// (radius/distance)^2 can be smaller than the float spacing near 1.
float SphereArea(float r2) {
    return 2*float.getPi()*r2/(1+sqrt(max(0.0,1-r2)));
}
float LocalRate() {
    return Push.lightCount<=6u ? 1.0 : 4.0/float(Push.lightCount);
}
float InverseLightPdf(Light light,Ray ray) {
    LightType ty=light.Type();
    if(ty==LightType::Directional)return SunArea(light);
    if(ty==LightType::Point || ty==LightType::Spot){
        float3 d=light.position-ray.P;
        float radius=max(.002,light.ShadowRadiusOrAngle);
        float r2=radius*radius/max(1e-12,dot(d,d));
        return r2<1 ? SphereArea(r2)/LocalRate():0;
    }
    if(ty==LightType::Area){
        float facing=-dot(ray.D,light.direction);
        if(facing<1e-5)return 0;
        float t=dot(ray.P-light.position,light.direction)/facing;
        return facing*light.AreaOrCookieSize.x*light.AreaOrCookieSize.y/(max(1e-12,t*t)*LocalRate());
    }
    return 0;
}
float3 BulbDirection(float3 axis,float omega,float2 xi) {
    float3 t,b;
    CreateOrthoBasis(axis,t,b);
    float delta=omega*xi.x/(2*float.getPi());
    float phi=2*float.getPi()*xi.y;
    return normalize(axis*(1-delta)+sqrt(max(0.0,delta*(2-delta)))*(t*cos(phi)+b*sin(phi)));
}

// The primary BSDF is evaluated by Unity. Secondary hits use the Fresnel
// factor and GGX masking term for the sampled exit direction here.
float3 ExitWeight(float3 v,float3 n,float3 d,float alpha,float3 tint) {
    float nl=saturate(dot(n,d));
    float mask=2*nl/max(1e-7,nl+sqrt(nl*nl+alpha*alpha*(1-nl*nl)));
    float vh=sqrt(saturate(.5+.5*dot(v,d)));
    return lerp(tint,1.0,pow(1-vh,5.0))*mask;
}

// One sample per solar disc. For large light sets, bound the expected
// local shadow-ray count and include the selection rate in both weights.
float3 SampleLights(Ray ray,float3 v,float3 n,float3 ng,float alpha,
                    uint paths,uint seed,bool secondary,float3 tint) {
    if(alpha<=.001 || (Push.flags&1u)==0u)return 0;
    uint3 seq=BlueNoiseIndexing(seed,RadianceIndex(),~0u,RadianceCount(),SamplingPattern::BlueNoiseFirst);
    float2 u=SobolBurleySample2D(seq.x,62u,seq.y,seq.z);
    float shift=SobolBurleySample1D(seq.x,60u,seq.y,seq.z);
    float rate=LocalRate();
    float3 sum=0;
    [loop] for(uint j=0;j<Push.lightCount;j++){
        Light l=Push.lights[j];
        LightType ty=l.Type();
        if(all(l.color<=0))continue;
        float2 xi=DecorrelateSample2D(u,j);
        float invPdf;
        if(ty==LightType::Directional){
            if(l.ShadowRadiusOrAngle<=0)continue;
            ray.D=GetDirectionalLightAngle(l.direction,.5*l.ShadowRadiusOrAngle,xi);
            invPdf=SunArea(l);
        }else{
            if(rate<1 && frac(float(j)*rate+shift)>=rate)continue;
            if(ty==LightType::Point || ty==LightType::Spot){
                float3 diff=l.position-ray.P;
                float radius=max(.002,l.ShadowRadiusOrAngle);
                float r2=radius*radius/max(1e-12,dot(diff,diff));
                if(r2>=1)continue;
                float omega=SphereArea(r2);
                ray.D=BulbDirection(normalize(diff),omega,xi);
                invPdf=omega/rate;
            }else if(ty==LightType::Area){
                float2 xy=(xi-.5)*l.AreaOrCookieSize;
                ray.D=normalize(l.position-ray.P+xy.x*cross(l.up,l.direction)+xy.y*l.up);
                invPdf=InverseLightPdf(l,ray);
            }else continue;
        }
        if(dot(ng,ray.D)<=0)continue;
        float k=invPdf*GlossDensity(v,n,ray.D,alpha);
        if(k<=0)continue;
        ReflectedSegment beam=TraceReflected(ray,seed,0,true);
        if(beam.source==j){
            float3 value=beam.weight*(k/(1+paths*k));
            sum+=secondary ? value*ExitWeight(v,n,ray.D,alpha,tint) : value;
        }
    }
    return sum;
}

float3 MetalPath(Ray ray,float3 v,float3 n,float alpha,uint paths,uint seed,float3 fallback) {
    float3 result=0,weight=1;
    uint limit=min(3u,max(1u,RadianceBounces()));
    [loop] for(uint segment=0;segment<limit;segment++){
        ReflectedSegment s=TraceReflected(ray,seed,fallback,false);
        if(s.source!=uint::maxValue && alpha>.001){
            float invPdf=InverseLightPdf(Push.lights[s.source],ray);
            if(invPdf>0){
                float k=invPdf*GlossDensity(v,n,ray.D,alpha);
                s.weight*=paths*k/(1+paths*k);
            }
        }
        Hit h=s.surface;
        if(segment+1>=limit || h.primitiveID==uint::maxValue || !h.frontFace)
            return result+weight*ResolveReflected(s,seed);
        uint base=Push.materials[Push.rt.indices[3*h.primitiveID]];
        if(base==0u)return result+weight*ResolveReflected(s,seed);
        uint info=Push.materials[base];
        if(info!=0u && (info>>16)==0u)return result+weight*ResolveReflected(s,seed);
        Surface hit=Surface::Get(h.primitiveID,h.bary,true);
        v=-ray.D;
        float2 uv;
        float4 mat;
        if(!ReadGloss(base,h.primitiveID,h.bary,hit,v,uv,mat,n))
            return result+weight*ResolveReflected(s,seed);
        float metal=smoothstep(.07,.95,mat.x)*smoothstep(.18,.42,mat.y);
        // A partial metal keeps its non-specular contribution. Do not add
        // the Standard Meta approximation a second time on a full metal.
        result+=weight*s.color;
        weight*=s.weight;
        if(metal<1)result+=weight*(1-metal)*PreviewRadiance(h.primitiveID,h.bary,true,seed,true).rgb;
        weight*=metal;
        if(all(weight<=0))break;
        float3 tint=MetalTint(base,uv);
        ray.P=RayOffset(hit.P,hit.Ng);
        seed=HashHPUint(seed^0x6c8e9cf5u);
        alpha=(1-mat.y)*(1-mat.y);
        paths=1u;
        result+=weight*SampleLights(ray,v,n,hit.Ng,alpha,paths,seed,true,tint);
        uint3 seq=BlueNoiseIndexing(seed,RadianceIndex(),~0u,RadianceCount(),SamplingPattern::BlueNoiseFirst);
        float2 xi=SobolBurleySample2D(seq.x,61u,seq.y,seq.z);
        ray.D=GlossDirection(v,n,alpha,xi);
        if(dot(hit.Ng,ray.D)<=0 || dot(n,ray.D)<=0)break;
        weight*=ExitWeight(v,n,ray.D,alpha,tint);
    }
    return result;
}
