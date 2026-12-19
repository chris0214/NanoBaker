using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Glim
{
    public class BakeContextGroup
    {
        public Color32[] albedo;
        public byte[] emission;
        public Bindings.LightmapSettings settings;
        public GlimLightmapGroup groupAsset;

        public string aoGuid = GUID.Generate().ToString();
        public string diffuseGuid = GUID.Generate().ToString();
        public string directionalGuid = GUID.Generate().ToString();
        public string shadowmaskGuid = GUID.Generate().ToString();

        public BakeContextGroup(GlimLightmapGroup group, IList<Renderer> renderers)
        {
            groupAsset = group;

            settings = new Bindings.LightmapSettings(group);

            using var metaAlbedo = new MetaTexture((int)settings.width, MetaTexture.AtlasType.Albedo);
            using var metaEmission = new MetaTexture((int)settings.width, MetaTexture.AtlasType.Emission);

            // Conservative (expanded) meshes are shared by both atlases so each is built once.
            // Disposed after the readbacks below complete, so the GPU is done with them.
            using var conservativeMeshes = new ConservativeMeshCache((int)settings.width);

            // The two atlases are independent, so issue both readbacks before blocking on
            // either and let them overlap rather than stalling on each in turn.
            var albedoRequest = metaAlbedo.CreateAtlas(renderers, MetaTexture.AtlasType.Albedo, conservativeMeshes);
            var emissionRequest = metaEmission.CreateAtlas(renderers, MetaTexture.AtlasType.Emission, conservativeMeshes);

            albedoRequest.WaitForCompletion();
            emissionRequest.WaitForCompletion();

            albedo = albedoRequest.GetData<Color32>().ToArray();
            emission = emissionRequest.GetData<byte>().ToArray();
        }

        public BakeContextGroup(GlimLightmapGroup group, Terrain terrain)
        {
            groupAsset = group;

            settings = new Bindings.LightmapSettings(group);

            using var metaAlbedo = new TerrainMetaTexture((int)settings.width);
            albedo = metaAlbedo.CreateAtlas(terrain);
            emission = new byte[group.Width * group.Height * 4];
        }

        public void ClearPixels()
        {
            albedo = Array.Empty<Color32>();
            emission = Array.Empty<byte>();
        }
    }

    public class LightProbeVolumeData
    {
        public int id;
        public Component source;
        public Matrix4x4 localToWorld;
        public int indexStart;
        public Vector3Int resolution;
    }

    public struct CookiePixelsData
    {
        public Color32[] pixels;
        public uint width;
        public uint height;
    }

    public struct AlphaPixelsData
    {
        public byte[] pixels;
        public uint width;
        public uint height;
    }

    public partial class BakeContext
    {
        void ExportTerrain(GameObject[] rootObjects, SerializedObject lda)
        {
            uint groupIndex = (uint)groups.Count;
            var terrains = rootObjects
                .SelectMany(x => x.GetComponentsInChildren<Terrain>(false))
                .Where(t => t.enabled && t.gameObject.activeInHierarchy
                    && GameObjectUtility.GetStaticEditorFlags(t.gameObject).HasFlag(StaticEditorFlags.ContributeGI));

            foreach (var terrain in terrains)
            {
                var data = terrain.terrainData;
                if (data == null) continue;

                Vector4 scaleOffset = new(1, 1, 0, 0);
                bool hasHoles = data.holesTexture != null;
                var selector = terrain.GetComponent<GlimLightmapGroupSelector>();
                var group = selector ? selector.group : null;
                bool temporary = !group;
                if (temporary) group = ScriptableObject.CreateInstance<GlimLightmapGroup>();
                try
                {
                    groups.Add(new BakeContextGroup(group, terrain));
                }
                finally
                {
                    if (temporary) Object.DestroyImmediate(group);
                }

                var mesh = TerrainExporter.GenerateMesh(data, terrain.transform.position, step: 4);
                try
                {
                    mesh.RecalculateTangents();
                    var meshData = new Glim.MeshData
                    {
                        vertices = mesh.vertices,
                        normals = mesh.normals,
                        tangents = mesh.tangents,
                        lightmapUVs = mesh.uv,
                        mainUVs = mesh.uv,
                        indices = mesh.triangles,
                        groupIndex = groupIndex,
                        backfaceGI = false,
                        transparent = hasHoles,
                        emissive = false,
                        fixSeams = false,
                        alphaTexture = data.holesTexture,
                        alphaWrap = false,
                        cutoff = 0.5f,
                    };
                    sceneMesh.Add(meshData);
                }
                finally
                {
                    Object.DestroyImmediate(mesh);
                }

                if (!isPreview)
                {
                    var rendererDataIds = lda.FindProperty("m_LightmappedRendererDataIDs");
                    var rendererData = lda.FindProperty("m_LightmappedRendererData");
                    rendererDataIds.arraySize += 1;
                    rendererData.arraySize += 1;
                    int lastIndex = rendererData.arraySize - 1;

                    var ids = rendererDataIds.GetArrayElementAtIndex(lastIndex);
                    var lmData = rendererData.GetArrayElementAtIndex(lastIndex);

                    var soi = LightingData.ObjectToSOI(terrain);

                    ids.Next(true);
                    ids.longValue = soi.MainLFID;
                    ids.Next(false);
                    ids.longValue = soi.PrefabLFID;

                    lmData.FindPropertyRelative("lightmapIndex").intValue = (int)groupIndex;
                    lmData.FindPropertyRelative("lightmapST").vector4Value = scaleOffset;
                    lmData.FindPropertyRelative("lightmapSTDynamic").vector4Value = scaleOffset;
                    lmData.FindPropertyRelative("terrainDynamicUVST").vector4Value = scaleOffset;
                    lmData.FindPropertyRelative("terrainChunkDynamicUVST").vector4Value = scaleOffset;
                    lmData.FindPropertyRelative("lightmapIndexDynamic").intValue = 65535;
                    lmData.FindPropertyRelative("uvMesh").objectReferenceValue = null;
                }

                groupIndex++;
            }
        }

        void ExportAlphaTextures()
        {
            var alphaLookup = new Dictionary<Texture, int>();
            foreach (var mesh in sceneMesh)
            {
                // Include new objects in creative probe captures, even copies of GI-only props.
                const int skipProbeBit = 1 << 21;
                int probeFlags = isPreview && mesh.previewOwner &&
                    !PreviewSceneSync.CreatedDuringPreview(mesh.previewOwner, ScenePreview.RestartMeshes) &&
                    (GameObjectUtility.GetStaticEditorFlags(mesh.previewOwner.gameObject) & StaticEditorFlags.ReflectionProbeStatic) == 0
                    ? skipProbeBit : 0;
                if (!mesh.alphaTexture)
                {
                    mesh.alphaTextureIndex = probeFlags == 0 ? -1 : probeFlags | 0xffff;
                    continue;
                }

                if (!alphaLookup.TryGetValue(mesh.alphaTexture, out int index))
                {
                    index = alphaLookup.Count;
                    alphaLookup[mesh.alphaTexture] = index;

                    alphas.Add(new AlphaPixelsData
                    {
                        pixels = GetAlphaPixels(mesh.alphaTexture),
                        width = (uint)mesh.alphaTexture.width,
                        height = (uint)mesh.alphaTexture.height,
                    });
                }

                // The native ABI reserves the low 16 bits for the shared texture.
                // Filtering belongs to the draw, not to the deduplicated texture.
                const int alphaLinearBit = 1 << 18;
                const int alphaFrontBit = 1 << 19;
                const int alphaFadeBit = 1 << 20;
                mesh.alphaTextureIndex = index | probeFlags | (mesh.alphaLinear ? alphaLinearBit : 0)
                    | (mesh.alphaFrontOnly ? alphaFrontBit : 0)
                    | (mesh.alphaFade ? alphaFadeBit : 0);
                mesh.alphaTexture = null; // drop the reference, only the index is needed from here on
            }
        }
    }
}
