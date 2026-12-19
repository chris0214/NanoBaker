// Copyright 2026 克里斯提亚娜. Match traced distance against the current full-size guide.
Shader "Hidden/Glim/CourtMotion" {
    Properties { _MainTex("Trace and surround",2D)="black"{} }
    SubShader {
        Pass {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert_img
            #pragma fragment resolve
            #include "UnityCG.cginc"
            Texture2D<float4> _MainTex;
            Texture2D<float> _CourtDepth;
            float4 _CourtGrid, _CourtLens;
            float4 resolve(v2f_img i):SV_Target {
                int2 p=int2(i.pos.xy);
                int2 src=int2(_CourtGrid.xy),dst=int2(_CourtGrid.zw);
                if(all(src==dst))return _MainTex.Load(int3(p,0));
                // Copy the six small surround views separately, preserving face edges.
                if(p.y>=dst.y){
                    int2 q=int2(p.x,p.y-dst.y);
                    if(q.x>=6*_CourtLens.z || q.y>=_CourtLens.z)return 0;
                    return _MainTex.Load(int3(q.x,src.y+q.y,0));
                }
                float2 uv=(p+.5)/dst;
                float z=_CourtDepth.Load(int3(p,0))*length(float3((uv*2-1)*_CourtLens.xy,1));
                float2 at=uv*src-.5;
                int2 base=int2(floor(at));
                float3 sum=0;
                float total=0,best=1e20;
                float4 nearest=0;
                float tolerance=max(.012,z*.005);
                [unroll]for(int y=0;y<2;y++)[unroll]for(int x=0;x<2;x++){
                    int2 tap=base+int2(x,y);
                    float4 s=_MainTex.Load(int3(clamp(tap,0,src-1),0));
                    float2 d=abs(tap-at);
                    float dz=abs(s.a-z)/tolerance;
                    float score=dz+dot(d,d);
                    if(score<best){best=score;nearest=s;}
                    float w=s.a>0?saturate(1-dz*dz)*(1-d.x)*(1-d.y):0;
                    sum+=s.rgb*w;total+=w;
                }
                // Preserve the distance of unmatched surfaces for the silhouette search.
                if(total<.01)return nearest;
                return float4(sum/total,z);
            }
            ENDCG
        }
        Pass {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert_img
            #pragma fragment crop
            #include "UnityCG.cginc"
            Texture2D<float4> _MainTex;
            float4 _CourtGrid;
            float4 crop(v2f_img i):SV_Target {
                int2 p=int2(i.pos.xy);
                // Reflect at image edges. The six surrounding views must not bleed into the frame.
                p=min(p,2*int2(_CourtGrid.xy)-1-p);
                return float4(_MainTex.Load(int3(p,0)).rgb,1);
            }
            ENDCG
        }
    }
}
