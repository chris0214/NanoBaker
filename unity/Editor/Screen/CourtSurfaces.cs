// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object=UnityEngine.Object;

namespace Glim
{
    // Draw the same submeshes and alpha coverage as the visible Standard pass.
    internal static class CourtSurfaces
    {
        static readonly List<(Renderer renderer,int part,Material pass)> draws=new();
        static readonly Dictionary<Material,Material> cutouts=new();
        public static void Build(Material guide){
            Release();
            int triangles=0,masked=0;
            foreach(var r in Object.FindObjectsOfType<MeshRenderer>()){
                if(!r.enabled || r.forceRenderingOff || !SharpSurfaces.Traced(r))continue;
                var mesh=r.GetComponent<MeshFilter>()?.sharedMesh;
                if(!mesh)continue;
                var slots=r.sharedMaterials;
                for(int i=0;i<mesh.subMeshCount && i<slots.Length;i++){
                    var m=slots[i];
                    if(!m || m.shader.name!="Hidden/Glim/PreviewStandard")continue;
                    var pass=guide;
                    if(m.IsKeywordEnabled("_ALPHATEST_ON")){
                        if(!cutouts.TryGetValue(m,out pass)){
                            pass=new Material(guide){hideFlags=HideFlags.HideAndDontSave};
                            pass.EnableKeyword("COURT_CLIP");
                            pass.SetTexture("_Coverage",m.mainTexture);
                            pass.SetFloat("_CourtLeaf",m.GetFloat("_CourtLeaf"));
                            var s=m.mainTextureScale; var t=m.mainTextureOffset;
                            pass.SetVector("_UVScaleOffset",new Vector4(s.x,s.y,t.x,t.y));
                            pass.SetFloat("_Threshold",m.GetFloat("_Cutoff")/Mathf.Max(m.color.a,0.0001f));
                            cutouts.Add(m,pass);
                        }
                        masked++;
                    }
                    draws.Add((r,i,pass));
                    triangles+=(int)mesh.GetIndexCount(i)/3;
                }
            }
            Debug.Log($"COURT geometry draws={draws.Count} tris={triangles} cutoutDraws={masked} cutoutMats={cutouts.Count}");
            if(draws.Count==0)throw new InvalidOperationException("没有可绘制的 Standard 网格");
        }
        public static void Draw(CommandBuffer buffer){
            foreach(var d in draws)if(d.renderer && d.renderer.enabled)
                buffer.DrawRenderer(d.renderer,d.pass,d.part,0);
        }
        public static void Release(){
            foreach(var m in cutouts.Values)if(m)Object.DestroyImmediate(m);
            cutouts.Clear();draws.Clear();
        }
    }
}
