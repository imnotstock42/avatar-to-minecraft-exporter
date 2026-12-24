// Avatar to Minecraft: exports animator controllers, blend trees and animation clips.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AvatarToMinecraft.Exporter
{
    internal class AnimationExport
    {
        private readonly GameObject avatar;
        private readonly Func<Material, int> addMaterial;
        private readonly PropertyDumper dumper;
        private readonly Action<string> warn;

        private readonly Binary data = new Binary();
        private readonly List<object> clipNodes = new List<object>();
        private readonly Dictionary<AnimationClip, int> clipIndex = new Dictionary<AnimationClip, int>();
        private readonly Dictionary<Object, int> ids = new Dictionary<Object, int>();
        private Dictionary<AnimationClip, AnimationClip> replacements = new Dictionary<AnimationClip, AnimationClip>();
        private PoseBaker baker;

        public int LayerCount { get; private set; }
        public int StateCount { get; private set; }
        public int ClipCount { get { return clipNodes.Count; } }

        public AnimationExport(GameObject avatar, Func<Material, int> addMaterial, PropertyDumper dumper, Action<string> warn)
        {
            this.avatar = avatar;
            this.addMaterial = addMaterial;
            this.dumper = dumper;
            this.warn = warn;
        }

        public byte[] BinaryData { get { return data.ToArray(); } }
        public List<object> Clips { get { return clipNodes; } }

        // ---------------------------------------------------------- controllers

        public Node Controller(string slot, int rootNode, RuntimeAnimatorController source, AvatarMask mask)
        {
            replacements = new Dictionary<AnimationClip, AnimationClip>();
            RuntimeAnimatorController runtime = source;
            for (int guard = 0; runtime is AnimatorOverrideController over && guard < 16; guard++)
            {
                var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                over.GetOverrides(pairs);
                foreach (var p in pairs)
                    if (p.Key != null && p.Value != null && !replacements.ContainsKey(p.Key)) replacements[p.Key] = p.Value;
                runtime = over.runtimeAnimatorController;
            }

            var controller = runtime as AnimatorController;
            if (controller == null)
            {
                warn("Could not read the animator \"" + source.name + "\" (" + slot + ").");
                return null;
            }

            var layers = new List<object>();
            AnimatorControllerLayer[] sourceLayers = controller.layers; // Unity makes a new copy on every read
            for (int i = 0; i < sourceLayers.Length; i++)
            {
                AnimatorControllerLayer layer = sourceLayers[i];
                LayerCount++;
                if (layer.syncedLayerIndex >= 0)
                    warn("Layer \"" + layer.name + "\" copies another layer (synced). Its own replacement animations are not exported yet.");
                layers.Add(new Node
                {
                    { "name", layer.name },
                    { "weight", i == 0 ? 1f : layer.defaultWeight },
                    { "blending", layer.blendingMode.ToString() },
                    { "mask", Mask(layer.avatarMask) },
                    { "ikPass", layer.iKPass },
                    { "syncedLayer", layer.syncedLayerIndex },
                    { "machine", layer.syncedLayerIndex < 0 && layer.stateMachine != null ? Machine(layer.stateMachine, 0) : null }
                });
            }

            return new Node
            {
                { "slot", slot },
                { "name", source.name },
                { "rootNode", rootNode },
                { "mask", Mask(mask) },
                { "parameters", controller.parameters.Select(Parameter).ToList() },
                { "layers", layers }
            };
        }

        private static Node Parameter(AnimatorControllerParameter p)
        {
            object start = p.type == AnimatorControllerParameterType.Float ? p.defaultFloat
                : p.type == AnimatorControllerParameterType.Int ? (object)p.defaultInt : p.defaultBool;
            return new Node { { "name", p.name }, { "type", p.type.ToString() }, { "default", start } };
        }

        private static Node Mask(AvatarMask mask)
        {
            if (mask == null) return null;
            var body = new Node();
            for (int i = 0; i < (int)AvatarMaskBodyPart.LastBodyPart; i++)
                body.Add(((AvatarMaskBodyPart)i).ToString(), mask.GetHumanoidBodyPartActive((AvatarMaskBodyPart)i));
            var paths = new List<object>();
            for (int i = 0; i < mask.transformCount; i++)
                paths.Add(new Node { { "path", mask.GetTransformPath(i) }, { "active", mask.GetTransformActive(i) } });
            return new Node { { "name", mask.name }, { "body", body }, { "transforms", paths } };
        }

        private int Id(Object o)
        {
            if (!ids.TryGetValue(o, out int id)) ids[o] = id = ids.Count;
            return id;
        }

        private Node Machine(AnimatorStateMachine machine, int depth)
        {
            if (depth > 32) throw new InvalidOperationException("Animator state machines are nested too deeply.");
            var children = new List<object>();
            foreach (ChildAnimatorStateMachine child in machine.stateMachines)
            {
                Node node = Machine(child.stateMachine, depth + 1);
                node.Add("transitionsOut", machine.GetStateMachineTransitions(child.stateMachine).Select(Transition).ToList());
                children.Add(node);
            }
            return new Node
            {
                { "id", Id(machine) },
                { "name", machine.name },
                { "defaultState", machine.defaultState != null ? (object)Id(machine.defaultState) : null },
                { "states", machine.states.Where(s => s.state != null).Select(s => State(s.state)).ToList() },
                { "machines", children },
                { "anyState", machine.anyStateTransitions.Select(StateTransition).ToList() },
                { "entry", machine.entryTransitions.Select(Transition).ToList() },
                { "behaviours", Behaviours(machine.behaviours) }
            };
        }

        private Node State(AnimatorState s)
        {
            StateCount++;
            return new Node
            {
                { "id", Id(s) },
                { "name", s.name },
                { "motion", MotionNode(s.motion, 0) },
                { "speed", s.speed },
                { "speedParameter", s.speedParameterActive ? s.speedParameter : null },
                { "timeParameter", s.timeParameterActive ? s.timeParameter : null },
                { "mirror", s.mirror },
                { "mirrorParameter", s.mirrorParameterActive ? s.mirrorParameter : null },
                { "cycleOffset", s.cycleOffset },
                { "cycleOffsetParameter", s.cycleOffsetParameterActive ? s.cycleOffsetParameter : null },
                { "writeDefaults", s.writeDefaultValues },
                { "transitions", s.transitions.Select(StateTransition).ToList() },
                { "behaviours", Behaviours(s.behaviours) }
            };
        }

        private Node Transition(AnimatorTransitionBase t)
        {
            return new Node
            {
                { "toState", t.destinationState != null ? (object)Id(t.destinationState) : null },
                { "toMachine", t.destinationStateMachine != null ? (object)Id(t.destinationStateMachine) : null },
                { "exit", t.isExit },
                { "mute", t.mute },
                { "solo", t.solo },
                { "conditions", t.conditions.Select(c => new Node
                    {
                        { "parameter", c.parameter }, { "mode", c.mode.ToString() }, { "threshold", c.threshold }
                    }).ToList()
                }
            };
        }

        private Node StateTransition(AnimatorStateTransition t)
        {
            Node node = Transition(t);
            node.Add("duration", t.duration);
            node.Add("fixedDuration", t.hasFixedDuration);
            node.Add("offset", t.offset);
            node.Add("exitTime", t.hasExitTime ? (object)t.exitTime : null);
            node.Add("interruption", t.interruptionSource.ToString());
            node.Add("orderedInterruption", t.orderedInterruption);
            node.Add("canTransitionToSelf", t.canTransitionToSelf);
            return node;
        }

        private List<object> Behaviours(StateMachineBehaviour[] list)
        {
            return list.Where(b => b != null)
                .Select(b => (object)new Node { { "type", b.GetType().Name }, { "settings", dumper.All(b) } }).ToList();
        }

        private Node MotionNode(Motion motion, int depth)
        {
            if (motion is AnimationClip clip) return new Node { { "clip", AddClip(clip) } };
            if (!(motion is BlendTree tree)) return null;
            if (depth > 32) throw new InvalidOperationException("Blend trees are nested too deeply.");

            SerializedProperty normalized = new SerializedObject(tree).FindProperty("m_NormalizedBlendValues");
            return new Node
            {
                { "tree", tree.blendType.ToString() },
                { "name", tree.name },
                { "parameterX", tree.blendParameter },
                { "parameterY", tree.blendParameterY },
                { "normalized", normalized != null && normalized.boolValue },
                { "children", tree.children.Select(c => new Node
                    {
                        { "motion", MotionNode(c.motion, depth + 1) },
                        { "threshold", c.threshold },
                        { "position", Pack.Of(c.position) },
                        { "timeScale", c.timeScale },
                        { "cycleOffset", c.cycleOffset },
                        { "mirror", c.mirror },
                        { "weightParameter", c.directBlendParameter }
                    }).ToList()
                }
            };
        }

        // ---------------------------------------------------------------- clips

        private int AddClip(AnimationClip clip)
        {
            if (replacements.TryGetValue(clip, out AnimationClip replacement)) clip = replacement;
            if (clipIndex.TryGetValue(clip, out int known)) return known;
            int index = clipNodes.Count;
            clipIndex[clip] = index;
            clipNodes.Add(null); // keeps the numbering right while this clip is read

            var curves = new List<object>();
            var muscles = new List<string>();
            foreach (EditorCurveBinding b in AnimationUtility.GetCurveBindings(clip))
            {
                if (b.type == typeof(Animator) && Muscles.IsBodyCurve(b.propertyName))
                {
                    muscles.Add(b.propertyName);
                    continue;
                }
                AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, b);
                if (curve == null) continue;
                Keyframe[] keys = curve.keys;
                bool weighted = keys.Any(k => k.weightedMode != WeightedMode.None);
                curves.Add(new Node
                {
                    { "path", b.path },
                    { "type", b.type != null ? b.type.Name : null },
                    { "property", b.propertyName },
                    { "before", curve.preWrapMode.ToString() },
                    { "after", curve.postWrapMode.ToString() },
                    // 4 numbers per key: time, value, slope in, slope out. Weighted curves add mode, weight in, weight out.
                    { "stride", weighted ? 7 : 4 },
                    { "keys", data.Put(Flatten(keys, weighted)) }
                });
            }

            var swaps = new List<object>();
            foreach (EditorCurveBinding b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, b) ?? new ObjectReferenceKeyframe[0];
                bool material = keys.Any(k => k.value is Material);
                if (!material) warn("Clip \"" + clip.name + "\" swaps something other than a material (" + b.propertyName + "). It is not exported yet.");
                else
                {
                    swaps.Add(new Node
                    {
                        { "path", b.path }, { "type", b.type != null ? b.type.Name : null }, { "property", b.propertyName },
                        { "keys", keys.Select(k => new Node
                            {
                                { "time", k.time }, { "material", k.value is Material m ? addMaterial(m) : -1 }
                            }).ToList()
                        }
                    });
                }
            }

            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            clipNodes[index] = new Node
            {
                { "name", clip.name },
                { "length", clip.length },
                { "frameRate", clip.frameRate },
                { "loop", settings.loopTime },
                { "cycleOffset", settings.cycleOffset },
                { "mirror", settings.mirror },
                { "curves", curves },
                { "materialSwaps", swaps },
                { "body", muscles.Count > 0 ? Bake(clip, muscles) : null }
            };
            return index;
        }

        private static float[] Flatten(Keyframe[] keys, bool weighted)
        {
            int stride = weighted ? 7 : 4;
            var a = new float[keys.Length * stride];
            for (int i = 0; i < keys.Length; i++)
            {
                int o = i * stride;
                a[o] = keys[i].time;
                a[o + 1] = keys[i].value;
                a[o + 2] = keys[i].inTangent;
                a[o + 3] = keys[i].outTangent;
                if (!weighted) continue;
                a[o + 4] = (int)keys[i].weightedMode;
                a[o + 5] = keys[i].inWeight;
                a[o + 6] = keys[i].outWeight;
            }
            return a;
        }

        // Unity's humanoid "muscle" system has no equivalent in Minecraft, so body animation becomes bone rotations.
        private Node Bake(AnimationClip clip, List<string> muscles)
        {
            if (baker == null) baker = new PoseBaker(avatar);
            if (!baker.Ready) return null;
            return baker.Bake(clip, muscles, data);
        }

        public void Finish()
        {
            if (baker == null) return;
            if (!baker.Ready) warn("Body animations were skipped because the avatar has no Humanoid rig.");
            else if (baker.Baked > 0 && !baker.AnyMovement)
                warn("Every body animation came out as the resting pose. Unity may not have played them, so please report this.");
        }

        public void Dispose()
        {
            if (baker != null) baker.Dispose();
        }
    }

    internal static class Muscles
    {
        private static readonly Dictionary<string, HumanBodyBones> BoneOf = Build();
        private static readonly string[] Goals = { "RootT.", "RootQ.", "MotionT.", "MotionQ.", "LeftFootT.", "LeftFootQ.", "RightFootT.", "RightFootQ.", "LeftHandT.", "LeftHandQ.", "RightHandT.", "RightHandQ." };

        private static Dictionary<string, HumanBodyBones> Build()
        {
            var map = new Dictionary<string, HumanBodyBones>();
            for (int bone = 0; bone < HumanTrait.BoneCount; bone++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    int muscle = HumanTrait.MuscleFromBone(bone, axis);
                    if (muscle >= 0) map[CurveName(HumanTrait.MuscleName[muscle])] = (HumanBodyBones)bone;
                }
            }
            return map;
        }

        /// <summary>Clips store finger muscles under a different name: "Left Index 1 Stretched" is "LeftHand.Index.1 Stretched".</summary>
        internal static string CurveName(string muscle)
        {
            foreach (string side in new[] { "Left", "Right" })
                foreach (string finger in new[] { "Thumb", "Index", "Middle", "Ring", "Little" })
                {
                    string start = side + " " + finger + " ";
                    if (muscle.StartsWith(start, StringComparison.Ordinal))
                        return side + "Hand." + finger + "." + muscle.Substring(start.Length);
                }
            return muscle;
        }

        public static bool IsBodyCurve(string property)
        {
            return BoneOf.ContainsKey(property) || Goals.Any(g => property.StartsWith(g, StringComparison.Ordinal));
        }

        public static HashSet<HumanBodyBones> Bones(IEnumerable<string> properties)
        {
            var bones = new HashSet<HumanBodyBones>();
            foreach (string p in properties)
            {
                if (BoneOf.TryGetValue(p, out HumanBodyBones bone)) bones.Add(bone);
                else if (p.StartsWith("RootT.", StringComparison.Ordinal) || p.StartsWith("RootQ.", StringComparison.Ordinal))
                    bones.Add(HumanBodyBones.Hips);
            }
            return bones;
        }
    }

    /// <summary>Plays humanoid clips on a bare copy of the skeleton and records how each bone turns.</summary>
    internal class PoseBaker : IDisposable
    {
        private readonly GameObject root;
        private readonly Transform[] all;
        private readonly Vector3[] restPosition;
        private readonly Quaternion[] restRotation;
        private readonly Vector3[] restScale;
        private readonly Dictionary<HumanBodyBones, Transform> bones = new Dictionary<HumanBodyBones, Transform>();

        public bool Ready { get; private set; }
        public int Baked { get; private set; }
        public bool AnyMovement { get; private set; }

        public PoseBaker(GameObject avatar)
        {
            var source = avatar.GetComponent<Animator>();
            root = Copy(avatar.transform, null);
            root.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            all = root.GetComponentsInChildren<Transform>(true);
            Transform[] originals = avatar.GetComponentsInChildren<Transform>(true);
            restPosition = all.Select(t => t.localPosition).ToArray();
            restRotation = all.Select(t => t.localRotation).ToArray();
            restScale = all.Select(t => t.localScale).ToArray();
            if (!AvatarInfo.IsHumanoid(source)) return;

            var animator = root.AddComponent<Animator>();
            animator.avatar = source.avatar;
            for (HumanBodyBones b = 0; b < HumanBodyBones.LastBone; b++)
            {
                // The copy has the same objects in the same order, so bones can be matched by position in the list.
                int index = Array.IndexOf(originals, AvatarInfo.HumanBone(avatar, source, b));
                if (index >= 0) bones[b] = all[index];
            }
            Ready = bones.ContainsKey(HumanBodyBones.Hips);
        }

        private static GameObject Copy(Transform from, Transform parent)
        {
            var go = new GameObject(from.name) { hideFlags = HideFlags.HideAndDontSave };
            go.transform.SetParent(parent, false);
            go.transform.localPosition = from.localPosition;
            go.transform.localRotation = from.localRotation;
            go.transform.localScale = from.localScale;
            foreach (Transform child in from) Copy(child, go.transform);
            return go;
        }

        private void ResetPose()
        {
            for (int i = 0; i < all.Length; i++)
            {
                all[i].localPosition = restPosition[i];
                all[i].localRotation = restRotation[i];
                all[i].localScale = restScale[i];
            }
        }

        public Node Bake(AnimationClip clip, List<string> muscles, Binary data)
        {
            Baked++;
            HumanBodyBones[] animated = Muscles.Bones(muscles).Where(bones.ContainsKey).OrderBy(b => (int)b).ToArray();
            bool hips = animated.Contains(HumanBodyBones.Hips);
            float fps = Mathf.Clamp(clip.frameRate, 30f, 60f);
            if (clip.length > 120f) fps = 30f;
            int frames = Mathf.Max(1, Mathf.CeilToInt(clip.length * fps) + 1);

            var rotations = new float[frames * animated.Length * 4];
            var hipPositions = new float[hips ? frames * 3 : 0];
            Vector3 scale = restScale[0];
            ResetPose();
            Quaternion[] rest = animated.Select(b => bones[b].localRotation).ToArray();

            for (int f = 0; f < frames; f++)
            {
                clip.SampleAnimation(root, Mathf.Min(f / fps, clip.length));
                for (int i = 0; i < animated.Length; i++)
                {
                    Transform t = bones[animated[i]];
                    if (Quaternion.Angle(t.localRotation, rest[i]) > 0.5f) AnyMovement = true;
                    // Hips are stored relative to the avatar's starting point, because playing a clip can move the root.
                    Quaternion q = animated[i] == HumanBodyBones.Hips ? t.rotation : t.localRotation;
                    int o = (f * animated.Length + i) * 4;
                    rotations[o] = q.x;
                    rotations[o + 1] = q.y;
                    rotations[o + 2] = q.z;
                    rotations[o + 3] = q.w;
                }
                if (!hips) continue;
                Vector3 p = bones[HumanBodyBones.Hips].position;
                hipPositions[f * 3] = p.x / scale.x;
                hipPositions[f * 3 + 1] = p.y / scale.y;
                hipPositions[f * 3 + 2] = p.z / scale.z;
            }
            ResetPose();

            return new Node
            {
                { "fps", fps },
                { "frames", frames },
                { "bones", animated.Select(b => b.ToString()).ToList() },
                { "rotations", data.Put(rotations) },
                { "hipPositions", hips ? data.Put(hipPositions) : null }
            };
        }

        public void Dispose()
        {
            Object.DestroyImmediate(root);
        }
    }
}
