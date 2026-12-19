bool CanPairShadow(Light light)
{
    return light.CastShadows() && light.ShadowRadiusOrAngle > 0 &&
           (light.Type() == LightType::Directional || light.Type() == LightType::Point || light.Type() == LightType::Spot);
}

// The sun uses polar angles. Point and spot lights use a concentric disk.
float2 OppositeShadowSample(Light light, float2 xi)
{
    return light.Type() == LightType::Directional ? float2(xi.x, frac(xi.y + 0.5)) : 1.0 - xi;
}

float3 ShadeLightDirect(Light light, float3 positionWS, float3 normalWS, float2 xi, float3 throughput, out float3 L, bool isLightProbe, ShadowTerminator terminator)
{
    Ray shadowRay;
    shadowRay.P = positionWS;
    shadowRay.tMin = 0;

    float rectSolidAngle = 0.0;
    float3 cookieColor = 1.0;
    bool hasCookie = light.cookie != uint::maxValue;

    float3 fwd = light.direction;
    float3 right = normalize(cross(light.up, fwd));
    float3 up = light.up;

    LightType ty = light.Type();

    bool beam = hasCookie && (light.SpotInnerPercent == -8.0 || light.SpotInnerPercent == -9.0) &&
                (ty == LightType::Point || ty == LightType::Directional);
    hasCookie = hasCookie && !beam;
    float falloff;
    if (ty == LightType::Directional)
    {
        L = GetDirectionalLightAngle(light.direction, light.ShadowRadiusOrAngle, xi);
        falloff = 1.0;

        // Only ExportGlassSphere sets this directional-only payload.
        [branch] if (!beam && !hasCookie && light.SpotInnerPercent <= -1 && light.SpotOuter > 0)
        {
            float radius = light.SpotOuter;
            float n = -light.SpotInnerPercent;
            float3 v = (positionWS-light.position)/radius;
            float z = -dot(v,L);
            if(z>=1)
            {
                float3 radial=v+L*z;
                float r=length(radial);
                if(n<=1.0001)
                {
                    if(r<1)cookieColor=SphereTransmission(light,r,1,radius);
                }
                else
                {
                    float3 tangent=r>1e-6?radial/r:right;
                    float3 incident=L;
                    return light.color*throughput*LensIrradiance(light,positionWS,v,normalWS,incident,tangent,
                               z,max(.003,r),radius,n,isLightProbe,terminator,L);
                }
            }
        }

        shadowRay.tMax = RAY_MAX;

        if (hasCookie)
        {
            float3 toPoint = positionWS - light.position;
            float2 xy = float2(dot(toPoint, right), dot(toPoint, up));

            float2 cookieUV = xy / max(light.AreaOrCookieSize, 1e-4) + 0.5;
            cookieUV = frac(cookieUV);

            cookieColor = SampleCookie(cookieUV, light.cookie).rgb;
        }
    }
    else
    {
        if (ty == LightType::Area)
        {
            float2 size = light.AreaOrCookieSize;
            float3 corner = light.position - right * (0.5 * size.x) - up * (0.5 * size.y);
            float2 rectUV = xi;

            SphericalRectangle rect = SphericalRectangle::Create(positionWS, corner, right, up, size);
            if (rect.UseForSampling())
            {
                L = rect.Sample(xi);
                rectSolidAngle = rect.solidAngle;
                rectUV = saturate(float2(dot(L - corner, right), dot(L - corner, up)) / max(size, 1e-6));
            }
            else
            {
                L = corner + right * (xi.x * size.x) + up * (xi.y * size.y);
            }

            if (hasCookie)
            {
                float2 cookieUV = float2(1.0 - rectUV.x, rectUV.y);
                cookieColor = SampleCookie(cookieUV, light.cookie).rgb;
            }
        }
        else if (ty == LightType::Disc)
        {
            float radius = light.AreaOrCookieSize.x;
            float2 d;

            // Solid angle sample the bounding square. Points outside the disc contribute
            // nothing, which keeps the estimate unbiased with a bounded weight.
            float3 corner = light.position - (right + up) * radius;
            SphericalRectangle rect = SphericalRectangle::Create(positionWS, corner, right, up, 2.0 * radius);
            if (rect.UseForSampling())
            {
                L = rect.Sample(xi);
                d = float2(dot(L - light.position, right), dot(L - light.position, up)) / max(radius, 1e-6);
                rectSolidAngle = dot(d, d) <= 1.0 ? rect.solidAngle : -1.0;
            }
            else
            {
                d = SampleDiskConcentric(xi);
                L = light.position + (right * d.x + up * d.y) * radius;
            }

            if (hasCookie)
            {
                float2 cookieUV = float2(1.0 - (d.x * 0.5 + 0.5), d.y * 0.5 + 0.5);
                cookieColor = SampleCookie(cookieUV, light.cookie).rgb;
            }
        }
        else
        {
            L = light.position;
            if (light.ShadowRadiusOrAngle > 0.0)
            {
                L = RandomPointOnOrientedDisk(light.position, light.ShadowRadiusOrAngle, positionWS, xi);
            }
        }

        float3 positionToLight = L - positionWS;
        L = normalize(positionToLight);

        float distanceSquare = dot(positionToLight, positionToLight);

        float rangeSq = light.range * light.range;

        falloff = LightFalloff(distanceSquare, 1.0 / rangeSq, LIGHT_FALLOFF_TYPE);

        if (ty == LightType::Spot)
        {
            float spotScale;
            float spotOffset;
            SpotLightScaleOffset(light.SpotOuter, light.SpotInnerPercent, spotScale, spotOffset);
            float3 toLightCenter = normalize(light.position - positionWS);
            float spotAttenuation = SpotLightAngleAttenuation(light.direction, toLightCenter, spotScale, spotOffset);

            falloff *= spotAttenuation;

            if (hasCookie)
            {
                float3 up = cross(right, fwd);

                float3 toPoint = positionWS - light.position;

                float z = dot(toPoint, fwd);
                float2 xy = float2(dot(toPoint, right), dot(toPoint, up));

                float tanHalfAngle = tan(radians(light.SpotOuter) * 0.5);

                float2 cookieUV = xy / (max(z, 1e-4) * tanHalfAngle);
                cookieUV = cookieUV * 0.5 + 0.5;
                cookieUV = 1.0 - cookieUV;

                // cookieColor = float3(cookieUV, 0.0);
                cookieColor = SampleCookie(cookieUV, light.cookie).rgb;
            }
        }

        if (ty == LightType::Point && hasCookie)
        {
            float3 d = positionWS - light.position;
            float3 dirLocal = float3(dot(d, right), dot(d, up), dot(d, fwd));
            cookieColor = SampleCookieOctahedral(dirLocal, light.cookie).rgb;
        }

        if (ty == LightType::Area)
        {
            float cosLight = saturate(dot(-L, light.direction));
            if (rectSolidAngle > 0.0)
            {
                falloff = cosLight > 0.0 ? rectSolidAngle / float::getPi() : 0.0;
            }
            else
            {
                float area = light.AreaOrCookieSize.x * light.AreaOrCookieSize.y;
                falloff = (cosLight * area) / (float ::getPi() * distanceSquare);
            }
        }
        else if (ty == LightType::Disc)
        {
            float cosLight = saturate(dot(-L, light.direction));
            if (rectSolidAngle != 0.0)
            {
                falloff = (cosLight > 0.0 && rectSolidAngle > 0.0) ? rectSolidAngle / float::getPi() : 0.0;
            }
            else
            {
                float radius = light.AreaOrCookieSize.x;
                float area = float ::getPi() * radius * radius;
                falloff = (cosLight * area) / (float ::getPi() * distanceSquare);
            }
        }

        shadowRay.tMax = sqrt(distanceSquare);
    }

    shadowRay.D = L;
    BeamPath path = {};
    [branch] if (beam) cookieColor = MeshBeam(light, positionWS, right, up, L, path);

    float3 color = falloff * light.color * cookieColor * throughput;

    float visible = any(color > 0.0) ? 1 : 0;

    if (!isLightProbe)
    {
        float NoL = dot(normalWS, L);
        visible *= NoL;
    }

    [branch]
    if (visible > 0.0 && light.CastShadows())
    {
        float3 throughGlass = 0;
        [branch] if (path.fraction > 0)
            throughGlass = BeamVisibility(path, shadowRay, normalWS, terminator, ty == LightType::Point);
        float3 straight = 0;
        [branch] if (path.fraction < 1)
        {
            terminator.OffsetShadowRay(shadowRay, normalWS, shadowRay.D);
            straight = TraceShadowRay(shadowRay);
        }
        color *= lerp(straight, throughGlass, path.fraction);
    }

    return color;
}
