// Avatar to Minecraft: the exporter window. Open it from Tools > Avatar to Minecraft.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AvatarToMinecraft.Exporter
{
    public class ExporterWindow : EditorWindow
    {
        private const string SettingsKey = "AvatarToMinecraft.Options";
        private static readonly int[] Sizes = { 512, 1024, 2048, 4096 };
        private static readonly GUIContent[] SizeNames = Sizes.Select(s => new GUIContent(s.ToString())).ToArray();

        [SerializeField] private GameObject avatar;
        [SerializeField] private ExportOptions options = new ExportOptions();
        [SerializeField] private Vector2 scroll;

        private List<CheckResult> checks;
        private string exportedFile;

        [MenuItem("Tools/Avatar to Minecraft")]
        private static void Open()
        {
            var window = GetWindow<ExporterWindow>("Avatar to Minecraft");
            window.minSize = new Vector2(420, 480);
            window.FindAvatar();
        }

        /// <summary>Exports again with the settings last used in the window, replacing the old file.</summary>
        [MenuItem("Tools/Avatar to Minecraft (quick export)")]
        private static void QuickExport()
        {
            var window = GetWindow<ExporterWindow>("Avatar to Minecraft");
            window.FindAvatar();
            if (window.avatar == null) Debug.LogWarning("Avatar to Minecraft: no avatar found in the open scene.");
            else window.Export(false);
        }

        private void OnEnable()
        {
            string saved = EditorPrefs.GetString(SettingsKey, "");
            if (saved.Length > 0) JsonUtility.FromJsonOverwrite(saved, options);
            if (string.IsNullOrEmpty(options.Folder))
                options.Folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        private void OnDisable()
        {
            EditorPrefs.SetString(SettingsKey, JsonUtility.ToJson(options));
        }

        private void FindAvatar()
        {
            if (avatar != null) return;
            for (Transform t = Selection.activeTransform; t != null; t = t.parent)
                if (AvatarInfo.Descriptor(t.gameObject) != null) { SetAvatar(t.gameObject); return; }

            if (FindInScenes(g => AvatarInfo.Descriptor(g) != null)) return;
            // Models that are not set up for VRChat work too.
            FindInScenes(g => AvatarInfo.IsHumanoid(g.GetComponent<Animator>()));
        }

        private bool FindInScenes(Func<GameObject, bool> wanted)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                GameObject found = scene.GetRootGameObjects().FirstOrDefault(g => g.activeSelf && wanted(g));
                if (found == null) continue;
                SetAvatar(found);
                return true;
            }
            return false;
        }

        private void SetAvatar(GameObject value)
        {
            avatar = value;
            checks = null;
            exportedFile = null;
            if (avatar == null) return;
            bool different = !string.IsNullOrEmpty(options.NamedAvatar) && options.NamedAvatar != avatar.name;
            if (different || string.IsNullOrEmpty(options.Name)) options.Name = avatar.name;
            options.NamedAvatar = avatar.name; // so a name you typed is kept for this avatar
            float height = AvatarInfo.Height(avatar);
            if (height > 0f) options.CustomHeight = Mathf.Clamp(height, 0.3f, 4f);
        }

        // --------------------------------------------------------------- window

        private void OnGUI()
        {
            EditorGUIUtility.labelWidth = Mathf.Max(200f, position.width * 0.5f);
            scroll = EditorGUILayout.BeginScrollView(scroll);

            EditorGUILayout.Space();
            EditorGUI.BeginChangeCheck();
            var picked = (GameObject)EditorGUILayout.ObjectField(Label("Avatar", "The top object of your avatar. For a VRChat avatar, the one with the descriptor."),
                avatar, typeof(GameObject), true);
            if (EditorGUI.EndChangeCheck()) SetAvatar(picked);

            options.Name = EditorGUILayout.TextField(Label("Name in Minecraft", "Also used as the file name."), options.Name);
            options.RealHeight = EditorGUILayout.Toggle(Label("Keep avatar's own height", "Use the same height as in VRChat."), options.RealHeight);
            using (new EditorGUI.DisabledScope(options.RealHeight))
                options.CustomHeight = EditorGUILayout.Slider(Label("Custom height (metres)", "A Minecraft player is 1.8 metres tall."), options.CustomHeight, 0.3f, 4f);

            Section("What to export");
            options.Animations = EditorGUILayout.Toggle(Label("FX layers, menus and toggles", "Animator layers, animations, parameters and the radial menu."), options.Animations);
            options.Physics = EditorGUILayout.Toggle(Label("PhysBones and constraints", "PhysBones, colliders, contacts and constraints."), options.Physics);
            options.Face = EditorGUILayout.Toggle(Label("Lip sync, blinking and eyes", "Mouth shapes and eye movement settings."), options.Face);
            options.RunBuildTools = EditorGUILayout.Toggle(Label("Run Modular Avatar and VRCFury", "Applies them to a temporary copy, like a VRChat upload does."), options.RunBuildTools);
            options.IncludeNeverShown = EditorGUILayout.Toggle(Label("Include unused hidden meshes", "Hidden clothes that a toggle can turn on are always included."), options.IncludeNeverShown);
            options.FacePicture = EditorGUILayout.Toggle(Label("Take a face picture", "Shown when you choose an avatar in Minecraft."), options.FacePicture);
            options.MaxTextureSize = EditorGUILayout.IntPopup(Label("Largest texture size", "Smaller is faster and makes a smaller file."), options.MaxTextureSize, SizeNames, Sizes);

            Section("Save to");
            using (new EditorGUILayout.HorizontalScope())
            {
                options.Folder = EditorGUILayout.TextField(options.Folder);
                if (GUILayout.Button("Browse", GUILayout.Width(70)))
                {
                    string chosen = EditorUtility.OpenFolderPanel("Save the avatar to", options.Folder, "");
                    if (!string.IsNullOrEmpty(chosen)) options.Folder = chosen;
                    GUIUtility.ExitGUI(); // the folder window interrupts drawing
                }
            }

            EditorGUILayout.Space();
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                EditorGUILayout.HelpBox("Leave Play mode to export.", MessageType.Info);
            using (new EditorGUI.DisabledScope(avatar == null || EditorApplication.isPlayingOrWillChangePlaymode))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Check setup", GUILayout.Height(32)))
                {
                    exportedFile = null;
                    checks = AvatarInfo.Check(avatar, options);
                }
                if (GUILayout.Button("Export avatar", GUILayout.Height(32)))
                {
                    Export(true);
                    GUIUtility.ExitGUI();
                }
            }

            ShowResults();
            EditorGUILayout.EndScrollView();
        }

        private static GUIContent Label(string text, string tip)
        {
            return new GUIContent(text, tip);
        }

        private static void Section(string title)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
        }

        private void ShowResults()
        {
            if (checks == null) return;
            EditorGUILayout.Space();
            foreach (CheckResult c in checks)
            {
                if (c.Level == Level.Good) EditorGUILayout.LabelField("OK   " + c.Text, EditorStyles.wordWrappedLabel);
                else
                {
                    EditorGUILayout.HelpBox(c.Text, c.Level == Level.Error ? MessageType.Error
                        : c.Level == Level.Warning ? MessageType.Warning : MessageType.Info);
                }
            }
            if (!string.IsNullOrEmpty(exportedFile) && File.Exists(exportedFile) && GUILayout.Button("Show file"))
                EditorUtility.RevealInFinder(exportedFile);
        }

        // --------------------------------------------------------------- export

        private void Export(bool askToReplace)
        {
            exportedFile = null;
            checks = AvatarInfo.Check(avatar, options).Where(c => c.Level == Level.Error).ToList();
            if (checks.Count > 0)
            {
                Debug.LogWarning("Avatar to Minecraft: " + string.Join(" ", checks.Select(c => c.Text)));
                return;
            }

            string target = Path.Combine(options.Folder, AvatarExport.SafeName(options.Name) + AvatarExport.Extension);
            if (askToReplace && File.Exists(target) && !EditorUtility.DisplayDialog("Avatar to Minecraft",
                    Path.GetFileName(target) + " already exists. Replace it?", "Replace", "Cancel")) return;

            try
            {
                ExportResult result = new AvatarExport(avatar, options).Run();
                exportedFile = result.File;
                Debug.Log("Avatar to Minecraft: export finished.\n" + File.ReadAllText(result.Report));
                checks = new List<CheckResult>
                {
                    new CheckResult
                    {
                        Level = Level.Good,
                        Text = "Saved " + Path.GetFileName(result.File) + " (" +
                               (result.Size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB) and a report next to it. In Minecraft, press B and drop the file on the window."
                    }
                };
                checks.AddRange(result.Warnings.Select(w => new CheckResult { Level = Level.Warning, Text = w }));
            }
            catch (OperationCanceledException)
            {
                checks = new List<CheckResult> { new CheckResult { Level = Level.Note, Text = "Export cancelled. Nothing was saved." } };
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                checks = new List<CheckResult>
                {
                    new CheckResult { Level = Level.Error, Text = "Export failed: " + e.Message + "\nThe full error is in the Console window." }
                };
            }
            Repaint();
        }
    }
}
