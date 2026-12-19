// Copyright 2026 克里斯提亚娜. Shared by the camera and light transport.
float4 fetch(uint k) { return _Faces.Load(int3(k&255u,k>>8u,0)); }
static const float Eps=0.000015;
struct Hit { float t; uint addr; float2 bary; };
// Direction stays in local units / world metre. Do not normalize
// after transforming: absorption must follow non-uniform scale.
Hit closest(float3 p, float3 d, float end, uint ignore)
{
    float3 ro=mul(GLIM_TO_LOCAL,float4(p,1)).xyz;
    float3 rd=mul((float3x3)GLIM_TO_LOCAL,d);
    float3 inv=(step(0,rd)*2-1)/max(abs(rd),1e-15);
    Hit best;
    best.t=end; best.addr=0; best.bary=0;
    uint stop=(uint)clamp(fetch(0).w,0,131072);
    [loop] for(uint k=0;k<stop;){
        float4 lo=fetch(k), hi=fetch(k+1);
        // Clamp malformed jumps, so a missing/changed data texture
        // cannot leave the traversal looping on itself.
        uint next=max(k+2,(uint)min(lo.w,(float)stop));
        float3 a=(lo.xyz-ro-2e-6)*inv, b=(hi.xyz-ro+2e-6)*inv;
        float3 mn=min(a,b),mx=max(a,b);
        if(max(max(mn.x,mn.y),max(mn.z,Eps))>min(min(mx.x,mx.y),min(mx.z,best.t))){
            k=next; continue;
        }
        k+=2;
        uint count=min((uint)hi.w,4u);
        [loop] for(uint j=0;j<count;++j,k+=6){
            if(k==ignore) continue;
            float3 e1=fetch(k+1).xyz,e2=fetch(k+2).xyz;
            float3 h=cross(rd,e2),s=ro-fetch(k).xyz;
            float det=dot(e1,h);
            if(abs(det)<1e-15)continue;
            float3 q=cross(s,e1);
            float2 bc=float2(dot(s,h),dot(rd,q))/det;
            if(any(bc < -1e-6) || bc.x+bc.y>1.000001)continue;
            float t=dot(e2,q)/det;
            if(t>Eps && t<best.t){best.addr=k;best.t=t;best.bary=bc;}
        }
    }
    return best;
}
float3 surfaceNormal(Hit hit,float3 ray,out float3 geometric)
{
    uint k=hit.addr;
    float3 face=cross(fetch(k+1).xyz,fetch(k+2).xyz);
    geometric=normalize(mul(face,(float3x3)GLIM_TO_LOCAL));
    if(dot(geometric,ray)>0)geometric=-geometric;
    float2 bc=hit.bary;
    float3 n=fetch(k+3).xyz*(1-bc.x-bc.y)+fetch(k+4).xyz*bc.x+fetch(k+5).xyz*bc.y;
    if(dot(n,n)<1e-9)return geometric;
    n=normalize(mul(n,(float3x3)GLIM_TO_LOCAL));
    if(dot(n,geometric)<0)n=-n;
    return dot(n,ray)<-1e-5?n:geometric;
}
float fresnel(float a,float b,float eta)
{
    float s=(a-eta*b)/max(a+eta*b,1e-6);
    float p=(eta*a-b)/max(eta*a+b,1e-6);
    return saturate(.5*(s*s+p*p));
}
