using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Glim
{
    public partial class BakeContext
    {
        public List<Bindings.Light> bakeLights = new();
        public List<Light> unityLights = new();
        internal readonly CausticFields fields = new();
        internal readonly List<Texture> uniqueCookies = new();
        internal readonly List<MeshRenderer> previewRenderers = new();
        internal bool previewLayoutMatches = true;
        internal readonly List<(MeshRenderer renderer, Vector4 offset)> previewOffsets = new();
        internal bool previewRepackSafe = true;
        internal int previewTemporaryCount;
        internal uint motionVertices;
        internal bool previewAtlas, screenLighting;
        internal uint[] metalInputs;
        public List<CookiePixelsData> cookies = new();
        public List<AlphaPixelsData> alphas = new();
        public List<Glim.MeshData> sceneMesh = new();
        public List<BakeContextGroup> groups = new();

        public List<Vector4> probePositions = new();
        public float lightProbeRadius;

        public List<LightProbeVolumeData> probeVolumes = new();

        public LightingDataAsset storage;
        public Scene scene;

        public bool reflectionProbesSuperSampling;
        internal bool fourfold;
        internal int probeScale => !reflectionProbesSuperSampling ? 1 : fourfold ? 4 : 2;
        internal bool protectDetail;
        public bool reflectionProbesSpecular;
        public bool bakeReflectionProbes;
        public bool playBakeCompletionSound;
        public string skyboxReflectionPath;

        public string outputDir;
        public LightmapMode lightmapMode;
        public MixedLightMode mixedMode;
        public bool isPreview;

        // skybox material capture, used for the skybox reflection
        public Color[] skyboxPixels;
        // environment lighting source (skybox, gradient or color), used for baking
        public Color[] ambientPixels;

        internal readonly SurfaceAO ao;
        internal readonly bool refineShadows;

        public BakeContext(GlimLightmapper lightmapper, Bindings.GlimConfig config)
        {
            this.lightmapMode = lightmapper.lightmapMode;
            this.reflectionProbesSuperSampling = lightmapper.reflectionProbesSuperSampling;
            this.fourfold = lightmapper.reflectionProbesFourfold;
            this.reflectionProbesSpecular = lightmapper.reflectionProbesSpecular;
            this.isPreview = config.is_preview;
            ao = new SurfaceAO(lightmapper, isPreview);
            refineShadows = !isPreview && lightmapper.refineShadows;
            this.bakeReflectionProbes = lightmapper.bakeReflectionProbes;
            this.playBakeCompletionSound = lightmapper.playBakeCompletionSound;

            this.skyboxPixels = SkyboxCapture.Capture(SceneManager.GetActiveScene());
            this.ambientPixels = SkyboxCapture.CaptureAmbient(this.skyboxPixels);

            var bakerId = GlobalObjectId.GetGlobalObjectIdSlow(lightmapper);
            // Creating the asset reopens the scene. Resolve the baker again afterwards.
            if (!isPreview)
                storage = LightingData.CreateAsset(SceneManager.GetActiveScene(), Bake.Session);
            using var lda = isPreview ? null : new SerializedObject(storage);
            if (lda != null) LightingData.InspectorModeObject.SetValue(lda, InspectorMode.DebugInternal);

            scene = SceneManager.GetActiveScene();
            var rootObjects = scene.GetRootGameObjects().Where(x => x.activeInHierarchy).ToArray();
            lightmapper = (GlimLightmapper)GlobalObjectId.GlobalObjectIdentifierToObjectSlow(bakerId);

            this.outputDir = Path.Combine(Path.GetDirectoryName(scene.path), scene.name).Replace('\\', '/');
            this.skyboxReflectionPath = this.outputDir + "/SkyboxReflection.exr";

            bool builtIn = GraphicsSettings.currentRenderPipeline == null;
            ExportLights(rootObjects, lightmapper, builtIn, lda);

            var globalGroup = lightmapper.group;
            bool temporaryGroup = !globalGroup;
            if (temporaryGroup) globalGroup = ScriptableObject.CreateInstance<GlimLightmapGroup>();
            try
            {
                ExportRenderers(rootObjects, globalGroup, lda, builtIn);
            }
            finally
            {
                if (temporaryGroup) Object.DestroyImmediate(globalGroup);
            }

            ExportTerrain(rootObjects, lda);
            ExportAlphaTextures();
            if (groups.Count == 0)
                throw new InvalidOperationException("No static objects or lightmap groups found.");

            lightProbeRadius = lightmapper.lightProbeRadius;
            if (!isPreview) ExportProbes(lda);
        }

        void ExportProbes(SerializedObject lda)
        {
            var lightProbesRef = lda.FindProperty("m_LightProbes").objectReferenceValue;
            using var probesSo = new SerializedObject(lightProbesRef);
            LightingData.InspectorModeObject.SetValue(probesSo, InspectorMode.DebugInternal);
            var probePositions = probesSo.FindProperty("m_Data").FindPropertyRelative("m_Positions");
            int probesCount = probePositions.arraySize;

            for (int i = 0; i < probesCount; i++)
            {
                var element = probePositions.GetArrayElementAtIndex(i);
                var probe = (Vector4)element.vector3Value;
                probe.w = lightProbeRadius;
                this.probePositions.Add(probe);
            }

            lda.ApplyModifiedPropertiesWithoutUndo();
        }
    }

    public partial class Glim
    {
        public class MeshData
        {
            internal MeshRenderer previewOwner;
            internal Material metalMaterial;
            public Vector3[] vertices;
            public Vector3[] normals;
            public Vector2[] lightmapUVs;
            public Vector2[] mainUVs;
            public Vector4[] tangents;
            public int[] indices;
            public uint groupIndex;
            public bool backfaceGI;
            public bool transparent;
            public bool emissive;
            public bool fixSeams;
            public bool noShadows;

            public Texture alphaTexture;
            public int alphaTextureIndex = -1;
            public bool alphaWrap;
            public bool alphaLinear;
            public bool alphaFrontOnly;
            public bool alphaFade;
            public float cutoff;
            // only with transparent, alpha blended (partial shadows) instead of alpha tested against the cutoff
            public bool alphaBlend;
            public float alphaIntensity = 1.0f;
            // only with alphaBlend, from GlimRendererSettings
            public float transmission;
            public float emissionMultiplier = 1.0f;
            // from GlimRendererSettings
            public bool shadowTerminator = true;
            public byte previewMetaRoughness;
        }

        // UnityStandardMeta.cginc uses SmoothnessToRoughness. A constant
        // correction is valid only when the dielectric specular and gloss
        // are uniform over the entire draw. Keep other META passes untouched.
        static byte StandardMetaRoughness(Material material, MeshRenderer renderer)
        {
            if (!material.shader || material.shader.name != "Standard" ||
                material.GetFloat("_Mode") != 0f || material.GetFloat("_Metallic") != 0f ||
                material.IsKeywordEnabled("_METALLICGLOSSMAP") ||
                material.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A") ||
                renderer.HasPropertyBlock() || material.FindPass("META") < 0)
                return 0;

            float roughness = 1f - Mathf.Clamp01(material.GetFloat("_Glossiness"));
            return (byte)Mathf.RoundToInt(255f * roughness * roughness);
        }

        public static List<MeshData> ExtractMeshData(Renderer[] renderers, uint groupIndex, bool previewStandard = false)
        {
            var result = new List<MeshData>();
            var buffers = new MeshBuffers();
            foreach (var renderer in renderers)
            {
                if (!(renderer is MeshRenderer mr) || !mr) continue;
                var filter = mr.GetComponent<MeshFilter>();
                if (!filter || !filter.sharedMesh) continue;
                var mesh = filter.sharedMesh;
                buffers.Read(mr, mesh);
                var settings = mr.GetComponent<GlimRendererSettings>();
                var materials = mr.sharedMaterials;
                int count = Math.Min(mesh.subMeshCount, materials.Length);
                for (int index = 0; index < count; ++index)
                {
                    var material = materials[index];
                    if (!material) continue;
                    if (mesh.GetTopology(index) != MeshTopology.Triangles)
                    {
                        Debug.LogError($"GameObject {mr.name} Mesh {mesh.name} topology != MeshTopology.Triangles", mr.gameObject);
                        continue;
                    }

                    buffers.Remap(mesh, index, mr.transform);
                    result.Add(buffers.Build(mr, settings, material, groupIndex, previewStandard));
                }
            }
            return result;
        }

        // Reuse scratch space across draws. Each exported submesh owns its final arrays.
        sealed class MeshBuffers
        {
            readonly List<Vector3> vertices = new();
            readonly List<Vector3> normals = new();
            readonly List<Vector2> lightmapUVs = new();
            readonly List<Vector2> mainUVs = new();
            readonly List<Vector4> tangents = new();
            readonly List<int> indices = new();

            readonly List<Vector3> localVertices = new();
            readonly List<Vector3> localNormals = new();
            readonly List<Vector2> localLightmapUvs = new();
            readonly List<Vector2> localMainUvs = new();
            readonly List<Vector4> localTangents = new();
            readonly List<int> localIndices = new();
            readonly Dictionary<int, int> remap = new();
            bool hasTangents;

            internal void Read(MeshRenderer mr, Mesh mesh)
            {
                var transform = mr.transform;
                hasTangents = mesh.HasVertexAttribute(VertexAttribute.Tangent);
                bool hasUV0 = mesh.HasVertexAttribute(VertexAttribute.TexCoord0);
                bool hasUV1 = mesh.HasVertexAttribute(VertexAttribute.TexCoord1);

                mesh.GetVertices(vertices);
                mesh.GetNormals(normals);
                mesh.GetUVs(hasUV1 ? 1 : 0, lightmapUVs);
                mesh.GetUVs(hasUV0 ? 0 : 1, mainUVs);
                if (hasTangents) mesh.GetTangents(tangents);

                var stream = mr.enlightenVertexStream ? mr.enlightenVertexStream : mr.additionalVertexStreams;
                if (stream && stream.HasVertexAttribute(VertexAttribute.TexCoord1))
                    stream.GetUVs(1, lightmapUVs);

                for (int i = 0; i < vertices.Count; i++)
                {
                    vertices[i] = transform.TransformPoint(vertices[i]);
                }

                Matrix4x4 normalMatrix = transform.localToWorldMatrix.inverse.transpose;
                for (int normalIndex = 0; normalIndex < normals.Count; normalIndex++)
                {
                    normals[normalIndex] = normalMatrix.MultiplyVector(normals[normalIndex]).normalized;
                }

                Vector4 scaleOffset = mr.lightmapScaleOffset;
                Vector2 scale = new(scaleOffset.x, scaleOffset.y);
                Vector2 offset = new(scaleOffset.z, scaleOffset.w);
                for (int uvIndex = 0; uvIndex < lightmapUVs.Count; uvIndex++)
                {
                    lightmapUVs[uvIndex] = lightmapUVs[uvIndex] * scale + offset;
                }
            }

            internal void Remap(Mesh mesh, int index, Transform transform)
            {
                var det = transform.localToWorldMatrix.determinant;
                mesh.GetIndices(indices, index);
                if (indices.Count % 3 != 0)
                    throw new InvalidOperationException($"Invalid triangle count on mesh {mesh.name}");
                if (det < 0.0f)
                {
                    for (int j = 0; j < indices.Count; j += 3)
                    {
                        (indices[j + 1], indices[j]) = (indices[j], indices[j + 1]);
                    }
                }

                remap.Clear();
                localVertices.Clear();
                localNormals.Clear();
                localLightmapUvs.Clear();
                localMainUvs.Clear();
                localIndices.Clear();
                localTangents.Clear();
                if (localIndices.Capacity < indices.Count) localIndices.Capacity = indices.Count;

                for (int j = 0; j < indices.Count; j++)
                {
                    int globalIndex = indices[j];

                    if (!remap.TryGetValue(globalIndex, out int localIndex))
                    {
                        localIndex = localVertices.Count;
                        remap[globalIndex] = localIndex;

                        localVertices.Add(vertices[globalIndex]);
                        localNormals.Add(normals[globalIndex]);
                        localLightmapUvs.Add(lightmapUVs[globalIndex]);
                        localMainUvs.Add(mainUVs[globalIndex]);

                        localTangents.Add(hasTangents ? tangents[globalIndex] : Vector4.zero);
                    }

                    localIndices.Add(localIndex);
                }

                if (hasTangents)
                {
                    for (int ti = 0; ti < localTangents.Count; ti++)
                    {
                        Vector3 tangentWS = transform.TransformDirection(
                            new Vector3(localTangents[ti].x, localTangents[ti].y, localTangents[ti].z)
                        ).normalized;

                        localTangents[ti] = new Vector4(
                            tangentWS.x,
                            tangentWS.y,
                            tangentWS.z,
                            localTangents[ti].w * det
                        );
                    }
                }
            }

            internal MeshData Build(MeshRenderer mr, GlimRendererSettings rendererSettings, Material material,
                uint groupIndex, bool previewStandard)
            {
                float transmission = rendererSettings ? Mathf.Clamp01(rendererSettings.transmission) : 0.0f;
                float emissionMultiplier = rendererSettings ? Mathf.Max(0.0f, rendererSettings.emissionMultiplier) : 1.0f;
                var doubleSidedGI = rendererSettings ? rendererSettings.doubleSidedGI : GlimDoubleSidedGI.Material;
                bool shadowTerminator = rendererSettings ? rendererSettings.shadowTerminatorFix : true;
                bool backfaceGI = doubleSidedGI switch
                {
                    GlimDoubleSidedGI.On => true,
                    GlimDoubleSidedGI.Off => false,
                    _ => material.doubleSidedGI,
                };
                bool transparent = MetaTexture.IsMaterialTransparent(material);
                bool emissive = MetaTexture.IsMaterialEmissive(material);
                Texture2D alphaTexture = null;
                bool alphaWrap = false;
                float cutoff = 0.5f;
                bool alphaBlend = false;
                float alphaIntensity = 1.0f;
                if (transparent)
                {
                    alphaTexture = MetaTexture.GetMaterialAlpha(material);
                    alphaBlend = MetaTexture.IsMaterialAlphaBlended(material);
                    cutoff = MetaTexture.GetMaterialCutoff(material);
                    // the shader multiplies the alpha texture with this, for both blend and cutout
                    alphaIntensity = MetaTexture.GetMaterialColorAlpha(material);
                }

                if (alphaTexture != null)
                {
                    MetaTexture.GetMaterialAlbedoScaleOffset(material, out var tiling, out var tilingOffset);
                    for (int j = 0; j < localMainUvs.Count; j++)
                    {
                        localMainUvs[j] = localMainUvs[j] * tiling + tilingOffset;
                    }

                    alphaWrap = alphaTexture.wrapMode != TextureWrapMode.Clamp; // other modes can be supported too if needed
                }

                return new MeshData
                {
                    previewOwner = mr, metalMaterial = material,
                    vertices = localVertices.ToArray(),
                    normals = localNormals.ToArray(),
                    lightmapUVs = localLightmapUvs.ToArray(),
                    mainUVs = localMainUvs.ToArray(),
                    indices = localIndices.ToArray(),
                    tangents = localTangents.ToArray(),
                    groupIndex = groupIndex,
                    backfaceGI = backfaceGI,
                    transparent = transparent,
                    emissive = emissive,
                    fixSeams = mr.stitchLightmapSeams,
                    noShadows = mr.shadowCastingMode == ShadowCastingMode.Off,
                    alphaTexture = alphaTexture,
                    alphaWrap = alphaWrap,
                    alphaLinear = alphaTexture && !alphaBlend && alphaTexture.filterMode != FilterMode.Point,
                    // BIRP Fade uses ordinary source-alpha blending when a
                    // reflection camera sees it, independent of GI tint.
                    alphaFade = alphaBlend && material.shader &&
                        (material.shader.name == "Standard" || material.shader.name == "Standard (Specular setup)") &&
                        material.IsKeywordEnabled("_ALPHABLEND_ON"),
                    alphaFrontOnly = transparent && !alphaBlend &&
                        (material.shader.name == "Standard" || material.GetTag("GlimCameraCull", false, "") == "Back"),
                    cutoff = cutoff,
                    alphaBlend = alphaBlend,
                    alphaIntensity = alphaIntensity,
                    transmission = alphaBlend ? transmission : 0.0f,
                    emissionMultiplier = emissionMultiplier,
                    shadowTerminator = shadowTerminator,
                    previewMetaRoughness = previewStandard && !transparent
                        ? StandardMetaRoughness(material, mr) : (byte)0,
                };
            }
        }
    }
}
