// Avatar to Minecraft: helpers for reading VRChat avatars.
//
// VRChat components are read through Unity's generic property system, so this tool compiles
// with or without the VRChat SDK, Modular Avatar, VRCFury, lilToon or Poiyomi installed.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AvatarToMinecraft.Exporter
{
    internal enum Level { Good, Note, Warning, Error }

    internal class CheckResult
    {
        public Level Level;
        public string Text;
    }

    internal static class AvatarInfo
    {
        public static Component Descriptor(GameObject go)
        {
            return go == null
                ? null
                : go.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().Name == "VRCAvatarDescriptor");
        }

        public static bool IsVrc(Type t)
        {
            return t.Namespace != null && (t.Namespace == "VRC" || t.Namespace.StartsWith("VRC.", StringComparison.Ordinal));
        }

        public static bool IsBuildTool(Type t)
        {
            // Tools such as Modular Avatar and VRCFury mark their components with this VRChat interface.
            return !IsVrc(t) && t.GetInterfaces().Any(i => i.Name == "IEditorOnly");
        }

        public static IEnumerable<Component> Components(GameObject go)
        {
            return go.GetComponentsInChildren<Component>(true).Where(c => c != null);
        }

        /// <summary>Eye height above the avatar's feet, in metres, or 0 if it cannot be found.</summary>
        public static float EyeHeight(GameObject go)
        {
            Component descriptor = Descriptor(go);
            if (descriptor != null)
            {
                SerializedProperty view = new SerializedObject(descriptor).FindProperty("ViewPosition");
                if (view != null && view.vector3Value.y > 0.01f) return view.vector3Value.y;
            }
            var animator = go.GetComponent<Animator>();
            Transform head = IsHumanoid(animator) ? HumanBone(go, animator, HumanBodyBones.Head) : null;
            if (head != null) return (head.position.y - go.transform.position.y) * 1.07f; // the bone sits at the neck
            float top = 0f;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>())
                if (MeshOf(r) != null) top = Mathf.Max(top, r.bounds.max.y - go.transform.position.y);
            return top * 0.92f;
        }

        /// <summary>Total height. Eyes sit at about 94% of a person's height.</summary>
        public static float Height(GameObject go)
        {
            return EyeHeight(go) / 0.936f;
        }

        public static bool IsHumanoid(Animator a)
        {
            return a != null && a.avatar != null && a.avatar.isValid && a.avatar.isHuman;
        }

        public static Transform HumanBone(GameObject go, Animator animator, HumanBodyBones bone)
        {
            if (animator.isActiveAndEnabled)
            {
                Transform found = animator.GetBoneTransform(bone);
                if (found != null) return found;
            }
            // Works on inactive avatars and prefabs too.
            string human = HumanTrait.BoneName[(int)bone];
            foreach (HumanBone b in animator.avatar.humanDescription.human)
            {
                if (b.humanName != human) continue;
                return go.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == b.boneName);
            }
            return null;
        }

        public static string ShaderFamily(Material m)
        {
            string name = m.shader != null ? m.shader.name : "Hidden/InternalErrorShader";
            string all = (name + " " + m.GetTag("OriginalShader", false, "")).ToLowerInvariant();
            if (name == "Hidden/InternalErrorShader") return "Missing";
            if (all.Contains("liltoon") || all.StartsWith("_lil/", StringComparison.Ordinal)) return "lilToon";
            if (all.Contains("poiyomi")) return "Poiyomi";
            if (all.Contains("mtoon")) return "MToon";
            if (all.Contains("unitychantoon") || name.StartsWith("Toon (Built-in)", StringComparison.Ordinal)) return "Unity-chan Toon";
            if (all.Contains("xiexe")) return "XSToon";
            if (all.Contains("unlitwf")) return "UnlitWF";
            if (name.StartsWith("VRChat/", StringComparison.Ordinal)) return "VRChat";
            if (name.StartsWith("Standard", StringComparison.Ordinal)) return "Standard";
            if (name.StartsWith("Unlit/", StringComparison.Ordinal)) return "Unlit";
            return "Custom";
        }

        public static bool IsLocked(Material m)
        {
            if (m.shader == null) return false;
            string name = m.shader.name;
            return name.StartsWith("Hidden/Locked/", StringComparison.Ordinal) ||
                   (name.StartsWith("Hidden/", StringComparison.Ordinal) && m.GetTag("OriginalShader", false, "").Length > 0);
        }

        public static long Triangles(Mesh mesh)
        {
            long n = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (mesh.GetTopology(i) == MeshTopology.Triangles) n += mesh.GetIndexCount(i) / 3;
                else if (mesh.GetTopology(i) == MeshTopology.Quads) n += mesh.GetIndexCount(i) / 2;
            }
            return n;
        }

        public static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer skinned) return skinned.sharedMesh;
            var filter = r is MeshRenderer ? r.GetComponent<MeshFilter>() : null;
            return filter != null ? filter.sharedMesh : null;
        }

        public static string Count(long n)
        {
            return n.ToString("N0", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------- setup check

        /// <summary>Quick look at the avatar before exporting. Reads only, changes nothing.</summary>
        public static List<CheckResult> Check(GameObject avatar, ExportOptions options)
        {
            var results = new List<CheckResult>();
            void Say(Level level, string text) => results.Add(new CheckResult { Level = level, Text = text });

            Component descriptor = Descriptor(avatar);
            if (descriptor != null) Say(Level.Good, "VRChat avatar found.");
            else Say(Level.Warning, "No VRChat Avatar Descriptor. If this is a VRChat avatar, pick its top object. " +
                                    "Otherwise it exports without a menu, toggles or expressions.");

            var animator = avatar.GetComponent<Animator>();
            if (IsHumanoid(animator)) Say(Level.Good, "Humanoid rig found.");
            else Say(Level.Warning, "No Humanoid rig. Minecraft will look for the body bones by their names. " +
                                    "If the body doesn't move there, set the model's Rig type to Humanoid and export again.");

            float eyes = EyeHeight(avatar);
            if (eyes > 0f) Say(Level.Good, "Height is about " + Height(avatar).ToString("0.00", CultureInfo.InvariantCulture) + " m.");
            else Say(Level.Warning, "Could not work out the avatar's height.");

            var renderers = avatar.GetComponentsInChildren<Renderer>(true).Where(r => MeshOf(r) != null).ToList();
            long triangles = renderers.Sum(r => Triangles(MeshOf(r)));
            if (renderers.Count == 0) Say(Level.Error, "No meshes found.");
            else
            {
                Say(triangles > 250000 ? Level.Warning : Level.Good,
                    renderers.Count + " meshes, " + Count(triangles) + " triangles." +
                    (triangles > 250000 ? " That is heavy for VR, where it is drawn once per eye." : ""));
            }

            var materials = renderers.SelectMany(r => r.sharedMaterials).Where(m => m != null && m.shader != null).Distinct().ToList();
            foreach (var family in materials.GroupBy(ShaderFamily).OrderByDescending(g => g.Count()))
            {
                string count = family.Count() + (family.Count() == 1 ? " material" : " materials");
                if (family.Key == "Missing")
                    Say(Level.Warning, count + " with a missing shader: " + Names(family) + ". They are matched from the settings they still have, but installing the shader first looks better.");
                else if (family.Key == "Custom")
                    Say(Level.Note, count + " using a less common shader. Colours, bumps, glow, shadow and outline are matched as closely as possible: " +
                                    string.Join(", ", family.Select(m => m.shader.name).Distinct().Take(5)) + ".");
                else Say(Level.Good, count + " using " + family.Key + ".");
            }

            var tools = Components(avatar).Where(c => IsBuildTool(c.GetType())).ToList();
            if (tools.Count > 0)
            {
                bool available = BuildTools.Find().Count > 0;
                if (!options.RunBuildTools)
                    Say(Level.Warning, tools.Count + " Modular Avatar, VRCFury or similar components, but running them is switched off. " +
                                       "Clothes, menus or toggles they add will be missing.");
                else if (!available)
                    Say(Level.Warning, tools.Count + " build tool components found, but their tools are not installed.");
                else Say(Level.Good, tools.Count + " Modular Avatar, VRCFury or similar components. They run on a copy before export.");
            }

            int missing = avatar.GetComponentsInChildren<Component>(true).Count(c => c == null);
            if (missing > 0) Say(Level.Warning, missing + " missing scripts. A package this avatar needs may not be installed.");

            int extras = Components(avatar).Count(IsNotExportedYet);
            if (extras > 0) Say(Level.Note, extras + " particles, lights, sounds or similar. These are not exported yet.");

            if (string.IsNullOrEmpty(options.Folder) || !Directory.Exists(options.Folder))
                Say(Level.Error, "The save folder does not exist.");

            return results;
        }

        public static bool IsNotExportedYet(Component c)
        {
            return c is ParticleSystem || c is TrailRenderer || c is LineRenderer || c is Light || c is AudioSource ||
                   c is Camera || c is Cloth || c is Rigidbody || c is Joint;
        }

        private static string Names(IEnumerable<Object> objects)
        {
            var names = objects.Select(o => o.name).ToList();
            return string.Join(", ", names.Take(5)) + (names.Count > 5 ? " and " + (names.Count - 5) + " more" : "");
        }
    }

    /// <summary>
    /// Runs Modular Avatar (through NDMF) and VRCFury the way a VRChat upload does. Only those two are run: some other
    /// upload steps, such as Poiyomi's shader locking, change the original materials in the project.
    /// </summary>
    internal static class BuildTools
    {
        private const string PreName = "VRC.SDKBase.Editor.BuildPipeline.IVRCSDKPreprocessAvatarCallback";
        private const string PostName = "VRC.SDKBase.Editor.BuildPipeline.IVRCSDKPostprocessAvatarCallback";

        public static List<Type> Find()
        {
            return Hooks(PreName);
        }

        private static List<Type> Hooks(string interfaceName)
        {
            Type hook = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(interfaceName, false)).FirstOrDefault(t => t != null);
            if (hook == null) return new List<Type>();
            return TypeCache.GetTypesDerivedFrom(hook).Where(t => !t.IsAbstract && !t.IsInterface && !t.ContainsGenericParameters && IsAllowed(t)).ToList();
        }

        private static bool IsAllowed(Type t)
        {
            string ns = t.Namespace ?? "";
            return ns == "VF" || ns.StartsWith("VF.", StringComparison.Ordinal) ||
                   ns.StartsWith("nadena.dev.ndmf", StringComparison.Ordinal);
        }

        private static List<object> Create(string interfaceName)
        {
            return Hooks(interfaceName).Select(t => Activator.CreateInstance(t, true))
                .OrderBy(h => (int)Property(h, "callbackOrder")).ToList();
        }

        private static object Property(object target, string name)
        {
            foreach (Type i in target.GetType().GetInterfaces())
            {
                var p = i.GetProperty(name);
                if (p != null) return p.GetValue(target);
            }
            throw new MissingMemberException(target.GetType().Name, name);
        }

        private static object Call(object target, string interfaceName, string method, params object[] arguments)
        {
            Type type = target.GetType().GetInterfaces().First(i => i.FullName == interfaceName);
            try
            {
                return type.GetMethod(method).Invoke(target, arguments);
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                throw new InvalidOperationException(target.GetType().Name + ": " + (e.InnerException ?? e).Message, e.InnerException ?? e);
            }
        }

        public static void Run(GameObject copy, Action<string> warn)
        {
            var problems = new List<string>();
            void Listen(string message, string stack, LogType type)
            {
                bool reported = message.StartsWith("[NDMF] Error Reported:", StringComparison.Ordinal);
                if (type != LogType.Exception && type != LogType.Error && !reported) return;
                string text = Source(message + "\n" + stack) + message.Split('\n')[0].Replace("[NDMF] Error Reported: ", "");
                if (!problems.Contains(text)) problems.Add(text);
            }

            Application.logMessageReceived += Listen;
            try
            {
                foreach (object hook in Create(PreName))
                {
                    if ((bool)Call(hook, PreName, "OnPreprocessAvatar", copy)) continue;
                    // Modular Avatar's framework still finishes its work when one tool on the avatar has a problem,
                    // so the export can go on without that tool. VRCFury stops halfway, so the copy can't be used.
                    if (!(hook.GetType().Namespace ?? "").StartsWith("nadena.dev", StringComparison.Ordinal))
                        throw new InvalidOperationException(hook.GetType().Name + " failed: " + (problems.LastOrDefault() ?? "no reason given"));
                }
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }

            foreach (string p in problems.Take(12)) warn("A tool on the avatar had a problem. " + p);
            if (problems.Count > 12) warn("There were " + (problems.Count - 12) + " more tool problems. See the Console window.");
        }

        /// <summary>Names the folder in Assets that an error came from, so the report can say which tool it was.</summary>
        private static string Source(string text)
        {
            foreach (Match m in Regex.Matches(text, @"Assets[\\/]([^\\/\r\n]+)[\\/]"))
                if (m.Groups[1].Value != "AvatarToMinecraft") return m.Groups[1].Value + ": ";
            return "";
        }

        /// <summary>Lets the tools delete the temporary files they made.</summary>
        public static void CleanUp()
        {
            foreach (object hook in Create(PostName)) Call(hook, PostName, "OnPostprocessAvatar");
        }
    }

    /// <summary>Turns any Unity component or property into plain data without needing its class.</summary>
    internal class PropertyDumper
    {
        private readonly Func<Object, object> reference;

        public PropertyDumper(Func<Object, object> reference)
        {
            this.reference = reference;
        }

        public Node All(Object o)
        {
            var node = new Node();
            SerializedProperty it = new SerializedObject(o).GetIterator();
            bool enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (it.name != "m_Script") node.Add(it.name, Value(it, 0));
            }
            return node;
        }

        public object Named(SerializedObject so, string name)
        {
            SerializedProperty p = so.FindProperty(name);
            return p != null ? Value(p, 0) : null;
        }

        private object Value(SerializedProperty p, int depth)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.longValue;
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.Float: return p.floatValue;
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.LayerMask: return p.intValue;
                case SerializedPropertyType.Color: return Pack.Of(p.colorValue);
                case SerializedPropertyType.Vector2: return Pack.Of(p.vector2Value);
                case SerializedPropertyType.Vector3: return Pack.Of(p.vector3Value);
                case SerializedPropertyType.Vector4: return Pack.Of(p.vector4Value);
                case SerializedPropertyType.Quaternion: return Pack.Of(p.quaternionValue);
                case SerializedPropertyType.Bounds:
                    return new Node { { "center", Pack.Of(p.boundsValue.center) }, { "size", Pack.Of(p.boundsValue.size) } };
                case SerializedPropertyType.Enum:
                    int i = p.enumValueIndex;
                    return i >= 0 && i < p.enumNames.Length ? (object)p.enumNames[i] : p.intValue;
                case SerializedPropertyType.ObjectReference: return reference(p.objectReferenceValue);
                case SerializedPropertyType.AnimationCurve:
                    AnimationCurve curve = p.animationCurveValue;
                    return curve == null ? null : curve.keys.Select(k => new[] { k.time, k.value, k.inTangent, k.outTangent }).ToList();
            }

            if (depth >= 8) return null;

            if (p.isArray)
            {
                var items = new List<object>();
                for (int i = 0; i < p.arraySize; i++) items.Add(Value(p.GetArrayElementAtIndex(i), depth + 1));
                return items;
            }

            if (!p.hasVisibleChildren) return null;

            var node = new Node();
            SerializedProperty child = p.Copy();
            SerializedProperty end = p.GetEndProperty();
            bool enter = true;
            while (child.NextVisible(enter) && !SerializedProperty.EqualContents(child, end))
            {
                enter = false;
                node.Add(child.name, Value(child, depth + 1));
            }
            return node;
        }
    }

    internal static class Pack
    {
        public static float[] Of(Vector2 v) { return new[] { v.x, v.y }; }
        public static float[] Of(Vector3 v) { return new[] { v.x, v.y, v.z }; }
        public static float[] Of(Vector4 v) { return new[] { v.x, v.y, v.z, v.w }; }
        public static float[] Of(Quaternion q) { return new[] { q.x, q.y, q.z, q.w }; }
        public static float[] Of(Color c) { return new[] { c.r, c.g, c.b, c.a }; }

        public static float[] Flat(Vector2[] list)
        {
            var a = new float[list.Length * 2];
            for (int i = 0; i < list.Length; i++) { a[i * 2] = list[i].x; a[i * 2 + 1] = list[i].y; }
            return a;
        }

        public static float[] Flat(Vector3[] list)
        {
            var a = new float[list.Length * 3];
            for (int i = 0; i < list.Length; i++) { a[i * 3] = list[i].x; a[i * 3 + 1] = list[i].y; a[i * 3 + 2] = list[i].z; }
            return a;
        }

        public static float[] Flat(Vector4[] list)
        {
            var a = new float[list.Length * 4];
            for (int i = 0; i < list.Length; i++)
            {
                a[i * 4] = list[i].x; a[i * 4 + 1] = list[i].y; a[i * 4 + 2] = list[i].z; a[i * 4 + 3] = list[i].w;
            }
            return a;
        }
    }
}
