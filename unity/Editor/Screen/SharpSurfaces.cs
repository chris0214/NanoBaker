// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object=UnityEngine.Object;

namespace Glim
{
    // New Unity primitives use built-in Standard. Borrow a compatible shader for
    // the target camera only. Never edit an imported material, the baked view or
    // the original renderer array saved by the user.
    internal sealed class SharpSurfaces : IDisposable
    {
        readonly HashSet<MeshRenderer> receivers;
        readonly List<(MeshRenderer renderer,Material[] original,Material[] preview)> swaps=new();
        readonly Dictionary<Material,Material> copies=new();
        readonly List<Material> current=new();
        readonly PreviewSurface adapter = new();
        internal Material Map(Material m) => m && copies.TryGetValue(m, out var copy) ? copy : m;
        internal void Refresh(Material m)
        {
            if (copies.TryGetValue(m, out var copy)) adapter.Update(m, copy);
        }

        static SharpSurfaces active;
        internal static bool Traced(MeshRenderer renderer)=>active!=null && active.receivers.Contains(renderer);

        internal static bool Supports(IEnumerable<MeshRenderer> renderers){
            if(!RayStudio.CanStart || !ScenePreview.UseOriginalMaterials ||
                GraphicsSettings.currentRenderPipeline || QualitySettings.activeColorSpace!=ColorSpace.Linear)return false;
            bool found=false, na=false, transparent=false;
            var slots=new List<Material>();
            foreach(var r in renderers){
                if(!r || !r.enabled || r.forceRenderingOff)continue;
                r.GetSharedMaterials(slots);
                foreach(var m in slots){
                    if(!m || !m.shader)continue;
                    if(m.renderQueue>(int)RenderQueue.GeometryLast){transparent=true;continue;}
                    if(!PreviewSurface.Supports(m))return false;
                    na |= m.shader.name.StartsWith("Na-OpenPBR/");
                    found=true;
                }
            }
            var shader=Shader.Find("Hidden/Glim/PreviewStandard");
            return found && shader && shader.isSupported && !(na && (transparent || HasOptics(slots)));
        }

        // Glass and fog volumes often sit outside the static lightmap group.
        static bool HasOptics(List<Material> slots)
        {
            foreach (var r in Object.FindObjectsOfType<MeshRenderer>())
            {
                if (!r.enabled || r.forceRenderingOff) continue;
                r.GetSharedMaterials(slots);
                foreach (var m in slots)
                {
                    if (!m || !m.shader) continue;
                    string name = m.shader.name;
                    if (name == "Na-OpenPBR/Refraction" || name == OpticalMeshBuilder.ShaderName ||
                        name.StartsWith("Glim Lab/", StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        internal SharpSurfaces(IEnumerable<MeshRenderer> renderers){
            receivers=new HashSet<MeshRenderer>(renderers);
            var shader=Shader.Find("Hidden/Glim/PreviewStandard");
            if(!shader || !shader.isSupported)return;
            foreach(var renderer in receivers){
                if(!renderer)continue;
                var source=renderer.sharedMaterials;
                Material[] preview=null;
                for(int i=0;i<source.Length;i++){
                    var m=source[i];
                    if(!m || !m.shader || m.shader.name=="Hidden/Glim/PreviewStandard" || !PreviewSurface.Supports(m) ||
                       m.renderQueue>(int)RenderQueue.GeometryLast)continue;
                    if(!copies.TryGetValue(m,out var copy)){
                        copy=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
                        adapter.Update(m,copy);
                        copy.renderQueue=m.renderQueue;
                        copies.Add(m,copy);
                    }
                    preview??=(Material[])source.Clone();
                    preview[i]=copy;
                }
                if(preview!=null)swaps.Add((renderer,source,preview));
            }
        }
        readonly List<MeshRenderer> adjusted = new();
        readonly List<MaterialPropertyBlock> saved = new();
        readonly MaterialPropertyBlock pose = new();

        internal void MatchPose(MeshRenderer renderer, Matrix4x4 displayed)
        {
            int index = adjusted.Count;
            if (index == saved.Count) saved.Add(new MaterialPropertyBlock());
            renderer.GetPropertyBlock(saved[index]);
            renderer.GetPropertyBlock(pose);
            var delta = renderer.worldToLocalMatrix * displayed;
            pose.SetMatrix("_GlimPose", delta);
            pose.SetMatrix("_GlimPoseNormal", delta.inverse.transpose);
            adjusted.Add(renderer);
            renderer.SetPropertyBlock(pose);
        }

        internal void Bind(){
            active=this;
            foreach(var (r,source,preview) in swaps){
                if(!r)continue;
                r.GetSharedMaterials(current);
                if(current.Count!=source.Length)continue;
                bool matches=true;
                for(int i=0;i<source.Length;i++)matches&=current[i]==source[i];
                if(matches)r.sharedMaterials=preview;
            }
        }
        internal void Restore(){
            if(active!=this)return;
            active=null;
            for (int i = 0; i < adjusted.Count; i++)
                if (adjusted[i]) adjusted[i].SetPropertyBlock(saved[i].isEmpty ? null : saved[i]);
            adjusted.Clear();
            foreach(var (r,source,preview) in swaps){
                if(!r)continue;
                r.GetSharedMaterials(current);
                bool changed=false,exact=source.Length==current.Count;
                for(int i=0;i<Math.Min(current.Count,source.Length);i++){
                    exact&=current[i]==preview[i];
                    if(source[i]==preview[i] || current[i]!=preview[i])continue;
                    current[i]=source[i];changed=true;
                }
                if(changed)r.sharedMaterials=exact?source:current.ToArray();
            }
        }
        public void Dispose(){
            Restore();
            foreach(var m in copies.Values)if(m)Object.DestroyImmediate(m);
            adapter.Dispose();
            copies.Clear();swaps.Clear();
        }
    }
}
