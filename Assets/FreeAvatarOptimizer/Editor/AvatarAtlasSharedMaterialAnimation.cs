using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace AvatarAtlas
{
    internal static class AvatarAtlasSharedMaterialAnimation
    {
        private const string Backlight = "_UseBacklight";
        private const string MaterialBinding = "material." + Backlight;
        private const string BlendShapePrefix = "blendShape.";

        private enum MaterialEffect { Unsupported, Inert, Backlight }

        private sealed class Track
        {
            internal AnimationClip Clip;
            internal EditorCurveBinding Binding;
            internal AnimationCurve Curve;
        }

        private sealed class RendererUse
        {
            internal Renderer Renderer;
            internal string Path;
            internal MaterialEffect Effect;
            internal bool HasMaterialSwap;
            internal readonly List<Track> Tracks = new List<Track>();
        }

        private sealed class Destination
        {
            internal Renderer Anchor;
            internal IReadOnlyDictionary<string, string> BlendShapeNames;
        }

        internal sealed class Analysis
        {
            private readonly GameObject sourceRoot;
            private readonly AnimatorController controller;
            private readonly Dictionary<Renderer, RendererUse> uses = new Dictionary<Renderer, RendererUse>();
            private readonly Dictionary<Renderer, Destination> destinations = new Dictionary<Renderer, Destination>();

            internal Analysis(GameObject avatar)
            {
                sourceRoot = avatar;
                var fx = ReadFx(avatar, out bool masked);
                controller = !masked ? fx as AnimatorController : null;
                if (!controller || !AssetDatabase.GetAssetPath(controller).EndsWith(".controller", StringComparison.OrdinalIgnoreCase))
                    return;

                foreach (Renderer renderer in avatar.GetComponentsInChildren<Renderer>(true))
                    uses.Add(renderer, new RendererUse
                    {
                        Renderer = renderer,
                        Path = AnimationUtility.CalculateTransformPath(renderer.transform, avatar.transform),
                        Effect = EffectOf(renderer)
                    });
                var byPath = uses.Values.GroupBy(use => use.Path).ToDictionary(group => group.Key, group => group.ToArray(),
                    StringComparer.Ordinal);
                var restrictedClips = FindRestrictedClips(controller);
                foreach (AnimationClip clip in controller.animationClips.Where(clip => clip).Distinct())
                {
                    foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                    {
                        if (binding.propertyName == null || !binding.propertyName.StartsWith("m_Materials", StringComparison.Ordinal) ||
                            !byPath.TryGetValue(binding.path, out RendererUse[] matches)) continue;
                        foreach (RendererUse use in matches)
                            if (binding.type != null && binding.type.IsInstanceOfType(use.Renderer)) use.HasMaterialSwap = true;
                    }

                    if (restrictedClips.Contains(clip) || !EditorUtility.IsPersistent(clip) || EditorUtility.IsDirty(clip)) continue;
                    foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip))
                    {
                        if (!byPath.TryGetValue(binding.path, out RendererUse[] matches) || matches.Length != 1) continue;
                        RendererUse use = matches[0];
                        if (binding.type == null || binding.type != use.Renderer.GetType() ||
                            binding.propertyName != MaterialBinding && !HasBlendShape(use.Renderer, binding.propertyName)) continue;
                        AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                        if (curve == null || curve.length == 0) continue;
                        use.Tracks.Add(new Track { Clip = clip, Binding = binding, Curve = curve });
                    }
                }
            }

            internal bool IsSupportedBinding(Renderer renderer, AnimationClip clip, EditorCurveBinding binding,
                string resolvedPath, bool directFx)
            {
                if (!directFx || !uses.TryGetValue(renderer, out RendererUse use) || use.Path != resolvedPath ||
                    !use.Tracks.Any(track => track.Clip == clip && track.Binding.Equals(binding))) return false;
                return binding.propertyName != MaterialBinding || !use.HasMaterialSwap && use.Effect != MaterialEffect.Unsupported;
            }

            internal bool CanCombine(Renderer a, Renderer b)
            {
                if (a == b) return true;
                Track[] first = MaterialTracks(a);
                Track[] second = MaterialTracks(b);
                if (first.Length != second.Length) return false;
                foreach (Track track in first)
                {
                    Track match = second.FirstOrDefault(other => other.Clip == track.Clip &&
                        other.Binding.propertyName == track.Binding.propertyName);
                    if (match == null || !Equal(track.Curve, match.Curve)) return false;
                }
                return true;
            }

            internal void Preserve(Renderer source, Renderer anchor, IReadOnlyDictionary<string, string> blendShapeNames = null)
            {
                if (!source || !anchor || !uses.TryGetValue(source, out RendererUse use) ||
                    !use.Tracks.Any(track => IsLive(use, track))) return;
                if (destinations.ContainsKey(source))
                    throw new InvalidOperationException("One source renderer was assigned more than one animation destination.");
                destinations.Add(source, new Destination { Anchor = anchor, BlendShapeNames = blendShapeNames });
            }

            internal Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>> BuildPlan(GameObject clone)
            {
                var plan = new Dictionary<AnimationClip, Dictionary<EditorCurveBinding, AnimationCurve>>();
                if (destinations.Count == 0) return plan;
                if (!clone || clone == sourceRoot || !controller || ReadFx(clone, out bool masked) != controller || masked)
                    throw new InvalidOperationException("The clone no longer has the original unmasked FX controller.");

                foreach (var mapping in destinations)
                {
                    RendererUse source = uses[mapping.Key];
                    Destination destination = mapping.Value;
                    Renderer anchor = destination.Anchor;
                    if (!anchor || !anchor.transform.IsChildOf(clone.transform))
                        throw new InvalidOperationException("An animated mesh's destination disappeared during optimization.");
                    string path = AnimationUtility.CalculateTransformPath(anchor.transform, clone.transform);
                    foreach (Track track in source.Tracks.Where(track => IsLive(source, track)))
                    {
                        EditorCurveBinding target = track.Binding;
                        target.path = path;
                        target.type = anchor.GetType();
                        if (target.propertyName == MaterialBinding)
                        {
                            if (EffectOf(anchor) != MaterialEffect.Backlight)
                                throw new InvalidOperationException("The combined renderer no longer exposes lilToon's Backlight property.");
                        }
                        else
                        {
                            string shape = track.Binding.propertyName.Substring(BlendShapePrefix.Length);
                            if (destination.BlendShapeNames != null && destination.BlendShapeNames.TryGetValue(shape, out string name))
                                shape = name;
                            target.propertyName = BlendShapePrefix + shape;
                            if (!HasBlendShape(anchor, target.propertyName))
                                throw new InvalidOperationException("The combined renderer is missing animated shape " + shape + ".");
                        }

                        if (target.Equals(track.Binding)) continue;
                        var existing = AnimationUtility.GetEditorCurve(track.Clip, target);
                        if (existing != null && !Equal(existing, track.Curve))
                            throw new InvalidOperationException("An FX clip already has a different curve for " + target.propertyName + " on " + path + ".");
                        if (!plan.TryGetValue(track.Clip, out var edits))
                        {
                            edits = new Dictionary<EditorCurveBinding, AnimationCurve>();
                            plan.Add(track.Clip, edits);
                        }
                        if (existing == null) AddEdit(edits, target, track.Curve);
                        AddEdit(edits, track.Binding, null);
                    }
                }
                return plan;
            }

            private Track[] MaterialTracks(Renderer renderer)
            {
                if (!uses.TryGetValue(renderer, out RendererUse use) || use.Effect != MaterialEffect.Backlight || use.HasMaterialSwap)
                    return Array.Empty<Track>();
                return use.Tracks.Where(track => track.Binding.propertyName == MaterialBinding).ToArray();
            }
        }

        internal static Analysis Analyze(GameObject avatar) => new Analysis(avatar);

        private static bool IsLive(RendererUse use, Track track) => track.Binding.propertyName != MaterialBinding ||
            use.Effect == MaterialEffect.Backlight && !use.HasMaterialSwap;

        private static MaterialEffect EffectOf(Renderer renderer)
        {
            bool backlight = false;
            foreach (Material material in renderer.sharedMaterials)
            {
                if (!material || !material.HasProperty(Backlight)) continue;
                if (!material.shader || !IsFullLilToon(material.shader.name)) return MaterialEffect.Unsupported;
                backlight = true;
            }
            return backlight ? MaterialEffect.Backlight : MaterialEffect.Inert;
        }

        private static bool IsFullLilToon(string shaderName) =>
            shaderName.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0 &&
            shaderName.IndexOf("Lite", StringComparison.OrdinalIgnoreCase) < 0 &&
            shaderName.IndexOf("Gem", StringComparison.OrdinalIgnoreCase) < 0;

        private static bool HasBlendShape(Renderer renderer, string property) =>
            property != null && property.StartsWith(BlendShapePrefix, StringComparison.Ordinal) &&
            renderer is SkinnedMeshRenderer skinned && skinned.sharedMesh &&
            skinned.sharedMesh.GetBlendShapeIndex(property.Substring(BlendShapePrefix.Length)) >= 0;

        private static bool Equal(AnimationCurve a, AnimationCurve b)
        {
            if (a == null || b == null) return a == b;
            if (a.length != b.length || a.preWrapMode != b.preWrapMode || a.postWrapMode != b.postWrapMode) return false;
            for (int i = 0; i < a.length; i++)
            {
                Keyframe first = a[i];
                Keyframe second = b[i];
                if (!first.time.Equals(second.time) || !first.value.Equals(second.value) ||
                    !first.inTangent.Equals(second.inTangent) || !first.outTangent.Equals(second.outTangent) ||
                    !first.inWeight.Equals(second.inWeight) || !first.outWeight.Equals(second.outWeight) ||
                    first.weightedMode != second.weightedMode ||
                    AnimationUtility.GetKeyLeftTangentMode(a, i) != AnimationUtility.GetKeyLeftTangentMode(b, i) ||
                    AnimationUtility.GetKeyRightTangentMode(a, i) != AnimationUtility.GetKeyRightTangentMode(b, i) ||
                    AnimationUtility.GetKeyBroken(a, i) != AnimationUtility.GetKeyBroken(b, i)) return false;
            }
            return true;
        }

        private static void AddEdit(Dictionary<EditorCurveBinding, AnimationCurve> edits, EditorCurveBinding binding,
            AnimationCurve curve)
        {
            if (edits.TryGetValue(binding, out AnimationCurve other) && !Equal(curve, other))
                throw new InvalidOperationException("Merged FX curves disagree on " + binding.path + " · " + binding.propertyName + ".");
            edits[binding] = curve;
        }

        private static HashSet<AnimationClip> FindRestrictedClips(AnimatorController controller)
        {
            var restricted = new HashSet<AnimationClip>();
            AnimatorControllerLayer[] layers = controller.layers;
            for (int index = 0; index < layers.Length; index++)
            {
                AnimatorControllerLayer layer = layers[index];
                if (!layer.avatarMask && layer.syncedLayerIndex < 0) continue;
                int source = layer.syncedLayerIndex >= 0 ? layer.syncedLayerIndex : index;
                if (source >= layers.Length || !layers[source].stateMachine)
                {
                    restricted.UnionWith(controller.animationClips);
                    continue;
                }
                var pending = new Stack<AnimatorStateMachine>();
                var visited = new HashSet<AnimatorStateMachine>();
                pending.Push(layers[source].stateMachine);
                while (pending.Count > 0)
                {
                    AnimatorStateMachine machine = pending.Pop();
                    if (!machine || !visited.Add(machine)) continue;
                    foreach (ChildAnimatorState state in machine.states)
                    {
                        if (!state.state) continue;
                        CollectClips(state.state.motion, restricted);
                        CollectClips(controller.GetStateEffectiveMotion(state.state, index), restricted);
                    }
                    foreach (ChildAnimatorStateMachine child in machine.stateMachines) pending.Push(child.stateMachine);
                }
            }
            return restricted;
        }

        private static void CollectClips(Motion root, HashSet<AnimationClip> clips)
        {
            var pending = new Stack<Motion>();
            var visited = new HashSet<Motion>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                Motion motion = pending.Pop();
                if (!motion || !visited.Add(motion)) continue;
                if (motion is AnimationClip clip) clips.Add(clip);
                else if (motion is BlendTree tree)
                    foreach (ChildMotion child in tree.children) pending.Push(child.motion);
            }
        }

        private static RuntimeAnimatorController ReadFx(GameObject avatar, out bool masked)
        {
            masked = false;
            var descriptor = AvatarAtlasOutfitAnimation.FindDescriptor(avatar);
            if (!descriptor) return null;
            using var serialized = new SerializedObject(descriptor);
            SerializedProperty layers = serialized.FindProperty("baseAnimationLayers");
            if (serialized.FindProperty("customizeAnimationLayers")?.boolValue != true || layers == null) return null;
            for (int i = 0; i < layers.arraySize; i++)
            {
                SerializedProperty layer = layers.GetArrayElementAtIndex(i);
                if (layer.FindPropertyRelative("type")?.intValue != 5 || layer.FindPropertyRelative("isDefault")?.boolValue == true)
                    continue;
                masked = layer.FindPropertyRelative("mask")?.objectReferenceValue != null;
                return layer.FindPropertyRelative("animatorController")?.objectReferenceValue as RuntimeAnimatorController;
            }
            return null;
        }
    }
}
