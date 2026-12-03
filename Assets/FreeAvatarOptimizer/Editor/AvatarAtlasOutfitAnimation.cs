using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AvatarAtlas
{
    internal static class AvatarAtlasOutfitAnimation
    {
        internal readonly struct VisibilityRemap
        {
            internal readonly string SourceRendererPath;
            internal readonly string DestinationRendererPath;
            internal readonly string ShaderProperty;
            internal readonly float VisibleValue;
            internal readonly float HiddenValue;

            internal VisibilityRemap(string sourceRendererPath, string destinationRendererPath, string shaderProperty,
                float visibleValue = 1f, float hiddenValue = 0f)
            {
                SourceRendererPath = sourceRendererPath;
                DestinationRendererPath = destinationRendererPath;
                ShaderProperty = shaderProperty;
                VisibleValue = visibleValue;
                HiddenValue = hiddenValue;
            }
        }

        private readonly struct Driver : IEquatable<Driver>
        {
            internal readonly string Path;
            private readonly Type type;
            private readonly string property;

            internal Driver(EditorCurveBinding binding, string path)
            {
                Path = path;
                type = binding.type;
                property = binding.propertyName;
            }

            internal bool IsBranch => type == typeof(GameObject);
            internal string GroupKey => IsBranch ? "object:" + Path : type.FullName + ":" + Path;
            public bool Equals(Driver other) => Path == other.Path && type == other.type && property == other.property;
            public override bool Equals(object obj) => obj is Driver other && Equals(other);
            public override int GetHashCode() => (Path, type, property).GetHashCode();
        }

        internal sealed class Analysis
        {
            private readonly Dictionary<Renderer, RendererUse> renderers = new Dictionary<Renderer, RendererUse>();
            private readonly Dictionary<string, RendererUse> paths = new Dictionary<string, RendererUse>(StringComparer.Ordinal);
            private readonly Dictionary<AnimationClip, EditorCurveBinding[]> bindings;
            internal RuntimeAnimatorController Controller { get; }

            private sealed class RendererUse
            {
                internal readonly HashSet<Driver> Drivers = new HashSet<Driver>();
                internal bool Blocked;
                internal Driver? SafeDriver => !Blocked && Drivers.Count == 1 ? Drivers.First() : (Driver?)null;
            }

            internal Analysis(GameObject avatar)
            {
                var root = avatar.transform;
                Controller = ReadFx(avatar, out bool playableLayerMasked);
                var clips = GetClips(Controller).Distinct().ToArray();
                bindings = clips.ToDictionary(clip => clip,
                    clip => AnimationUtility.GetCurveBindings(clip).Where(IsVisibilityBinding).ToArray());
                var animator = Controller as AnimatorController;
                bool supported = animator && AssetDatabase.GetAssetPath(animator).EndsWith(".controller", StringComparison.OrdinalIgnoreCase);
                var unsupportedLayerClips = supported ? FindNonstandardLayerClips(animator) : new HashSet<AnimationClip>();
                var duplicatePaths = new HashSet<string>(avatar.GetComponentsInChildren<Transform>(true)
                    .GroupBy(node => AnimationUtility.CalculateTransformPath(node, root))
                    .Where(group => group.Count() > 1).Select(group => group.Key), StringComparer.Ordinal);

                foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                {
                    var path = AnimationUtility.CalculateTransformPath(renderer.transform, root);
                    var use = new RendererUse { Blocked = !supported || playableLayerMasked || duplicatePaths.Contains(path) };
                    renderers.Add(renderer, use);
                    if (!paths.ContainsKey(path)) paths.Add(path, use);
                    else
                    {
                        use.Blocked = true;
                        paths[path].Blocked = true;
                    }

                    foreach (var pair in bindings)
                    foreach (var binding in pair.Value)
                    {
                        if (!TargetsRenderer(binding, renderer, path)) continue;
                        var driver = new Driver(binding, binding.path);
                        use.Drivers.Add(driver);
                        if (unsupportedLayerClips.Contains(pair.Key) || duplicatePaths.Contains(binding.path) || HasStaticGate(renderer, root, driver))
                            use.Blocked = true;
                    }
                }
            }

            internal bool HasVisibilityBinding(Renderer renderer) => renderers.TryGetValue(renderer, out var use) && use.Drivers.Count > 0;

            internal string VisibilityDriverPath(Renderer renderer) => renderers.TryGetValue(renderer, out var use)
                ? use.SafeDriver?.GroupKey : null;

            internal bool CanRewrite(Renderer renderer, AnimationClip clip, EditorCurveBinding binding, string resolvedPath)
            {
                if (!IsVisibilityBinding(binding) || !bindings.ContainsKey(clip) || !renderers.TryGetValue(renderer, out var use)) return false;
                return use.SafeDriver is Driver driver && driver.Equals(new Driver(binding, resolvedPath));
            }

            internal int Apply(GameObject clone, string outputFolder, IReadOnlyList<VisibilityRemap> remaps,
                Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>> plan)
            {
                foreach (var group in remaps.GroupBy(remap => (remap.DestinationRendererPath, remap.ShaderProperty)))
                {
                    var mapping = group.First();
                    if (group.Any(remap => remap.VisibleValue != mapping.VisibleValue || remap.HiddenValue != mapping.HiddenValue))
                        throw new InvalidOperationException("One outfit shader property has conflicting visibility values.");
                    var uses = group.Select(remap => paths.TryGetValue(remap.SourceRendererPath, out var use) ? use : null).ToArray();
                    if (uses.Any(use => use == null)) throw new InvalidOperationException("An outfit renderer path changed during cloning.");
                    if (!uses.Any(use => use.Drivers.Count > 0)) continue;
                    var driver = uses[0].SafeDriver;
                    if (driver == null || uses.Any(use => !Nullable.Equals(driver, use.SafeDriver)))
                        throw new InvalidOperationException("Outfit geometry sharing one visibility control has independent FX bindings.");

                    string destinationPath = group.Key.DestinationRendererPath;
                    if (destinationPath == driver.Value.Path || (driver.Value.IsBranch && IsBelow(destinationPath, driver.Value.Path)))
                        throw new InvalidOperationException("The combined renderer is inside an object branch controlled by its original outfit animation.");
                    Transform destination = string.IsNullOrEmpty(destinationPath) ? clone.transform : clone.transform.Find(destinationPath);
                    var renderer = destination ? destination.GetComponent<Renderer>() : null;
                    string shaderProperty = group.Key.ShaderProperty;
                    if (!renderer || string.IsNullOrEmpty(shaderProperty) || !renderer.sharedMaterials.Any(mat => mat && mat.HasProperty(shaderProperty)))
                        throw new InvalidOperationException("The combined outfit renderer is missing its visibility material property.");

                    var newBinding = EditorCurveBinding.FloatCurve(destinationPath, renderer.GetType(), "material." + shaderProperty);
                    foreach (var pair in bindings)
                    foreach (var binding in pair.Value)
                    {
                        if (!driver.Value.Equals(new Driver(binding, binding.path))) continue;
                        var curve = AnimationUtility.GetEditorCurve(pair.Key, binding);
                        if (curve == null || curve.length == 0)
                            throw new InvalidOperationException("An outfit visibility curve could not be read from " + pair.Key.name + ".");
                        if (!plan.TryGetValue(pair.Key, out var clipPlan))
                        {
                            clipPlan = new Dictionary<EditorCurveBinding, AnimationCurve>();
                            plan.Add(pair.Key, clipPlan);
                        }
                        if (AnimationUtility.GetEditorCurve(pair.Key, newBinding) != null || clipPlan.ContainsKey(newBinding))
                            throw new InvalidOperationException("An FX clip already animates the generated outfit visibility property.");
                        clipPlan.Add(newBinding, AsSteppedCurve(curve, mapping.VisibleValue, mapping.HiddenValue));
                    }
                }

                if (plan.Count == 0) return 0;
                if (!(Controller is AnimatorController original) || ReadFx(clone, out _) != original)
                    throw new InvalidOperationException("The original outfit FX controller changed during cloning.");

                string controllerPath = AssetDatabase.GenerateUniqueAssetPath(outputFolder + "/Optimizer FX.controller");
                var copy = CopyController(original, controllerPath);
                RewriteBindings(original, copy, outputFolder, plan);
                EditorUtility.SetDirty(copy);
                AssetDatabase.SaveAssetIfDirty(copy);
                AssignFx(clone, copy);
                return plan.Sum(pair => pair.Value.Count);
            }
        }

        internal static Analysis Analyze(GameObject avatar) => new Analysis(avatar);

        internal static void RewriteBindings(AnimatorController original, AnimatorController copy, string outputFolder,
            Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>> plan)
        {
            new MotionRewrite(AssetDatabase.GetAssetPath(original), AssetDatabase.GetAssetPath(copy), outputFolder, plan).Apply();
        }

        internal static AnimatorController CopyController(AnimatorController source, string destinationAssetPath)
        {
            string sourcePath = AssetDatabase.GetAssetPath(source);
            if (!source || string.IsNullOrEmpty(sourcePath) || !sourcePath.EndsWith(".controller", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The original FX controller must be a saved Unity Animator Controller asset.");
            if (AssetDatabase.LoadAllAssetsAtPath(sourcePath).Any(asset => asset && EditorUtility.IsDirty(asset)))
                throw new InvalidOperationException("Save the original FX controller's edits before creating the atlas clone.");
            if (!AssetDatabase.CopyAsset(sourcePath, destinationAssetPath))
                throw new InvalidOperationException("Could not copy the original FX controller into the avatar output folder.");
            var copy = AssetDatabase.LoadAssetAtPath<AnimatorController>(destinationAssetPath);
            if (!copy) throw new InvalidOperationException("Unity could not load the copied FX controller.");
            return copy;
        }

        private sealed class MotionRewrite
        {
            private readonly string controllerPath;
            private readonly string folder;
            private readonly Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>> plan;
            private readonly Dictionary<long, AnimationClip> embedded;
            private readonly Dictionary<Motion, Motion> replacements = new Dictionary<Motion, Motion>();
            private readonly HashSet<AnimationClip> processed = new HashSet<AnimationClip>();

            internal MotionRewrite(string originalPath, string controllerPath, string folder,
                Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>> plan)
            {
                this.controllerPath = controllerPath;
                this.folder = folder;
                this.plan = plan;
                embedded = plan.Keys.Where(clip => AssetDatabase.GetAssetPath(clip) == originalPath).ToDictionary(LocalId, clip => clip);
            }

            internal void Apply()
            {
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(controllerPath))
                {
                    if (asset is Motion motion)
                    {
                        Replace(motion);
                        continue;
                    }
                    if (!(asset is AnimatorController || asset is AnimatorState || asset is AnimatorStateMachine)) continue;
                    using var serialized = new SerializedObject(asset);
                    using var property = serialized.GetIterator();
                    bool changed = false;
                    while (property.Next(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference || !(property.objectReferenceValue is Motion original)) continue;
                        var replacement = Replace(original);
                        if (replacement == original) continue;
                        property.objectReferenceValue = replacement;
                        changed = true;
                    }
                    if (changed) serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                if (processed.Count != plan.Count)
                    throw new InvalidOperationException("One or more retargeted clips could not be located in the copied FX controller.");
            }

            private Motion Replace(Motion motion)
            {
                if (!motion) return motion;
                if (replacements.TryGetValue(motion, out var replacement)) return replacement;
                replacements.Add(motion, motion);
                bool embeddedCopy = AssetDatabase.GetAssetPath(motion) == controllerPath;
                if (motion is AnimationClip clip)
                {
                    AnimationClip key = clip;
                    if (embeddedCopy && !embedded.TryGetValue(LocalId(clip), out key)) return motion;
                    if (!plan.TryGetValue(key, out var write)) return motion;

                    var destination = clip;
                    if (!embeddedCopy)
                    {
                        destination = Object.Instantiate(clip);
                        destination.name = clip.name;
                        string clipName = string.Concat(clip.name.Select(letter => char.IsLetterOrDigit(letter) || letter == '_' ? letter : '_'));
                        AssetDatabase.CreateAsset(destination, AssetDatabase.GenerateUniqueAssetPath(folder + "/" + clipName + ".anim"));
                    }
                    AnimationUtility.SetEditorCurves(destination, write.Keys.ToArray(), write.Values.ToArray());
                    EditorUtility.SetDirty(destination);
                    if (!embeddedCopy) AssetDatabase.SaveAssetIfDirty(destination);
                    replacements[motion] = destination;
                    processed.Add(key);
                    return destination;
                }

                if (!(motion is BlendTree tree)) return motion;
                var children = tree.children;
                bool changed = false;
                for (int i = 0; i < children.Length; i++)
                {
                    var child = Replace(children[i].motion);
                    if (child == children[i].motion) continue;
                    children[i].motion = child;
                    changed = true;
                }
                if (!changed) return motion;
                var destinationTree = tree;
                if (!embeddedCopy)
                {
                    destinationTree = Object.Instantiate(tree);
                    destinationTree.name = tree.name;
                    AssetDatabase.AddObjectToAsset(destinationTree, controllerPath);
                }
                destinationTree.children = children;
                EditorUtility.SetDirty(destinationTree);
                replacements[motion] = destinationTree;
                return destinationTree;
            }
        }

        private static bool IsVisibilityBinding(EditorCurveBinding binding) =>
            (binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive" && !string.IsNullOrEmpty(binding.path)) ||
            (binding.type != null && typeof(Renderer).IsAssignableFrom(binding.type) && binding.propertyName == "m_Enabled");

        private static bool TargetsRenderer(EditorCurveBinding binding, Renderer renderer, string path) =>
            binding.type == typeof(GameObject) ? path == binding.path || IsBelow(path, binding.path)
            : path == binding.path && binding.type.IsInstanceOfType(renderer);

        private static bool IsBelow(string path, string parent) => path?.StartsWith(parent + "/", StringComparison.Ordinal) == true;

        private static bool HasStaticGate(Renderer renderer, Transform root, Driver driver)
        {
            if (renderer.forceRenderingOff || (driver.IsBranch && !renderer.enabled)) return true;
            for (Transform node = renderer.transform; node && node != root; node = node.parent)
            {
                if (!node.gameObject.activeSelf && (!driver.IsBranch || AnimationUtility.CalculateTransformPath(node, root) != driver.Path))
                    return true;
            }
            return false;
        }

        private static AnimationCurve AsSteppedCurve(AnimationCurve original, float visibleValue, float hiddenValue)
        {
            var keys = original.keys;
            for (int i = 0; i < keys.Length; i++)
                keys[i].value = keys[i].value >= 0.5f ? visibleValue : hiddenValue;
            var result = new AnimationCurve(keys) { preWrapMode = original.preWrapMode, postWrapMode = original.postWrapMode };
            for (int i = 0; i < result.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(result, i, AnimationUtility.TangentMode.Constant);
                AnimationUtility.SetKeyRightTangentMode(result, i, AnimationUtility.TangentMode.Constant);
            }
            return result;
        }

        private static HashSet<AnimationClip> FindNonstandardLayerClips(AnimatorController controller)
        {
            var result = new HashSet<AnimationClip>();
            var layers = controller.layers;
            for (int i = 0; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (!layer.avatarMask && layer.blendingMode != AnimatorLayerBlendingMode.Additive) continue;
                int underlyingLayer = layer.syncedLayerIndex >= 0 ? layer.syncedLayerIndex : i;
                if (underlyingLayer >= layers.Length) continue;
                foreach (var state in FindStates(layers[underlyingLayer].stateMachine))
                    AddMotionClips(controller.GetStateEffectiveMotion(state, i), result, new HashSet<BlendTree>());
            }
            return result;
        }

        private static IEnumerable<AnimatorState> FindStates(AnimatorStateMachine machine)
        {
            if (!machine) yield break;
            foreach (var state in machine.states) yield return state.state;
            foreach (var child in machine.stateMachines)
            foreach (var state in FindStates(child.stateMachine)) yield return state;
        }

        private static void AddMotionClips(Motion motion, HashSet<AnimationClip> clips, HashSet<BlendTree> visited)
        {
            if (motion is AnimationClip clip) clips.Add(clip);
            else if (motion is BlendTree tree && visited.Add(tree))
                foreach (var child in tree.children) AddMotionClips(child.motion, clips, visited);
        }

        private static IEnumerable<AnimationClip> GetClips(RuntimeAnimatorController controller)
        {
            if (!controller) yield break;
            foreach (var clip in controller.animationClips)
                if (clip) yield return clip;
            if (!(controller is AnimatorOverrideController overrides)) yield break;
            var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
            overrides.GetOverrides(pairs);
            foreach (var pair in pairs)
            {
                if (pair.Key) yield return pair.Key;
                if (pair.Value) yield return pair.Value;
            }
        }

        private static RuntimeAnimatorController ReadFx(GameObject avatar, out bool masked)
        {
            masked = false;
            var descriptor = FindDescriptor(avatar);
            if (!descriptor) return null;
            using var serialized = new SerializedObject(descriptor);
            var layer = FindFxLayer(serialized);
            if (layer == null || serialized.FindProperty("customizeAnimationLayers")?.boolValue != true ||
                layer.FindPropertyRelative("isDefault")?.boolValue == true) return null;
            masked = layer.FindPropertyRelative("mask")?.objectReferenceValue != null;
            return layer.FindPropertyRelative("animatorController")?.objectReferenceValue as RuntimeAnimatorController;
        }

        private static void AssignFx(GameObject clone, AnimatorController controller)
        {
            var descriptor = FindDescriptor(clone);
            if (!descriptor) throw new InvalidOperationException("The cloned avatar has no VRChat avatar descriptor.");
            using var serialized = new SerializedObject(descriptor);
            var controllerProperty = FindFxLayer(serialized)?.FindPropertyRelative("animatorController");
            if (controllerProperty == null) throw new InvalidOperationException("The cloned avatar has no FX layer.");
            controllerProperty.objectReferenceValue = controller;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        internal static Component FindDescriptor(GameObject avatar) => !avatar ? null : avatar.GetComponents<Component>()
            .FirstOrDefault(component => component && component.GetType().FullName == "VRC.SDK3.Avatars.Components.VRCAvatarDescriptor");

        private static SerializedProperty FindFxLayer(SerializedObject descriptor)
        {
            var layers = descriptor.FindProperty("baseAnimationLayers");
            if (layers == null) return null;
            for (int i = 0; i < layers.arraySize; i++)
            {
                var layer = layers.GetArrayElementAtIndex(i);
                if (layer.FindPropertyRelative("type")?.intValue == 5) return layer; // VRCAvatarDescriptor.AnimLayerType.FX
            }
            return null;
        }

        private static long LocalId(Object asset)
        {
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out _, out long fileId)) return fileId;
            throw new InvalidOperationException("An embedded FX motion has no Unity asset identifier.");
        }
    }
}
