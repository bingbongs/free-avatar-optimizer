using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace AvatarAtlas
{
    internal sealed class FreeAvatarOptimizerWindow : EditorWindow
    {
        private static readonly Color Accent = new Color(0.29f, 0.77f, 0.65f);
        private static readonly GUIContent[] SizeLabels = { new GUIContent("512"), new GUIContent("1024"), new GUIContent("2048"), new GUIContent("4096"), new GUIContent("8192") };
        private static readonly int[] Sizes = { 512, 1024, 2048, 4096, 8192 };

        [SerializeField] private GameObject source;
        [SerializeField] private List<Renderer> excluded = new List<Renderer>();
        [SerializeField] private bool addToScene = true;
        [SerializeField] private bool isolateSceneClone = true;
        [SerializeField] private GameObject previousPreviewSource;
        [SerializeField] private GameObject previousPreviewClone;
        [SerializeField] private bool keepUploadId;
        [SerializeField] private bool masterAtlas = true;
        [SerializeField] private int resolution = 4096;
        [SerializeField] private int padding = 16;

        private AvatarAtlasBuilder.Scan scan;
        private AvatarAtlasBuilder.Result result;
        private Vector2 scroll;
        private string error;
        private bool showDetails;
        private bool sourceHasUploadId;

        [MenuItem("Tools/FREE AVATAR OPTIMIZER")]
        private static void Open()
        {
            var window = GetWindow<FreeAvatarOptimizerWindow>();
            window.titleContent = new GUIContent(AvatarAtlasBuilder.Title);
            window.minSize = new Vector2(480f, 410f);
            if (!window.source && Selection.activeGameObject)
                window.SetSource(FindAvatarRoot(Selection.activeGameObject));
            window.Show();
        }

        private void OnEnable()
        {
            if (source)
                Refresh();
        }

        private void OnGUI()
        {
            DrawHeader();
            using (var view = new EditorGUILayout.ScrollViewScope(scroll))
            {
                scroll = view.scrollPosition;
                using (new EditorGUILayout.VerticalScope(EditorStyles.inspectorDefaultMargins))
                {
                    EditorGUILayout.Space(9f);
                    DrawSource();
                    if (source && scan != null)
                    {
                        EditorGUILayout.Space(12f);
                        DrawOptions();
                        EditorGUILayout.Space(12f);
                        if (result != null)
                        {
                            DrawResult();
                            EditorGUILayout.Space(12f);
                        }
                        DrawRenderers();
                    }
                    if (!string.IsNullOrEmpty(error))
                        EditorGUILayout.HelpBox(error, MessageType.Error);
                    EditorGUILayout.Space(10f);
                }
            }
            DrawFooter();
        }

        private static void DrawHeader()
        {
            Rect header = GUILayoutUtility.GetRect(0f, 67f, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(header, EditorGUIUtility.isProSkin ? new Color(0.15f, 0.19f, 0.2f) : new Color(0.87f, 0.93f, 0.92f));
            EditorGUI.DrawRect(new Rect(header.x, header.yMax - 2f, header.width, 2f), Accent);
            var title = new GUIStyle(EditorStyles.boldLabel) { fontSize = 20 };
            GUI.Label(new Rect(header.x + 15f, header.y + 8f, header.width - 30f, 28f), AvatarAtlasBuilder.Title, title);
            GUI.Label(new Rect(header.x + 15f, header.y + 38f, header.width - 30f, 18f),
                "Combine meshes and generate atlas textures for an optimized clone.", EditorStyles.miniLabel);
        }

        private void DrawSource()
        {
            EditorGUILayout.LabelField("Avatar root", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                var next = EditorGUILayout.ObjectField(source, typeof(GameObject), true) as GameObject;
                if (EditorGUI.EndChangeCheck())
                    SetSource(next);

                using (new EditorGUI.DisabledScope(!Selection.activeGameObject))
                    if (GUILayout.Button("Use Selection", GUILayout.Width(102f)))
                        SetSource(FindAvatarRoot(Selection.activeGameObject));
            }
            if (source)
                return;

            Rect area = GUILayoutUtility.GetRect(0f, 66f, GUILayout.ExpandWidth(true));
            GUI.Box(area, GUIContent.none, EditorStyles.helpBox);
            GUI.Label(area, "Drop an avatar from the Hierarchy or Project window", EditorStyles.centeredGreyMiniLabel);
            Event input = Event.current;
            if (!area.Contains(input.mousePosition) || (input.type != EventType.DragUpdated && input.type != EventType.DragPerform))
                return;

            GameObject dragged = DragAndDrop.objectReferences.OfType<GameObject>().FirstOrDefault();
            if (!dragged)
                return;
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (input.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag();
                SetSource(dragged);
            }
            input.Use();
        }

        private void DrawOptions()
        {
            EditorGUILayout.LabelField("Clone settings", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            masterAtlas = EditorGUILayout.ToggleLeft(new GUIContent("Prefer one mesh and one material",
                "Mixed materials may use an unlit atlas. Parts with incompatible animation stay separate."), masterAtlas);
            if (EditorGUI.EndChangeCheck())
                Refresh();
            resolution = EditorGUILayout.IntPopup(new GUIContent("Maximum atlas size"), resolution, SizeLabels, Sizes);
            padding = EditorGUILayout.IntSlider(new GUIContent("Texture padding", "Pixels between atlas tiles."), padding, 4, 32);
            using (new EditorGUI.DisabledScope(scan.ExternalReference != null))
            {
                bool next = EditorGUILayout.ToggleLeft("Add clone to scene", addToScene || scan.ExternalReference != null);
                if (scan.ExternalReference == null)
                    addToScene = next;
            }
            if (scan.ExternalReference != null)
                EditorGUILayout.HelpBox("The clone will stay in this scene to preserve the " + scan.ExternalReference + ".", MessageType.Info);
            if (addToScene || scan.ExternalReference != null)
                isolateSceneClone = EditorGUILayout.ToggleLeft(new GUIContent("Hide overlapping source in Scene view",
                    "Uses the Hierarchy eye controls to preview the clone. GameObject activation is preserved."), isolateSceneClone);
            if (sourceHasUploadId)
                keepUploadId = EditorGUILayout.ToggleLeft("Reuse the source VRChat upload ID", keepUploadId);
        }

        private void DrawRenderers()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Meshes", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("All", EditorStyles.miniButtonLeft, GUILayout.Width(42f)))
                    excluded.Clear();
                if (GUILayout.Button("None", EditorStyles.miniButtonMid, GUILayout.Width(48f)))
                    excluded = scan.Entries.Select(entry => entry.Renderer).ToList();
                if (GUILayout.Button("Refresh", EditorStyles.miniButtonRight, GUILayout.Width(62f)))
                    Refresh();
            }

            if (scan == null || scan.Entries.Length == 0)
            {
                EditorGUILayout.HelpBox("This object has no mesh renderers.", MessageType.Info);
                return;
            }

            for (int i = 0; i < scan.Entries.Length; i++)
            {
                AvatarAtlasBuilder.Entry entry = scan.Entries[i];
                if (!entry.Renderer)
                    continue;

                using (new EditorGUILayout.VerticalScope(i % 2 == 0 ? EditorStyles.helpBox : GUIStyle.none))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        bool included = !excluded.Contains(entry.Renderer);
                        bool next = EditorGUILayout.ToggleLeft(new GUIContent(entry.Label, entry.Label), included, GUILayout.MinWidth(145f));
                        if (included != next)
                        {
                            if (next)
                                excluded.Remove(entry.Renderer);
                            else
                                excluded.Add(entry.Renderer);
                        }
                        GUILayout.FlexibleSpace();
                        EditorGUILayout.LabelField(entry.Renderer is SkinnedMeshRenderer ? "Skinned" : "Static", EditorStyles.miniLabel, GUILayout.Width(52f));
                        string count = entry.Materials.Length + (entry.Materials.Length == 1 ? " slot" : " slots");
                        EditorGUILayout.LabelField(count, EditorStyles.miniLabel, GUILayout.Width(58f));
                    }
                    string reason = entry.AtlasBlocker ?? entry.MergeBlocker;
                    if (!string.IsNullOrEmpty(reason) && !excluded.Contains(entry.Renderer))
                        EditorGUILayout.LabelField("Kept separate · " + reason, EditorStyles.wordWrappedMiniLabel);
                }
            }
        }

        private void DrawResult()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Optimized clone created", EditorStyles.boldLabel);
                EditorGUILayout.LabelField($"Renderers {result.RenderersBefore} → {result.RenderersAfter}     Materials {result.MaterialsBefore} → {result.MaterialsAfter}");
                EditorGUILayout.LabelField($"Slots {result.SlotsBefore} → {result.SlotsAfter} · {result.Atlases} atlases · {result.AtlasedSlots} remapped slots", EditorStyles.wordWrappedMiniLabel);
                if (result.RenderersBefore == result.RenderersAfter && result.SlotsBefore == result.SlotsAfter && result.Atlases == 0)
                    EditorGUILayout.HelpBox("These meshes had no compatible merges or texture atlas groups.", MessageType.Info);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (result.SceneClone && GUILayout.Button("Scene Clone", EditorStyles.miniButton))
                        Select(result.SceneClone);
                    if (result.Prefab && GUILayout.Button("Prefab", EditorStyles.miniButton))
                        Select(result.Prefab);
                    if (GUILayout.Button("Assets", EditorStyles.miniButton))
                        Select(AssetDatabase.LoadAssetAtPath<DefaultAsset>(result.Folder));
                    GUILayout.FlexibleSpace();
                }
                if (result.Details.Count == 0)
                    return;
                showDetails = EditorGUILayout.Foldout(showDetails, "Build details", true);
                if (showDetails)
                    foreach (string detail in result.Details)
                        EditorGUILayout.LabelField(detail, EditorStyles.wordWrappedMiniLabel);
            }
        }

        private void DrawFooter()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.inspectorDefaultMargins))
            {
                int selected = scan?.Entries.Count(entry => entry.Renderer && !excluded.Contains(entry.Renderer)) ?? 0;
                using (new EditorGUI.DisabledScope(!source || selected == 0 || EditorApplication.isPlayingOrWillChangePlaymode))
                {
                    Color previous = GUI.backgroundColor;
                    GUI.backgroundColor = Accent;
                    string label = selected > 0 ? $"Optimize {selected} selected" : "Create optimized clone";
                    bool build = GUILayout.Button(label, GUILayout.Height(32f));
                    GUI.backgroundColor = previous;
                    if (build)
                        Build();
                }
                EditorGUILayout.Space(6f);
            }
        }

        private void Build()
        {
            error = null;
            result = null;
            try
            {
                Renderer[] chosen = scan.Entries.Select(entry => entry.Renderer).Where(renderer => renderer && !excluded.Contains(renderer)).ToArray();
                result = AvatarAtlasBuilder.Build(source, chosen, resolution, padding,
                    addToScene || scan.ExternalReference != null, sourceHasUploadId && keepUploadId, masterAtlas);
                if (isolateSceneClone && result.SceneClone)
                {
                    var visibility = SceneVisibilityManager.instance;
                    if (source.scene == result.SceneClone.scene)
                        visibility.Hide(source, true);
                    if (previousPreviewSource == source && previousPreviewClone && previousPreviewClone != source &&
                        previousPreviewClone.scene == result.SceneClone.scene)
                        visibility.Hide(previousPreviewClone, true);
                    visibility.Show(result.SceneClone, true);
                    previousPreviewSource = source;
                    previousPreviewClone = result.SceneClone;
                }
                showDetails = false;
                scroll = Vector2.zero;
                Select(result.SceneClone ? result.SceneClone : result.Prefab);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Debug.LogException(ex);
            }
        }

        private void SetSource(GameObject value)
        {
            if (source == value)
                return;
            source = value;
            result = null;
            keepUploadId = false;
            excluded.Clear();
            scroll = Vector2.zero;
            Refresh();
        }

        private void Refresh()
        {
            scan = null;
            error = null;
            if (!source)
                return;
            try
            {
                scan = AvatarAtlasBuilder.Inspect(source, masterAtlas);
                sourceHasUploadId = AvatarAtlasBuilder.HasUploadId(source);
                excluded.RemoveAll(renderer => !renderer || !scan.Entries.Any(entry => entry.Renderer == renderer));
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Debug.LogException(ex);
            }
        }

        private static GameObject FindAvatarRoot(GameObject selected)
        {
            for (Transform current = selected.transform; current; current = current.parent)
                foreach (MonoBehaviour component in current.GetComponents<MonoBehaviour>())
                    if (component && component.GetType().Name == "VRCAvatarDescriptor")
                        return current.gameObject;
            return selected;
        }

        private static void Select(UnityEngine.Object target)
        {
            if (!target)
                return;
            Selection.activeObject = target;
            EditorGUIUtility.PingObject(target);
        }
    }
}
