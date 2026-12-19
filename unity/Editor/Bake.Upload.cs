using System;
using UnityEngine;

namespace Glim
{
    public partial class Bake
    {
        static void UploadGeometry(IntPtr app, BakeContext ctx)
        {
            foreach (var group in ctx.groups)
            {
                var diffuseGuid = Bindings.FfiString.FromString(group.diffuseGuid);
                var directionalGuid = Bindings.FfiString.FromString(group.directionalGuid);
                var shadowmaskGuid = Bindings.FfiString.FromString(group.shadowmaskGuid);
                unsafe
                {
                    fixed (Color32* albedoPtr = group.albedo)
                    fixed (byte* emissionsPtr = group.emission)
                    {
                        Bindings.app_add_lightmap_group(
                            app,
                            group.settings,
                            (byte*)albedoPtr,
                            (uint)(group.albedo.Length * 4),
                            emissionsPtr,
                            (uint)group.emission.Length,
                            diffuseGuid,
                            directionalGuid,
                            shadowmaskGuid
                        );
                    }
                }
                group.ClearPixels();
            }

            for (int i = 0; i < ctx.sceneMesh.Count; i++)
            {
                var data = ctx.sceneMesh[i];

                Debug.Assert(data.lightmapUVs.Length == data.mainUVs.Length);

                unsafe
                {
                    fixed (Vector3* vPtr = data.vertices)
                    fixed (Vector3* nPtr = data.normals)
                    fixed (Vector2* lmuvPtr = data.lightmapUVs)
                    fixed (Vector2* mainuvPtr = data.mainUVs)
                    fixed (Vector4* tangentsPtr = data.tangents)
                    fixed (int* iPtr = data.indices)
                    {
                        var exportedMesh = new Bindings.Mesh
                        {
                            vertices = vPtr,
                            normals = nPtr,
                            lightmapUVs = lmuvPtr,
                            mainUVs = mainuvPtr,
                            tangents = tangentsPtr,
                            indices = (uint*)iPtr,
                            vertices_length = (uint)data.vertices.Length,
                            indices_length = (uint)data.indices.Length,
                            lightmap_group = data.groupIndex,
                            backface_gi = data.backfaceGI,
                            emissive = data.emissive,
                            fix_seams = data.fixSeams,
                            transparent = data.transparent,
                            no_shadows = data.noShadows,
                            alpha_index = data.alphaTextureIndex,
                            cutoff = data.cutoff,
                            alpha_wrap = data.alphaWrap,
                            alpha_blend = data.alphaBlend,
                            alpha_intensity = data.alphaIntensity,
                            transmission = data.alphaBlend ? data.transmission : 0.0f,
                            emission_multiplier = data.emissionMultiplier,
                            shadow_terminator = data.shadowTerminator,
                        };

                        Bindings.AddMesh(app, exportedMesh, data.previewMetaRoughness);
                    }
                }
            }
            ctx.sceneMesh = new();
        }

        static void UploadLighting(IntPtr app, BakeContext ctx)
        {
            foreach (var light in ctx.bakeLights)
            {
                Bindings.app_add_light(app, light);
            }

            for (int i = 0; i < ctx.cookies.Count; i++)
            {
                CookiePixelsData cookie = ctx.cookies[i];

                unsafe
                {
                    fixed (Color32* pixels = cookie.pixels)
                    {
                        Bindings.app_add_light_cookie(app, pixels, (uint)cookie.pixels.Length * 4, cookie.width, cookie.height);
                    }
                }

                cookie.pixels = Array.Empty<Color32>();
                ctx.cookies[i] = cookie;
            }

            for (int i = 0; i < ctx.alphas.Count; i++)
            {
                var a = ctx.alphas[i];

                unsafe
                {
                    fixed (byte* pixels = a.pixels)
                    {
                        Bindings.app_add_alpha_texture(app, pixels, (uint)a.pixels.Length, a.width, a.height);
                    }
                }
                a.pixels = Array.Empty<byte>();
                ctx.alphas[i] = a;
            }

            foreach (var position in ctx.probePositions)
            {
                Vector3 p = (Vector3)position;
                float r = position.w;
                Bindings.app_add_probe(app, p, r);
            }

            uint size = (uint)Mathf.Sqrt(ctx.ambientPixels.Length / 6);

            Bindings.app_set_skybox(app, ctx.ambientPixels, (uint)ctx.ambientPixels.Length * 4, size, size);
        }
    }
}
