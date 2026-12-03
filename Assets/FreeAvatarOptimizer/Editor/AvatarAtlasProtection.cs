using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using Object = UnityEngine.Object;

namespace AvatarAtlas
{
    internal sealed class AvatarAtlasProtection
    {
        private sealed class RendererUse
        {
            public Renderer Renderer;
            public string Path;
            public string AtlasReason;
            public string MergeReason;
            public string InitialVisibilityReason;
            public bool RetargetAnimation;
        }

        private readonly Transform root;
        private readonly AvatarAtlasOutfitAnimation.Analysis outfits;
        private readonly AvatarAtlasSharedMaterialAnimation.Analysis sharedAnimation;
        private readonly Dictionary<Renderer, RendererUse> renderers = new Dictionary<Renderer, RendererUse>();
        private readonly Dictionary<Transform, string> paths = new Dictionary<Transform, string>();
        private readonly Dictionary<AnimationClip, EditorCurveBinding[]> bindings =
            new Dictionary<AnimationClip, EditorCurveBinding[]>();
        public AvatarAtlasProtection(GameObject avatar, AvatarAtlasOutfitAnimation.Analysis outfits,
            AvatarAtlasSharedMaterialAnimation.Analysis sharedAnimation)
        {
            root = avatar.transform;
            this.outfits = outfits;
            this.sharedAnimation = sharedAnimation;
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                var use = new RendererUse
                {
                    Renderer = renderer,
                    Path = GetPath(renderer.transform)
                };
                renderers.Add(renderer, use);
                if (renderer.TryGetComponent<Cloth>(out _))
                    Protect(use, "Unity Cloth uses the original vertex layout", true);
                bool nativeVisibility = outfits.VisibilityDriverPath(renderer) != null;
                if ((!renderer.enabled && !nativeVisibility) || renderer.forceRenderingOff)
                    use.InitialVisibilityReason = "Renderer starts disabled";
                for (var node = renderer.transform; node != root; node = node.parent)
                {
                    if (!node.gameObject.activeSelf)
                    {
                        if (!nativeVisibility)
                            use.InitialVisibilityReason ??= "Renderer starts inactive";
                        break;
                    }
                }
            }

            foreach (var component in avatar.GetComponentsInChildren<Component>(true))
            {
                if (component != null && !(component is Transform || component is Renderer || component is MeshFilter))
                    Scan(component);
            }
        }

        public string AtlasBlocker(Renderer renderer) => renderers.TryGetValue(renderer, out var use) ? use.AtlasReason : null;

        public string MergeBlocker(Renderer renderer) => renderers.TryGetValue(renderer, out var use)
            ? use.AtlasReason ?? use.MergeReason ?? use.InitialVisibilityReason
            : null;
        public bool RetargetAnimation(Renderer renderer) => renderers.TryGetValue(renderer, out var use) && use.RetargetAnimation;

        private static void Protect(RendererUse use, string reason, bool atlas = false)
        {
            if (atlas)
                use.AtlasReason ??= reason;
            else
                use.MergeReason ??= reason;
        }

        private void ProtectTarget(Transform target, string reason, bool subtree = false, bool atlas = false)
        {
            if (target == null) return;
            foreach (var use in renderers.Values)
            {
                var node = use.Renderer.transform;
                if (node == target || (subtree && node.IsChildOf(target)))
                    Protect(use, reason, atlas);
            }
        }

        private void Scan(Component component)
        {
            var type = component.GetType();
            var name = type.Name;
            var modular = type.Namespace?.StartsWith("nadena.dev.modular_avatar.", StringComparison.Ordinal) == true;
            var fury = type.Namespace?.StartsWith("VF.", StringComparison.Ordinal) == true;
            var meshEditor = IsAvatarOptimizerMeshEditor(type);
            var owner = component.transform;
            var label = modular ? "Modular Avatar " + ObjectNames.NicifyVariableName(name.Replace("ModularAvatar", ""))
                : fury ? "VRCFury " + ObjectNames.NicifyVariableName(name.Replace("VRCFury", ""))
                : ObjectNames.NicifyVariableName(name);
            var componentDependency = "Used by " + label.TrimEnd();

            using var serialized = new SerializedObject(component);
            var motionRoot = owner;
            if (modular)
            {
                motionRoot = ScanModularAvatar(name, serialized, owner, componentDependency);
            }
            else if (fury && name == "VRCFuryHapticPlug" && IsTrue(serialized.FindProperty("autoRenderer")))
            {
                // VRCFury can select an auto renderer by bone weights anywhere in the avatar.
                ProtectTarget(root, "VRCFury automatically selects a renderer for a haptic plug", true, true);
            }
            else if (meshEditor)
            {
                ProtectTarget(owner, componentDependency, atlas: true);
            }
            else if (component is MonoBehaviour && !fury && name != "VRCAvatarDescriptor" && name != "PipelineManager")
            {
                ProtectTarget(owner, componentDependency);
            }

            if (owner != root && (component is Rigidbody || component is ArticulationBody || component is IConstraint
                || name == "VRCStation" || type.Namespace?.StartsWith("VRC.SDK3.Dynamics.Constraint", StringComparison.Ordinal) == true))
            {
                ProtectTarget(owner, componentDependency, true);
            }
            if (name == "VRCPhysBone")
            {
                var bone = GetTarget(serialized.FindProperty("rootTransform")) ?? owner;
                if (bone != root) ProtectTarget(bone, "Renderer is under a PhysBone hierarchy", true);
            }
            if (component is Animator animator)
            {
                ScanHumanoid(animator);
            }
            else if (component is Animation legacy)
            {
                TrackMotion(legacy.clip, owner);
                foreach (AnimationState state in legacy)
                    TrackMotion(state.clip, owner);
            }

            using var property = serialized.GetIterator();
            var seenManagedReferences = new HashSet<long>();
            var enterChildren = true;
            while (property.Next(enterChildren))
            {
                enterChildren = true;
                if (property.propertyType == SerializedPropertyType.ManagedReference)
                {
                    enterChildren = seenManagedReferences.Add(property.managedReferenceId);
                    if (fury && enterChildren) ScanFuryFeature(property, owner);
                }

                if (modular && property.propertyType == SerializedPropertyType.String && property.name == "referencePath")
                {
                    var reference = ParentOf(property);
                    var target = ResolveModularReference(reference);
                    switch (name)
                    {
                        case "ModularAvatarMaterialSetter":
                        case "ModularAvatarMeshCutter":
                            ProtectTarget(target, componentDependency, atlas: true);
                            break;
                        case "ModularAvatarObjectToggle":
                        case "ModularAvatarReactiveMove":
                        case "ModularAvatarReplaceObject":
                        case "ModularAvatarMoveTo":
                            if (target != root) ProtectTarget(target, componentDependency, true);
                            break;
                        case "ModularAvatarBlendshapeSync":
                        case "ModularAvatarShapeChanger":
                            ProtectTarget(target, componentDependency);
                            break;
                    }
                }

                if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                var referenceObject = property.objectReferenceValue;
                if (referenceObject is Renderer renderer && renderers.TryGetValue(renderer, out var use))
                    Protect(use, componentDependency, meshEditor || (fury && name == "VRCFuryHapticPlug"));
                if (referenceObject is MeshFilter filter)
                    ProtectTarget(filter.transform, componentDependency, atlas: meshEditor);

                // VRCFury's wrappers handle motion root and path rewrite rules separately.
                if (!fury)
                {
                    bool directFx = motionRoot == root && name == "VRCAvatarDescriptor" && referenceObject &&
                        referenceObject == outfits.Controller && property.propertyPath.StartsWith("baseAnimationLayers.", StringComparison.Ordinal);
                    TrackMotion(referenceObject, motionRoot, directFx: directFx);
                }
            }
        }

        private Transform ScanModularAvatar(string name, SerializedObject serialized, Transform owner, string reason)
        {
            switch (name)
            {
                case "ModularAvatarMergeAnimator":
                case "ModularAvatarMergeBlendTree":
                    var mode = serialized.FindProperty("pathMode") ?? serialized.FindProperty("PathMode");
                    var relativeRoot = serialized.FindProperty("relativePathRoot") ?? serialized.FindProperty("RelativePathRoot");
                    return mode?.enumValueIndex == 1 ? root : ResolveModularReference(relativeRoot) ?? owner;
                case "ModularAvatarMaterialSwap":
                    var swapRoot = ResolveModularReference(serialized.FindProperty("m_root")) ?? root;
                    var swaps = serialized.FindProperty("m_swaps");
                    if (swaps == null) break;
                    var materials = new HashSet<Material>();
                    for (var i = 0; i < swaps.arraySize; i++)
                        materials.Add(swaps.GetArrayElementAtIndex(i).FindPropertyRelative("From")?.objectReferenceValue as Material);
                    foreach (var use in renderers.Values)
                        if (use.Renderer.transform.IsChildOf(swapRoot) && use.Renderer.sharedMaterials.Any(materials.Contains))
                            Protect(use, reason, true);
                    break;
                case "ModularAvatarBlendshapeSync":
                    ProtectTarget(owner, reason);
                    break;
                case "ModularAvatarReplaceObject":
                case "ModularAvatarOutfitRoot":
                case "ModularAvatarPlatformFilter":
                case "ModularAvatarVisibleHeadAccessory":
                case "ModularAvatarWorldFixedObject":
                case "ModularAvatarWorldScaleObject":
                case "ModularAvatarMoveTo":
                case "ModularAvatarBoneProxy":
                case "ModularAvatarScaleAdjuster":
                case "MAMoveIndependently":
                case "ModularAvatarMeshSettings":
                case "ModularAvatarMergeArmature":
                case "RemoveVertexColor":
                    if (owner != root) ProtectTarget(owner, reason, true);
                    break;
            }
            return owner;
        }

        private void ScanFuryFeature(SerializedProperty property, Transform owner)
        {
            var fullType = property.managedReferenceFullTypename;
            if (string.IsNullOrEmpty(fullType)) return;
            var name = fullType.Substring(fullType.LastIndexOf('.') + 1);
            var reason = "VRCFury " + ObjectNames.NicifyVariableName(name);
            switch (name)
            {
                case "FullController":
                    var baseObject = GetTarget(property.FindPropertyRelative("rootObjOverride")) ?? owner;
                    var remaps = property.FindPropertyRelative("rewriteBindings");
                    var remapCount = remaps?.arraySize ?? 0;
                    var rootBindingsApplyToAvatar = IsTrue(property.FindPropertyRelative("rootBindingsApplyToAvatar"));
                    var controllers = property.FindPropertyRelative("controllers");
                    var count = controllers?.arraySize ?? 0;
                    for (var i = 0; i < count; i++)
                    {
                        var controller = controllers.GetArrayElementAtIndex(i).FindPropertyRelative("controller");
                        TrackMotion(ResolveFuryAsset(controller), baseObject, true, remapCount > 0 ? remaps : null, rootBindingsApplyToAvatar);
                    }
                    TrackMotion(ResolveFuryAsset(property.FindPropertyRelative("controller")), baseObject, true, remaps, rootBindingsApplyToAvatar);
                    if (!string.IsNullOrEmpty(property.FindPropertyRelative("toggleParam")?.stringValue) && baseObject != root)
                        ProtectTarget(baseObject, "VRCFury controller toggles this object branch", true);
                    break;
                case "AnimationClipAction":
                    TrackMotion(ResolveFuryAsset(property.FindPropertyRelative("clip")), owner, true);
                    break;
                case "MaterialAction":
                case "MaterialPropertyAction":
                case "PoiyomiUVTileAction":
                case "FlipbookAction":
                case "ShaderInventoryAction":
                    if (IsTrue(property.FindPropertyRelative("affectAllMeshes")))
                        ProtectTarget(root, reason, true, true);
                    else
                    {
                        ProtectTarget(GetTarget(property.FindPropertyRelative("renderer")), reason, atlas: true);
                        ProtectTarget(GetTarget(property.FindPropertyRelative("renderer2")), reason, atlas: true);
                        ProtectTarget(GetTarget(property.FindPropertyRelative("obj")), reason, atlas: true);
                    }
                    break;
                case "ObjectToggleAction":
                case "ScaleAction":
                case "WorldDropAction":
                    var actionTarget = GetTarget(property.FindPropertyRelative("obj")) ?? owner;
                    if (actionTarget != root) ProtectTarget(actionTarget, reason, true);
                    break;
                case "ObjectState":
                    var states = property.FindPropertyRelative("states");
                    var stateCount = states?.arraySize ?? 0;
                    for (var i = 0; i < stateCount; i++)
                    {
                        var target = GetTarget(states.GetArrayElementAtIndex(i).FindPropertyRelative("obj"));
                        if (target != root) ProtectTarget(target, reason, true);
                    }
                    break;
                case "DeleteDuringUpload":
                case "ShowInFirstPerson":
                case "HeadChopHead":
                case "WorldConstraint":
                case "BoneConstraint":
                case "ArmatureLink":
                case "SecurityRestricted":
                case "BoundingBoxFix2":
                case "AnchorOverrideFix2":
                    if (owner != root) ProtectTarget(owner, reason, true);
                    break;
                case "BlendShapeLink":
                case "BlendShapeAction":
                case "Blinking":
                case "Talking":
                case "Visemes":
                    // These actions may resolve renderers by blend shape name or generate new facial bindings.
                    foreach (var use in renderers.Values)
                        if (use.Renderer is SkinnedMeshRenderer skin && skin.sharedMesh != null && skin.sharedMesh.blendShapeCount > 0)
                            Protect(use, reason);
                    break;
            }
        }

        private void ScanHumanoid(Animator animator)
        {
            if (animator.transform != root)
                ProtectTarget(animator.transform, "Renderer is in a nested Animator hierarchy", true);
            if (!animator.isHuman || animator.avatar == null || !animator.avatar.isValid) return;
            for (var i = 0; i < (int)HumanBodyBones.LastBone; i++)
            {
                var bone = animator.GetBoneTransform((HumanBodyBones)i);
                if (bone != root) ProtectTarget(bone, "Renderer is parented to a humanoid bone", true);
            }
        }

        private void TrackMotion(Object motion, Transform owner, bool fury = false, SerializedProperty pathRemaps = null,
            bool rootBindingsApplyToAvatar = false, bool directFx = false)
        {
            if (motion is AnimatorOverrideController overrides)
            {
                var clips = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                overrides.GetOverrides(clips);
                foreach (var pair in clips)
                    TrackMotion(pair.Value ?? pair.Key, owner, fury, pathRemaps, rootBindingsApplyToAvatar, directFx);
            }
            else if (motion is RuntimeAnimatorController controller)
            {
                foreach (var clip in controller.animationClips)
                    TrackMotion(clip, owner, fury, pathRemaps, rootBindingsApplyToAvatar, directFx);
            }
            else if (motion is BlendTree blendTree)
            {
                foreach (var child in blendTree.children)
                    TrackMotion(child.motion, owner, fury, pathRemaps, rootBindingsApplyToAvatar, directFx);
            }
            else if (motion is AnimationClip clip)
            {
                if (owner == null || !owner.IsChildOf(root)) return;
                if (!bindings.TryGetValue(clip, out var clipBindings))
                {
                    clipBindings = AnimationUtility.GetCurveBindings(clip)
                        .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)).ToArray();
                    bindings.Add(clip, clipBindings);
                }
                foreach (var binding in clipBindings)
                {
                    var path = pathRemaps == null ? binding.path : RewriteFuryPath(binding.path, pathRemaps);
                    if (path == null) continue;
                    if (fury && (path.StartsWith("/", StringComparison.Ordinal) || (path.Length == 0 && rootBindingsApplyToAvatar)))
                        TrackBinding(binding, path.TrimStart('/'), clip, directFx);
                    else
                    {
                        for (var scope = owner; scope != null; scope = scope.parent)
                        {
                            var prefix = GetPath(scope);
                            var absolutePath = JoinPath(prefix, path);
                            if (absolutePath != null) TrackBinding(binding, absolutePath, clip, directFx);
                            if (!fury || scope == root) break;
                        }
                    }
                }
            }
        }

        private string GetPath(Transform node)
        {
            if (!paths.TryGetValue(node, out var path))
            {
                path = AnimationUtility.CalculateTransformPath(node, root);
                paths.Add(node, path);
            }
            return path;
        }

        private void TrackBinding(EditorCurveBinding binding, string path, AnimationClip clip, bool directFx)
        {
            var type = binding.type;
            if (type == null) return;
            if (type == typeof(GameObject) || type == typeof(Transform) || type == typeof(RectTransform))
            {
                if (path.Length == 0) return;
                foreach (var use in renderers.Values)
                    if (use.Path == path || use.Path.StartsWith(path + "/", StringComparison.Ordinal))
                    {
                        if (directFx && outfits.CanRewrite(use.Renderer, clip, binding, path))
                            use.RetargetAnimation = true;
                        else
                            Protect(use, $"Object branch animated in {clip.name}");
                    }
            }
            else if (type == typeof(MeshFilter) || typeof(Renderer).IsAssignableFrom(type))
            {
                var property = binding.propertyName ?? "";
                var useOriginalMesh = property.StartsWith("m_Materials", StringComparison.Ordinal)
                    || property.StartsWith("material.", StringComparison.Ordinal)
                    || property.StartsWith("m_Mesh", StringComparison.Ordinal);
                foreach (var use in renderers.Values)
                    if (use.Path == path && (type == typeof(MeshFilter) ? use.Renderer is MeshRenderer : type.IsInstanceOfType(use.Renderer)))
                    {
                        if (directFx && (outfits.CanRewrite(use.Renderer, clip, binding, path) ||
                            sharedAnimation.IsSupportedBinding(use.Renderer, clip, binding, path, directFx)))
                            use.RetargetAnimation = true;
                        else
                            Protect(use, useOriginalMesh ? $"Material or mesh animated in {clip.name}" : $"Renderer animated in {clip.name}", useOriginalMesh);
                    }
            }
        }

        private Transform ResolveModularReference(SerializedProperty reference)
        {
            var path = reference?.FindPropertyRelative("referencePath")?.stringValue;
            if (string.IsNullOrEmpty(path)) return null;
            var target = GetTarget(reference.FindPropertyRelative("targetObject"));
            if (target != null && target.IsChildOf(root)) return target;
            return path == "$$$AVATAR_ROOT$$$" ? root : root.Find(path);
        }

        private static Object ResolveFuryAsset(SerializedProperty reference)
        {
            var direct = reference?.FindPropertyRelative("objRef")?.objectReferenceValue;
            if (direct != null) return direct;
            var id = reference?.FindPropertyRelative("id")?.stringValue;
            var parts = id?.Split(':');
            var guid = parts != null && parts.Length > 0 && !string.IsNullOrEmpty(parts[0])
                ? parts[0] : reference?.FindPropertyRelative("guid")?.stringValue;
            if (string.IsNullOrEmpty(guid)) return null;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return null;
            var localId = reference?.FindPropertyRelative("fileID")?.longValue ?? 0;
            if (parts != null && parts.Length > 1 && long.TryParse(parts[1], out var parsedId)) localId = parsedId;
            var assets = AssetDatabase.LoadAllAssetsAtPath(path).Where(asset => asset is Motion || asset is RuntimeAnimatorController);
            return localId == 0 ? assets.FirstOrDefault() : assets.FirstOrDefault(asset =>
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out _, out long fileId) && fileId == localId);
        }

        private static string RewriteFuryPath(string path, SerializedProperty remaps)
        {
            if (path == null) return null;
            for (var i = 0; i < remaps.arraySize; i++)
            {
                var remap = remaps.GetArrayElementAtIndex(i);
                var from = TrimPathEnd(remap.FindPropertyRelative("from")?.stringValue);
                var to = TrimPathEnd(remap.FindPropertyRelative("to")?.stringValue);
                if (from.Length > 0 && path != from && !path.StartsWith(from + "/", StringComparison.Ordinal)) continue;
                if (IsTrue(remap.FindPropertyRelative("delete"))) return null;
                var rest = from.Length == 0 ? path : path == from ? "" : path.Substring(from.Length + 1);
                if (rest.Length == 0) path = to;
                else if (to.Length == 0 || rest.StartsWith("/", StringComparison.Ordinal)) path = rest;
                else path = to == "/" ? to + rest : to + "/" + rest;
            }
            return path;
        }

        private static string TrimPathEnd(string path) => string.IsNullOrEmpty(path) || path == "/" ? path ?? "" : path.TrimEnd('/');

        private static string JoinPath(string prefix, string path)
        {
            if (path.Length == 0) return prefix;
            if (path.IndexOf("./", StringComparison.Ordinal) < 0 && path != "." && path != "..")
                return prefix.Length == 0 ? path : prefix + "/" + path;
            var parts = prefix.Length == 0 ? new List<string>() : new List<string>(prefix.Split('/'));
            foreach (var part in path.Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count == 0) return null;
                    parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(part);
            }
            return string.Join("/", parts);
        }

        private static SerializedProperty ParentOf(SerializedProperty property)
        {
            var separator = property.propertyPath.LastIndexOf('.');
            return separator > 0 ? property.serializedObject.FindProperty(property.propertyPath.Substring(0, separator)) : null;
        }

        private static bool IsTrue(SerializedProperty property) => property != null && property.boolValue;

        private static Transform GetTarget(SerializedProperty property)
        {
            if (property?.propertyType != SerializedPropertyType.ObjectReference) return null;
            return property.objectReferenceValue is GameObject gameObject ? gameObject.transform
                : (property.objectReferenceValue as Component)?.transform;
        }

        private static bool IsAvatarOptimizerMeshEditor(Type type)
        {
            for (; type != null; type = type.BaseType)
                if (type.FullName == "Anatawa12.AvatarOptimizer.EditSkinnedMeshComponent") return true;
            return false;
        }
    }
}
