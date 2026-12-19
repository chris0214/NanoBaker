// Copyright 2026 克里斯提亚娜
// A collimated source, one homogeneous sphere, and a receiver beyond the
// rear tangent plane. Units below are sphere radii. No screen-space inputs.
// x = sin((i - t)), i and t the angles at entry. Snell's law gives the
// impact parameter b. After both refractions the signed radius on plane z
// is (b - z sin(2(i-t))) / cos(2(i-t)).
struct LensRay
{
    float b, db, sn, cs, angular;
    static LensRay FromAngle(float x, float n)
    {
        LensRay a;
        float c = sqrt(max(1e-8,1-x*x));
        float inv = rsqrt((n-c)*(n-c)+x*x);
        a.b = n*x*inv;
        a.db = n*(n-c)*(n-rcp(c))*inv*inv*inv;
        a.sn = 2*x*c;
        a.cs = 1-2*x*x;
        a.angular = 2/c;
        return a;
    }
};

float3 SphereTransmission(Light light, float b, float n, float radius)
{
    float ci = sqrt(saturate(1-b*b));
    float ct = sqrt(saturate(1-b*b/(n*n)));
    float rs = (ci-n*ct)/max(1e-6,ci+n*ct);
    float rp = (n*ci-ct)/max(1e-6,n*ci+ct);
    float transmit = saturate(1-.5*(rs*rs+rp*rp));
    float3 tint = clamp(float3(light.AreaOrCookieSize,light.range),.001,1);
    return (transmit*transmit)*pow(tint,2*radius*ct);
}

// Accumulate actual incident irradiance before collapsing the directions for
// Glim's one-direction-per-light output. A probe receives incident radiance.
float3 LensIrradiance(Light light, float3 p, float3 v, float3 normal, float3 sun,
                      float3 tangent, float z, float r, float radius, float n,
                      bool probe, ShadowTerminator terminator, out float3 L)
{
    float3 irradiance = 0;
    float3 moment = 0;
    L = sun;
    // Outside the shadow cylinder the unobstructed sun is still visible.
    if(r >= 1)
    {
        float cosine = probe ? 1 : saturate(dot(normal,sun));
        if(cosine > 0)
        {
            Ray ray;
            ray.P=p; ray.D=sun; ray.tMin=0; ray.tMax=RAY_MAX;
            terminator.OffsetShadowRay(ray,normal,sun);
            irradiance = cosine * (light.CastShadows() ? TraceShadowRay(ray) : float3(1));
            moment = sun*Luminance(irradiance);
        }
    }
    float limit = min(.7071067,sqrt(saturate(1-1/(n*n))));
    // There is one crossed ray. Before the paraxial focus, there can also
    // be two rays on the receiver's side. Locate the stationary radius.
    float peak = 0;
    if(z < n/(2*(n-1)) && r < 1)
    {
        float lo=0, hi=limit;
        [loop] for(int i=0;i<13;i++)
        {
            float x=.5*(lo+hi);
            LensRay a=LensRay.FromAngle(x,n);
            if(a.db*a.cs/a.angular + a.b*a.sn > z) lo=x;
            else hi=x;
        }
        peak=.5*(lo+hi);
    }
    LensRay edge=LensRay.FromAngle(peak,n);
    int count = (peak>0 && edge.b-z*edge.sn > r*edge.cs) ? 3 : 1;
    [loop] for(int k=0;k<count;k++)
    {
        float signSide=k==0?-1:1;
        float target=signSide*r;
        float lo=k==1?0:peak;
        float hi=k==1?peak:limit;
        LensRay end=LensRay.FromAngle(hi,n);
        if(k!=1 && end.b-z*end.sn > target*end.cs) continue;
        [loop] for(int j=0;j<16;j++)
        {
            float x=.5*(lo+hi);
            LensRay a=LensRay.FromAngle(x,n);
            bool positive=a.b-z*a.sn > target*a.cs;
            if(positive != (k==1)) lo=x;
            else hi=x;
        }
        LensRay a=LensRay.FromAngle(.5*(lo+hi),n);
        float3 side=signSide*tangent;
        float3 incoming=sun*a.cs+side*a.sn;
        float cosine=probe?1:saturate(dot(normal,incoming));
        if(cosine<=0)continue;
        // Power in b db divided by projected receiver area. The derivative
        // includes foreshortening, so only the receiver's cosine is left.
        float jacobian=abs(a.db-(z*a.cs-target*a.sn)*a.angular);
        float flux=min(160.0,a.b*max(0,a.db)/max(1e-7,r*jacobian));
        float3 value=cosine*flux*SphereTransmission(light,a.b,n,radius);
        if(light.CastShadows() && any(value>0))
        {
            float ci=sqrt(saturate(1-a.b*a.b));
            Ray ray;
            ray.P=p;ray.D=incoming;ray.tMin=0;
            ray.tMax=max(0.0,radius*(-dot(v,incoming)-ci));
            terminator.OffsetShadowRay(ray,normal,incoming);
            if(ray.tMax>0)value*=TraceShadowRay(ray);
            // The sphere is analytic, excluded from the scene acceleration
            // structure. Test the other end of the path against real blockers.
            ray.P=light.position+radius*(a.b*side+ci*sun);
            ray.D=sun;ray.tMin=0;ray.tMax=RAY_MAX;
            if(any(value>0))value*=TraceShadowRay(ray);
        }
        irradiance+=value;
        moment+=incoming*Luminance(value);
    }
    if(dot(moment,moment)>1e-14)L=normalize(moment);
    return probe?irradiance:irradiance/max(1e-6,saturate(dot(L,normal)));
}
