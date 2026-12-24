// Avatar to Minecraft: exports one avatar to a .vrcmc file.
//
// All work happens on a temporary copy of the avatar, which is deleted at the end.
//
// A .vrcmc file is an ordinary zip:
//   manifest.json    name, height, options and counts
//   skeleton.json    every object and bone, plus which one is which human bone
//   meshes.json/.bin geometry, skinning and blendshapes
//   materials.json   every material with all of its shader settings
//   textures.json    texture settings; the pictures are in textures/
//   animator.json    animator controllers, layers, states, blend trees and clips; numbers are in animation.bin
//   menu.json        VRChat parameters and the radial menu
//   face.json        lip sync, blinking and eye settings
//   physics.json     PhysBones, colliders, contacts and constraints
//   icon.png         face picture
// Positions and rotations are kept in Unity's own left-handed, Y-up space. The mod converts them.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AvatarToMinecraft.Exporter
{
    [Serializable]
    internal class ExportOptions
    {
        public string Name = "";
        public string NamedAvatar = "";
        public bool RealHeight = true;
        public float CustomHeight = 1.6f;
        public int MaxTextureSize = 2048;
        public bool Animations = true;
        public bool Physics = true;
        public bool Face = true;
        public bool RunBuildTools = true;
        public bool IncludeNeverShown;
        public bool FacePicture = true;
        public string Folder = "";
    }

    internal class ExportResult
    {
        public string File, Report;
        public long Size;
        public List<string> Warnings;
    }

    internal class AvatarExport
    {
        public const string Extension = ".vrcmc";
        public const int FormatVersion = 1;

        private readonly GameObject source;
        private readonly ExportOptions options;
        private readonly List<string> warnings = new List<string>();

        private GameObject avatar;
        private Component descriptor;
        private SerializedObject descriptorData;
        private Animator animator;
        private PropertyDumper dumper;

        private Transform[] nodes;
        private readonly Dictionary<Transform, int> nodeIndex = new Dictionary<Transform, int>();
        private readonly Dictionary<Component, int> componentIds = new Dictionary<Component, int>();
        private readonly HashSet<string> switchedPaths = new HashSet<string>();

        private readonly Binary meshData = new Binary();
        private readonly List<object> meshNodes = new List<object>();
        private readonly Dictionary<Mesh, int> meshIndex = new Dictionary<Mesh, int>();
        private readonly List<object> rendererNodes = new List<object>();
        private readonly List<object> materialNodes = new List<object>();
        private readonly Dictionary<Material, int> materialIndex = new Dictionary<Material, int>();
        private readonly List<object> textureNodes = new List<object>();
        private readonly Dictionary<Texture, int> textureIndex = new Dictionary<Texture, int>();

        private readonly SortedDictionary<string, int> shaderFamilies = new SortedDictionary<string, int>();
        private readonly SortedSet<string> customShaders = new SortedSet<string>();
        private long triangleCount;
        private int blendShapeCount, parameterCount, menuCount, physBoneCount, skippedRenderers;

        public AvatarExport(GameObject source, ExportOptions options)
        {
            this.source = source;
            this.options = options;
        }

        public static string SafeName(string name)
        {
            string safe = Regex.Replace(name ?? "", @"[^\w\- ]", "_").Trim();
            return safe.Length > 0 ? safe : "Avatar";
        }

        private void Warn(string text)
        {
            if (!warnings.Contains(text)) warnings.Add(text);
        }

        private static void Progress(string text, float amount)
        {
            if (EditorUtility.DisplayCancelableProgressBar("Avatar to Minecraft", text, amount))
                throw new OperationCanceledException();
        }

        // ------------------------------------------------------------------ run

        public ExportResult Run()
        {
            string target = Path.Combine(options.Folder, SafeName(options.Name) + Extension);
            string partial = target + ".part";
            bool toolsRan = false;
            AnimationExport animation = null;
            try
            {
                Progress("Making a temporary copy", 0.02f);
                avatar = Object.Instantiate(source);
                avatar.name = source.name;
                avatar.transform.SetParent(null, false);
                avatar.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                avatar.SetActive(true);

                bool hasTools = AvatarInfo.Components(avatar).Any(c => AvatarInfo.IsBuildTool(c.GetType()));
                if (hasTools && options.RunBuildTools)
                {
                    Progress("Running Modular Avatar and VRCFury", 0.05f);
                    toolsRan = true;
                    BuildTools.Run(avatar, Warn);
                }
                else if (hasTools) Warn("Modular Avatar, VRCFury or similar tools were not run, so anything they add is missing.");
                RemoveEditorOnly();

                descriptor = AvatarInfo.Descriptor(avatar);
                descriptorData = descriptor != null ? new SerializedObject(descriptor) : null;
                animator = avatar.GetComponent<Animator>();
                dumper = new PropertyDumper(Reference);
                nodes = avatar.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < nodes.Length; i++) nodeIndex[nodes[i]] = i;

                using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write))
                using (var zip = new ZipWriter(stream))
                {
                    Progress("Skeleton", 0.15f);
                    zip.Add("skeleton.json", Json.Bytes(Skeleton()));

                    if (options.Animations) FindSwitchedObjects();
                    Meshes();
                    zip.Add("meshes.json", Json.Bytes(new Node { { "meshes", meshNodes }, { "renderers", rendererNodes } }));
                    zip.Add("meshes.bin", meshData.ToArray());

                    if (options.Animations)
                    {
                        Progress("Animations", 0.4f);
                        animation = new AnimationExport(avatar, AddMaterial, dumper, Warn);
                        List<object> controllers = Controllers(animation);
                        animation.Finish();
                        zip.Add("animator.json", Json.Bytes(new Node { { "controllers", controllers }, { "clips", animation.Clips } }));
                        zip.Add("animation.bin", animation.BinaryData);
                        Progress("Menus", 0.5f);
                        zip.Add("menu.json", Json.Bytes(new Node { { "parameters", Parameters() }, { "menu", RootMenu() } }));
                    }

                    if (options.Face) zip.Add("face.json", Json.Bytes(Face()));
                    if (options.Physics)
                    {
                        Progress("PhysBones and constraints", 0.52f);
                        zip.Add("physics.json", Json.Bytes(Physics()));
                    }

                    zip.Add("materials.json", Json.Bytes(new Node { { "materials", materialNodes } }));
                    WriteTextures(zip);
                    zip.Add("textures.json", Json.Bytes(new Node { { "textures", textureNodes } }));

                    if (options.FacePicture)
                    {
                        Progress("Face picture", 0.95f);
                        FacePicture(zip);
                    }

                    int extras = AvatarInfo.Components(avatar).Count(AvatarInfo.IsNotExportedYet);
                    if (extras > 0) Warn(extras + " particles, lights, sounds or similar were left out. They are not supported yet.");

                    zip.Add("manifest.json", Json.Bytes(Manifest(animation)));
                }

                if (File.Exists(target)) File.Delete(target);
                File.Move(partial, target);
                return new ExportResult
                {
                    File = target, Report = WriteReport(target, animation), Size = new FileInfo(target).Length, Warnings = warnings
                };
            }
            finally
            {
                if (animation != null) animation.Dispose();
                if (avatar != null) Object.DestroyImmediate(avatar);
                if (toolsRan)
                {
                    try
                    {
                        BuildTools.CleanUp();
                    }
                    catch (Exception e)
                    {
                        // The export itself is fine; only leftover temporary files remain.
                        Debug.LogWarning("Avatar to Minecraft: a build tool could not clean up its temporary files. " + e.Message);
                    }
                }
                if (File.Exists(partial)) File.Delete(partial);
                EditorUtility.ClearProgressBar();
            }
        }

        private void RemoveEditorOnly()
        {
            // VRChat removes these on upload too.
            foreach (Transform t in avatar.GetComponentsInChildren<Transform>(true))
                if (t != null && t != avatar.transform && t.CompareTag("EditorOnly")) Object.DestroyImmediate(t.gameObject);
        }

        private Node Manifest(AnimationExport animation)
        {
            float eyes = AvatarInfo.EyeHeight(avatar);
            return new Node
            {
                { "format", "vrcmc" },
                { "version", FormatVersion },
                { "name", options.Name },
                { "avatar", source.name },
                { "unity", Application.unityVersion },
                { "colorSpace", PlayerSettings.colorSpace.ToString() },
                { "coordinates", "unity: left-handed, y up, metres" },
                { "eyeHeight", eyes },
                { "height", options.RealHeight ? AvatarInfo.Height(avatar) : options.CustomHeight },
                { "viewPosition", descriptorData != null ? dumper.Named(descriptorData, "ViewPosition") : null },
                { "counts", new Node
                    {
                        { "objects", nodes.Length }, { "meshes", rendererNodes.Count }, { "triangles", triangleCount },
                        { "blendShapes", blendShapeCount }, { "materials", materialNodes.Count }, { "textures", textureNodes.Count },
                        { "layers", animation != null ? animation.LayerCount : 0 }, { "clips", animation != null ? animation.ClipCount : 0 },
                        { "parameters", parameterCount }, { "menuControls", menuCount }, { "physBones", physBoneCount }
                    }
                },
                { "warnings", warnings }
            };
        }

        // ------------------------------------------------------------- skeleton

        private int NodeOf(Transform t)
        {
            return t != null && nodeIndex.TryGetValue(t, out int i) ? i : -1;
        }

        private string PathOf(Transform t)
        {
            return AnimationUtility.CalculateTransformPath(t, avatar.transform);
        }

        private Node Skeleton()
        {
            var human = new Node();
            var tPose = new List<object>();
            if (AvatarInfo.IsHumanoid(animator))
            {
                for (HumanBodyBones b = 0; b < HumanBodyBones.LastBone; b++)
                {
                    Transform t = AvatarInfo.HumanBone(avatar, animator, b);
                    if (t != null) human.Add(b.ToString(), NodeOf(t));
                }

                // The rig's reference T-pose, needed to line the avatar up with a real body in VR.
                var byName = new Dictionary<string, int>();
                foreach (Transform t in nodes)
                    if (!byName.ContainsKey(t.name)) byName[t.name] = NodeOf(t);
                foreach (SkeletonBone b in animator.avatar.humanDescription.skeleton)
                {
                    if (!byName.TryGetValue(b.name, out int node)) continue;
                    tPose.Add(new Node { { "node", node }, { "position", Pack.Of(b.position) }, { "rotation", Pack.Of(b.rotation) } });
                }
            }
            else Warn("The avatar has no Humanoid rig. Minecraft looks for the body bones by their names instead.");

            return new Node
            {
                { "nodes", nodes.Select(t => new Node
                    {
                        { "name", t.name },
                        { "parent", t == avatar.transform ? -1 : NodeOf(t.parent) },
                        { "position", Pack.Of(t.localPosition) },
                        { "rotation", Pack.Of(t.localRotation) },
                        { "scale", Pack.Of(t.localScale) },
                        { "active", t.gameObject.activeSelf }
                    }).ToList()
                },
                { "human", human },
                { "tPose", tPose }
            };
        }

        // --------------------------------------------------------------- meshes

        /// <summary>Finds hidden objects that an animation can turn on, so toggled clothes are exported too.</summary>
        private void FindSwitchedObjects()
        {
            foreach (Playable p in Playables())
            {
                string prefix = p.Root == avatar.transform ? "" : PathOf(p.Root) + "/";
                foreach (AnimationClip clip in p.Controller.animationClips.Where(c => c != null).Distinct())
                    foreach (EditorCurveBinding b in AnimationUtility.GetCurveBindings(clip))
                        if (b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled")
                            switchedPaths.Add((prefix + b.path).TrimEnd('/'));
            }
        }

        private bool CanBeShown(Renderer r)
        {
            if (options.IncludeNeverShown) return true;
            if (!r.enabled && !switchedPaths.Contains(PathOf(r.transform))) return false;
            for (Transform t = r.transform; t != null && t != avatar.transform; t = t.parent)
                if (!t.gameObject.activeSelf && !switchedPaths.Contains(PathOf(t))) return false;
            return true;
        }

        private void Meshes()
        {
            var renderers = avatar.GetComponentsInChildren<Renderer>(true).Where(r => r is SkinnedMeshRenderer || r is MeshRenderer).ToList();
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer r = renderers[i];
                Progress("Mesh: " + r.name, 0.15f + 0.25f * i / renderers.Count);
                Mesh mesh = AvatarInfo.MeshOf(r);
                if (mesh == null) { Warn("\"" + r.name + "\" has no mesh."); continue; }
                if (!CanBeShown(r)) { skippedRenderers++; continue; }

                var skinned = r as SkinnedMeshRenderer;
                Material[] slots = r.sharedMaterials;
                if (slots.Length != mesh.subMeshCount)
                    Warn("\"" + r.name + "\" has " + slots.Length + " material slots but " + mesh.subMeshCount + " mesh parts.");
                if (skinned != null && UsesMissingBone(mesh, skinned.bones))
                    Warn("\"" + r.name + "\" is attached to bones that no longer exist, so part of it may not move.");

                var weights = new List<float>();
                for (int k = 0; skinned != null && k < mesh.blendShapeCount; k++) weights.Add(skinned.GetBlendShapeWeight(k));

                rendererNodes.Add(new Node
                {
                    { "node", NodeOf(r.transform) },
                    { "skinned", skinned != null },
                    { "enabled", r.enabled },
                    { "mesh", AddMesh(mesh) },
                    { "materials", slots.Select(m => m != null ? AddMaterial(m) : -1).ToList() },
                    { "bones", skinned != null ? skinned.bones.Select(NodeOf).ToList() : null },
                    { "rootBone", skinned != null ? NodeOf(skinned.rootBone) : -1 },
                    { "blendShapeWeights", weights },
                    { "castShadows", r.shadowCastingMode != ShadowCastingMode.Off }
                });
                triangleCount += AvatarInfo.Triangles(mesh);
                blendShapeCount += mesh.blendShapeCount;
            }
            if (rendererNodes.Count == 0) throw new InvalidOperationException("There is nothing to export: the avatar has no visible meshes.");
            if (skippedRenderers > 0) Warn(skippedRenderers + " hidden meshes were left out because nothing turns them on.");
        }

        /// <summary>Tools often delete bones that move nothing. Only a missing bone that a vertex follows is a problem.</summary>
        private static bool UsesMissingBone(Mesh mesh, Transform[] bones)
        {
            if (bones.All(b => b != null)) return false;
            bool Missing(int bone, float weight) => weight > 0f && (bone >= bones.Length || bones[bone] == null);
            return mesh.boneWeights.Any(w => Missing(w.boneIndex0, w.weight0) || Missing(w.boneIndex1, w.weight1) ||
                                             Missing(w.boneIndex2, w.weight2) || Missing(w.boneIndex3, w.weight3));
        }

        private int AddMesh(Mesh mesh)
        {
            if (meshIndex.TryGetValue(mesh, out int known)) return known;
            int index = meshIndex[mesh] = meshNodes.Count;
            int count = mesh.vertexCount;

            var uvs = new List<object>();
            for (int channel = 0; channel < 4; channel++)
            {
                var uv = new List<Vector2>();
                mesh.GetUVs(channel, uv);
                uvs.Add(uv.Count == count && count > 0 ? meshData.Put(Pack.Flat(uv.ToArray())) : null);
            }

            Color32[] colors = mesh.colors32;
            Node colorNode = null;
            if (colors.Length > 0)
            {
                var bytes = new byte[colors.Length * 4];
                for (int i = 0; i < colors.Length; i++)
                {
                    bytes[i * 4] = colors[i].r;
                    bytes[i * 4 + 1] = colors[i].g;
                    bytes[i * 4 + 2] = colors[i].b;
                    bytes[i * 4 + 3] = colors[i].a;
                }
                colorNode = meshData.Put(bytes);
            }

            BoneWeight[] weights = mesh.boneWeights;
            Node jointNode = null, weightNode = null;
            if (weights.Length > 0)
            {
                var joints = new ushort[weights.Length * 4];
                var amounts = new float[weights.Length * 4];
                for (int i = 0; i < weights.Length; i++)
                {
                    BoneWeight w = weights[i];
                    joints[i * 4] = (ushort)w.boneIndex0; amounts[i * 4] = w.weight0;
                    joints[i * 4 + 1] = (ushort)w.boneIndex1; amounts[i * 4 + 1] = w.weight1;
                    joints[i * 4 + 2] = (ushort)w.boneIndex2; amounts[i * 4 + 2] = w.weight2;
                    joints[i * 4 + 3] = (ushort)w.boneIndex3; amounts[i * 4 + 3] = w.weight3;
                }
                jointNode = meshData.Put(joints);
                weightNode = meshData.Put(amounts);
            }

            Matrix4x4[] bind = mesh.bindposes;
            var bindFloats = new float[bind.Length * 16];
            for (int i = 0; i < bind.Length; i++)
                for (int k = 0; k < 16; k++) bindFloats[i * 16 + k] = bind[i][k]; // column by column

            var parts = new List<object>();
            for (int i = 0; i < mesh.subMeshCount; i++)
                parts.Add(new Node { { "topology", mesh.GetTopology(i).ToString() }, { "indices", meshData.Put(mesh.GetIndices(i)) } });

            Vector3[] normals = mesh.normals;
            Vector4[] tangents = mesh.tangents;
            meshNodes.Add(new Node
            {
                { "name", mesh.name },
                { "vertices", count },
                { "positions", meshData.Put(Pack.Flat(mesh.vertices)) },
                { "normals", normals.Length > 0 ? meshData.Put(Pack.Flat(normals)) : null },
                { "tangents", tangents.Length > 0 ? meshData.Put(Pack.Flat(tangents)) : null },
                { "uvs", uvs },
                { "colors", colorNode },
                { "joints", jointNode },
                { "weights", weightNode },
                { "bindPoses", meshData.Put(bindFloats) },
                { "parts", parts },
                { "blendShapes", BlendShapes(mesh) }
            });
            return index;
        }

        private List<object> BlendShapes(Mesh mesh)
        {
            var shapes = new List<object>();
            var dv = new Vector3[mesh.vertexCount];
            var dn = new Vector3[mesh.vertexCount];
            var dt = new Vector3[mesh.vertexCount];
            for (int s = 0; s < mesh.blendShapeCount; s++)
            {
                var frames = new List<object>();
                for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                {
                    mesh.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                    // Most shapes move a small part of the mesh, so only the vertices that change are stored.
                    var changed = new List<int>();
                    for (int i = 0; i < dv.Length; i++)
                        if (dv[i].sqrMagnitude > 1e-12f || dn[i].sqrMagnitude > 1e-8f) changed.Add(i);
                    frames.Add(new Node
                    {
                        { "weight", mesh.GetBlendShapeFrameWeight(s, f) },
                        { "vertices", meshData.Put(changed.ToArray()) },
                        { "positions", meshData.Put(Pack.Flat(changed.Select(i => dv[i]).ToArray())) },
                        { "normals", meshData.Put(Pack.Flat(changed.Select(i => dn[i]).ToArray())) }
                    });
                }
                shapes.Add(new Node { { "name", mesh.GetBlendShapeName(s) }, { "frames", frames } });
            }
            return shapes;
        }

        // ------------------------------------------------------------ materials

        private int AddMaterial(Material m)
        {
            if (materialIndex.TryGetValue(m, out int known)) return known;
            int index = materialIndex[m] = materialNodes.Count;
            materialNodes.Add(null); // keeps the numbering right

            string family = AvatarInfo.ShaderFamily(m);
            shaderFamilies.TryGetValue(family, out int n);
            shaderFamilies[family] = n + 1;
            if (family == "Custom") customShaders.Add(m.shader.name);
            if (family == "Missing") Warn("Material \"" + m.name + "\" has a missing shader, so its look is worked out from the settings it still has.");

            bool locked = AvatarInfo.IsLocked(m);
            materialNodes[index] = new Node
            {
                { "name", m.name },
                { "family", family },
                { "shader", m.shader != null ? m.shader.name : "" },
                { "originalShader", m.GetTag("OriginalShader", false, "") },
                { "locked", locked },
                { "renderQueue", m.renderQueue },
                { "renderType", m.GetTag("RenderType", false, "") },
                { "keywords", m.shaderKeywords },
                // Locked Poiyomi shaders have most settings removed and missing ones have none, so read what the material itself saved.
                { "settings", locked || family == "Missing" ? SavedSettings(m) : ShaderSettings(m) }
            };
            return index;
        }

        private Node ShaderSettings(Material m)
        {
            var node = new Node();
            Shader s = m.shader;
            for (int i = 0; i < s.GetPropertyCount(); i++)
            {
                string name = s.GetPropertyName(i);
                switch (s.GetPropertyType(i))
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: node.Add(name, m.GetFloat(name)); break;
                    case ShaderPropertyType.Int: node.Add(name, m.GetInteger(name)); break;
                    case ShaderPropertyType.Color: node.Add(name, Pack.Of(m.GetColor(name))); break;
                    case ShaderPropertyType.Vector: node.Add(name, Pack.Of(m.GetVector(name))); break;
                    case ShaderPropertyType.Texture:
                        Texture t = m.GetTexture(name);
                        bool normal = (s.GetPropertyFlags(i) & ShaderPropertyFlags.Normal) != 0;
                        if (t != null) node.Add(name, TextureSlot(t, m.GetTextureScale(name), m.GetTextureOffset(name), normal));
                        break;
                }
            }
            return node;
        }

        private Node SavedSettings(Material m)
        {
            var node = new Node();
            var so = new SerializedObject(m);
            foreach (string group in new[] { "m_TexEnvs", "m_Ints", "m_Floats", "m_Colors" })
            {
                SerializedProperty list = so.FindProperty("m_SavedProperties." + group);
                if (list == null || !list.isArray) continue;
                for (int i = 0; i < list.arraySize; i++)
                {
                    SerializedProperty pair = list.GetArrayElementAtIndex(i);
                    string name = pair.FindPropertyRelative("first").stringValue;
                    SerializedProperty value = pair.FindPropertyRelative("second");
                    if (group == "m_Ints") node.Add(name, value.intValue);
                    else if (group == "m_Floats") node.Add(name, value.floatValue);
                    else if (group == "m_Colors") node.Add(name, Pack.Of(value.colorValue));
                    else
                    {
                        var t = value.FindPropertyRelative("m_Texture").objectReferenceValue as Texture;
                        bool normal = Regex.IsMatch(name, "bump|normal", RegexOptions.IgnoreCase);
                        if (t != null)
                            node.Add(name, TextureSlot(t, value.FindPropertyRelative("m_Scale").vector2Value,
                                value.FindPropertyRelative("m_Offset").vector2Value, normal));
                    }
                }
            }
            return node;
        }

        private Node TextureSlot(Texture t, Vector2 scale, Vector2 offset, bool normal)
        {
            return new Node { { "texture", AddTexture(t, normal, options.MaxTextureSize) }, { "tiling", Pack.Of(scale) }, { "offset", Pack.Of(offset) } };
        }

        // ------------------------------------------------------------- textures

        private class PendingTexture
        {
            public Texture2D Texture;
            public Node Node;
            public string File;
            public bool Normal;
            public int MaxSize;
        }

        private readonly List<PendingTexture> pendingTextures = new List<PendingTexture>();

        private int AddTexture(Texture t, bool usedAsNormal, int maxSize)
        {
            if (textureIndex.TryGetValue(t, out int known)) return known;
            int index = textureIndex[t] = textureNodes.Count;
            var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(t)) as TextureImporter;
            bool normal = importer != null ? importer.textureType == TextureImporterType.NormalMap : usedAsNormal;
            bool srgb = !normal && GraphicsFormatUtility.IsSRGBFormat(t.graphicsFormat);
            var flat = t as Texture2D;
            string file = flat != null ? "textures/" + index + ".png" : null;

            var node = new Node
            {
                { "name", t.name }, { "file", file }, { "kind", t.dimension.ToString() },
                { "sRGB", srgb }, { "normalMap", normal },
                { "wrapU", t.wrapModeU.ToString() }, { "wrapV", t.wrapModeV.ToString() },
                { "filter", t.filterMode.ToString() }, { "mipmaps", t.mipmapCount > 1 }
            };
            textureNodes.Add(node);
            if (flat != null) pendingTextures.Add(new PendingTexture { Texture = flat, Node = node, File = file, Normal = normal, MaxSize = maxSize });
            else Warn("Texture \"" + t.name + "\" is a " + t.dimension + " texture, which is not exported yet.");
            return index;
        }

        private void WriteTextures(ZipWriter zip)
        {
            for (int i = 0; i < pendingTextures.Count; i++)
            {
                PendingTexture p = pendingTextures[i];
                Progress("Texture: " + p.Texture.name, 0.55f + 0.4f * i / pendingTextures.Count);
                float shrink = Mathf.Min(1f, (float)p.MaxSize / Mathf.Max(p.Texture.width, p.Texture.height));
                int width = Mathf.Max(1, Mathf.RoundToInt(p.Texture.width * shrink));
                int height = Mathf.Max(1, Mathf.RoundToInt(p.Texture.height * shrink));
                p.Node.Add("width", width);
                p.Node.Add("height", height);
                LoadFullSize(p.Texture);
                zip.Add(p.File, EncodePng(p.Texture, width, height, p.Normal), false); // PNG is already compressed
                if (p.Texture.streamingMipmaps) p.Texture.ClearRequestedMipmapLevel();
            }
        }

        /// <summary>With texture streaming on, Unity may only have a small version of a texture loaded.</summary>
        private void LoadFullSize(Texture2D texture)
        {
            if (!texture.streamingMipmaps || texture.loadedMipmapLevel == 0) return;
            texture.requestedMipmapLevel = 0;
            for (int i = 0; i < 400 && !texture.IsRequestedMipmapLevelLoaded(); i++) System.Threading.Thread.Sleep(5);
            if (!texture.IsRequestedMipmapLevelLoaded())
                Warn("Texture \"" + texture.name + "\" may be blurry, because Unity did not load it at full size.");
        }

        private static byte[] EncodePng(Texture2D texture, int width, int height, bool normal)
        {
            // Drawing the texture on the graphics card works for every compressed format, readable or not.
            bool srgb = !normal && GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat);
            RenderTexture target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            RenderTexture before = RenderTexture.active;
            var copy = new Texture2D(width, height, TextureFormat.RGBA32, false, !srgb);
            try
            {
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                copy.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                if (normal) UnpackNormals(copy);
                return copy.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(target);
                Object.DestroyImmediate(copy);
            }
        }

        private static void UnpackNormals(Texture2D texture)
        {
            // Unity stores normal maps with X in either red or alpha. This turns them back into ordinary RGB ones.
            Color32[] pixels = texture.GetPixels32();
            for (int i = 0; i < pixels.Length; i++)
            {
                float x = pixels[i].r / 255f * (pixels[i].a / 255f) * 2f - 1f;
                float y = pixels[i].g / 255f * 2f - 1f;
                float z = Mathf.Sqrt(Mathf.Clamp01(1f - x * x - y * y));
                pixels[i] = new Color32((byte)Mathf.RoundToInt((x * 0.5f + 0.5f) * 255f), pixels[i].g,
                    (byte)Mathf.RoundToInt((z * 0.5f + 0.5f) * 255f), 255);
            }
            texture.SetPixels32(pixels);
        }

        // ----------------------------------------------------------- animations

        private class Playable
        {
            public string Slot;
            public Transform Root;
            public RuntimeAnimatorController Controller;
            public AvatarMask Mask;
        }

        private static readonly Dictionary<int, string> LayerTypes = new Dictionary<int, string>
        {
            { 0, "Base" }, { 2, "Additive" }, { 3, "Gesture" }, { 4, "Action" }, { 5, "FX" }, { 6, "Sitting" }, { 7, "TPose" }, { 8, "IKPose" }
        };

        private List<Playable> Playables()
        {
            var list = new List<Playable>();
            foreach (string name in new[] { "baseAnimationLayers", "specialAnimationLayers" })
            {
                SerializedProperty array = descriptorData != null ? descriptorData.FindProperty(name) : null;
                for (int i = 0; array != null && i < array.arraySize; i++)
                {
                    SerializedProperty e = array.GetArrayElementAtIndex(i);
                    var controller = e.FindPropertyRelative("animatorController").objectReferenceValue as RuntimeAnimatorController;
                    if (e.FindPropertyRelative("isDefault").boolValue || controller == null) continue; // the mod has its own defaults
                    int type = e.FindPropertyRelative("type").intValue;
                    list.Add(new Playable
                    {
                        Slot = LayerTypes.TryGetValue(type, out string slot) ? slot : "Type " + type, Root = avatar.transform,
                        Controller = controller, Mask = e.FindPropertyRelative("mask").objectReferenceValue as AvatarMask
                    });
                }
            }
            foreach (Animator a in avatar.GetComponentsInChildren<Animator>(true))
            {
                // VRChat ignores the controller on the avatar's own Animator.
                if (a.transform == avatar.transform || a.runtimeAnimatorController == null) continue;
                list.Add(new Playable { Slot = "Object", Root = a.transform, Controller = a.runtimeAnimatorController });
            }
            return list;
        }

        private List<object> Controllers(AnimationExport animation)
        {
            var result = new List<object>();
            foreach (Playable p in Playables())
            {
                Progress("Animations: " + p.Controller.name, 0.42f);
                Node node = animation.Controller(p.Slot, NodeOf(p.Root), p.Controller, p.Mask);
                if (node != null) result.Add(node);
            }
            return result;
        }

        private List<object> Parameters()
        {
            var result = new List<object>();
            SerializedProperty reference = descriptorData != null ? descriptorData.FindProperty("expressionParameters") : null;
            Object asset = reference != null ? reference.objectReferenceValue : null;
            if (asset == null) return result;
            SerializedProperty list = new SerializedObject(asset).FindProperty("parameters");
            for (int i = 0; list != null && i < list.arraySize; i++)
            {
                SerializedProperty p = list.GetArrayElementAtIndex(i);
                string name = p.FindPropertyRelative("name").stringValue;
                if (string.IsNullOrEmpty(name)) continue;
                int type = p.FindPropertyRelative("valueType").intValue;
                SerializedProperty synced = p.FindPropertyRelative("networkSynced");
                result.Add(new Node
                {
                    { "name", name }, { "type", type == 0 ? "Int" : type == 1 ? "Float" : "Bool" },
                    { "default", p.FindPropertyRelative("defaultValue").floatValue },
                    { "saved", p.FindPropertyRelative("saved").boolValue }, { "synced", synced == null || synced.boolValue }
                });
            }
            parameterCount = result.Count;
            return result;
        }

        private static readonly Dictionary<int, string> ControlTypes = new Dictionary<int, string>
        {
            { 101, "Button" }, { 102, "Toggle" }, { 103, "SubMenu" }, { 201, "TwoAxis" }, { 202, "FourAxis" }, { 203, "Radial" }
        };

        // Menus are stored as a flat list, because sub-menus can link back to each other.
        private object RootMenu()
        {
            SerializedProperty reference = descriptorData != null ? descriptorData.FindProperty("expressionsMenu") : null;
            Object root = reference != null ? reference.objectReferenceValue : null;
            if (root == null) return null;
            var order = new List<Object> { root };
            var pages = new List<object>();
            for (int i = 0; i < order.Count; i++) pages.Add(MenuPage(order[i], order));
            return pages;
        }

        private Node MenuPage(Object menu, List<Object> order)
        {
            var controls = new List<object>();
            SerializedProperty list = new SerializedObject(menu).FindProperty("controls");
            for (int i = 0; list != null && i < list.arraySize; i++)
            {
                SerializedProperty c = list.GetArrayElementAtIndex(i);
                menuCount++;
                int type = c.FindPropertyRelative("type").intValue;
                int subPage = -1;
                Object sub = c.FindPropertyRelative("subMenu").objectReferenceValue;
                if (type == 103 && sub != null)
                {
                    subPage = order.IndexOf(sub);
                    if (subPage < 0)
                    {
                        subPage = order.Count;
                        order.Add(sub);
                    }
                }

                var subParameters = new List<object>();
                SerializedProperty subs = c.FindPropertyRelative("subParameters");
                for (int k = 0; subs != null && k < subs.arraySize; k++)
                    subParameters.Add(subs.GetArrayElementAtIndex(k).FindPropertyRelative("name").stringValue);

                var labels = new List<object>();
                SerializedProperty labelList = c.FindPropertyRelative("labels");
                for (int k = 0; labelList != null && k < labelList.arraySize; k++)
                {
                    SerializedProperty label = labelList.GetArrayElementAtIndex(k);
                    labels.Add(new Node
                    {
                        { "name", label.FindPropertyRelative("name").stringValue },
                        { "icon", Icon(label.FindPropertyRelative("icon")) }
                    });
                }

                controls.Add(new Node
                {
                    { "name", c.FindPropertyRelative("name").stringValue },
                    { "type", ControlTypes.TryGetValue(type, out string typeName) ? typeName : "Type " + type },
                    { "parameter", c.FindPropertyRelative("parameter.name")?.stringValue },
                    { "value", c.FindPropertyRelative("value").floatValue },
                    { "subParameters", subParameters },
                    { "labels", labels },
                    { "icon", Icon(c.FindPropertyRelative("icon")) },
                    { "page", subPage }
                });
            }
            return new Node { { "name", menu.name }, { "controls", controls } };
        }

        private int Icon(SerializedProperty p)
        {
            var icon = p != null ? p.objectReferenceValue as Texture : null;
            return icon != null ? AddTexture(icon, false, 256) : -1;
        }

        // ----------------------------------------------------- face and physics

        private Node Face()
        {
            if (descriptorData == null) return new Node();
            var node = new Node();
            foreach (string name in new[]
                     {
                         "lipSync", "VisemeSkinnedMesh", "VisemeBlendShapes", "MouthOpenBlendShapeName", "lipSyncJawBone",
                         "lipSyncJawClosed", "lipSyncJawOpen", "enableEyeLook", "customEyeLookSettings"
                     })
                node.Add(name, dumper.Named(descriptorData, name));
            return node;
        }

        private Node Physics()
        {
            var all = AvatarInfo.Components(avatar).ToList();
            var groups = new Node();
            void Group(string name, Func<Component, bool> match, List<KeyValuePair<string, List<Component>>> into) =>
                into.Add(new KeyValuePair<string, List<Component>>(name, all.Where(match).ToList()));

            var lists = new List<KeyValuePair<string, List<Component>>>();
            Group("physBones", c => IsVrc(c, "VRCPhysBone"), lists);
            Group("colliders", c => IsVrc(c, "VRCPhysBoneCollider"), lists);
            Group("contacts", c => AvatarInfo.IsVrc(c.GetType()) && c.GetType().Name.Contains("Contact"), lists);
            Group("constraints", c => c is UnityEngine.Animations.IConstraint ||
                                      (AvatarInfo.IsVrc(c.GetType()) && c.GetType().Name.Contains("Constraint")), lists);
            Group("headChops", c => IsVrc(c, "VRCHeadChop"), lists);

            // Number everything first, so PhysBones can point at their colliders.
            foreach (var g in lists)
                foreach (Component c in g.Value) componentIds[c] = componentIds.Count;
            foreach (var g in lists)
            {
                groups.Add(g.Key, g.Value.Select(c => new Node
                {
                    { "id", componentIds[c] }, { "type", c.GetType().Name }, { "node", NodeOf(c.transform) },
                    { "enabled", !(c is Behaviour b) || b.enabled }, { "settings", dumper.All(c) }
                }).ToList());
            }
            physBoneCount = lists[0].Value.Count;
            return groups;
        }

        private static bool IsVrc(Component c, string name)
        {
            return c.GetType().Name == name && AvatarInfo.IsVrc(c.GetType());
        }

        /// <summary>How links to other objects are written inside dumped settings.</summary>
        private object Reference(Object o)
        {
            if (o == null) return null;
            Transform t = o is GameObject go ? go.transform : o is Component c ? c.transform : null;
            if (t == null) return new Node { { "asset", o.name } };
            var node = new Node { { "node", NodeOf(t) } };
            if (o is Component component && componentIds.TryGetValue(component, out int id)) node.Add("id", id);
            return node;
        }

        // --------------------------------------------------------- face picture

        private void FacePicture(ZipWriter zip)
        {
            float eyes = AvatarInfo.EyeHeight(avatar);
            if (eyes <= 0f) { Warn("No face picture was made because the eye height is unknown."); return; }

            const int layer = 31; // only the temporary copy is on this layer, so nothing else gets into the picture
            const int size = 256;
            foreach (Transform t in avatar.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;

            var cameraObject = new GameObject("Avatar picture camera") { hideFlags = HideFlags.HideAndDontSave };
            var lightObject = new GameObject("Avatar picture light") { hideFlags = HideFlags.HideAndDontSave };
            RenderTexture target = RenderTexture.GetTemporary(size, size, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture before = RenderTexture.active;
            var picture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.cullingMask = 1 << layer;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.fieldOfView = 30f;
                camera.nearClipPlane = 0.01f;
                camera.targetTexture = target;
                camera.transform.position = new Vector3(0f, eyes, eyes * 0.6f);
                camera.transform.rotation = Quaternion.Euler(0f, 180f, 0f);

                var light = lightObject.AddComponent<Light>();
                light.type = LightType.Directional;
                light.cullingMask = 1 << layer;
                light.transform.rotation = Quaternion.Euler(20f, 160f, 0f);

                camera.Render();
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                zip.Add("icon.png", picture.EncodeToPNG(), false);
                camera.targetTexture = null;
            }
            finally
            {
                RenderTexture.active = before;
                Object.DestroyImmediate(cameraObject);
                Object.DestroyImmediate(lightObject);
                Object.DestroyImmediate(picture);
                RenderTexture.ReleaseTemporary(target);
            }
        }

        // --------------------------------------------------------------- report

        private string WriteReport(string target, AnimationExport animation)
        {
            var r = new StringBuilder();
            r.AppendLine("# Export report: " + options.Name);
            r.AppendLine();
            r.AppendLine("- Avatar: " + source.name);
            r.AppendLine("- Unity: " + Application.unityVersion + ", " + PlayerSettings.colorSpace + " colour");
            r.AppendLine("- File size: " + (new FileInfo(target).Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB");
            r.AppendLine("- Eye height: " + AvatarInfo.EyeHeight(avatar).ToString("0.000", CultureInfo.InvariantCulture) + " m");
            r.AppendLine("- Objects and bones: " + nodes.Length);
            r.AppendLine("- Meshes: " + rendererNodes.Count + ", " + AvatarInfo.Count(triangleCount) + " triangles, " + blendShapeCount + " blendshapes");
            r.AppendLine("- Materials: " + materialNodes.Count + " (" + string.Join(", ", shaderFamilies.Select(f => f.Key + " " + f.Value)) + ")");
            if (customShaders.Count > 0) r.AppendLine("- Custom shaders: " + string.Join(", ", customShaders));
            r.AppendLine("- Textures: " + textureNodes.Count);
            if (animation != null)
            {
                r.AppendLine("- Animator: " + animation.LayerCount + " layers, " + animation.StateCount + " states, " + animation.ClipCount + " clips");
                r.AppendLine("- Menu: " + menuCount + " controls, " + parameterCount + " parameters");
            }
            r.AppendLine("- PhysBones: " + physBoneCount);
            r.AppendLine();
            r.AppendLine("## Warnings");
            r.AppendLine();
            if (warnings.Count == 0) r.AppendLine("None.");
            foreach (string w in warnings) r.AppendLine("- " + w);

            string path = Path.ChangeExtension(target, null) + " export report.md";
            File.WriteAllText(path, r.ToString(), new UTF8Encoding(false));
            return path;
        }
    }
}
