using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AvatarAtlas
{
    internal static class AvatarAtlasOutfitControls
    {
        private const string ParametersClass = "VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters";
        private const string MenuClass = "VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu";

        internal sealed class Outfit
        {
            internal readonly string Label;
            internal readonly int Index;
            internal readonly bool DefaultVisible;
            internal readonly string ShaderProperty;
            internal readonly float VisibleValue;
            internal readonly float HiddenValue;
            internal readonly string ObjectPath;

            internal Outfit(string label, int index, bool defaultVisible, string shaderProperty,
                float visibleValue, float hiddenValue, string objectPath = null)
            {
                Label = string.IsNullOrWhiteSpace(label) ? "Outfit " + index : label.Trim();
                Index = index;
                DefaultVisible = defaultVisible;
                ShaderProperty = shaderProperty;
                VisibleValue = visibleValue;
                HiddenValue = hiddenValue;
                ObjectPath = objectPath;
            }
        }

        internal static bool CanCreate(GameObject root)
        {
            return AvatarAtlasOutfitAnimation.FindDescriptor(root) &&
                FindSdkType(ParametersClass) != null && FindSdkType(MenuClass) != null;
        }

        internal static void Create(GameObject cloneRoot, Renderer anchor, IReadOnlyList<Outfit> groups, string folder)
        {
            if (groups == null || groups.Count == 0) return;
            if (!cloneRoot || !anchor || !anchor.transform.IsChildOf(cloneRoot.transform))
                throw new InvalidOperationException("The outfit renderer is outside the cloned avatar.");
            if (!AssetDatabase.IsValidFolder(folder))
                throw new InvalidOperationException("The outfit controls need an existing output folder.");

            var descriptor = AvatarAtlasOutfitAnimation.FindDescriptor(cloneRoot);
            var parameterType = FindSdkType(ParametersClass);
            var menuType = FindSdkType(MenuClass);
            if (!descriptor || parameterType == null || menuType == null)
                throw new InvalidOperationException("Creating outfit menus requires a VRChat Avatar Descriptor and the VRChat Avatars SDK.");

            Material[] materials = anchor.sharedMaterials;
            if (materials.Length != 1 || !materials[0] || groups.Any(group => group == null || group.Index < 1 ||
                string.IsNullOrEmpty(group.ShaderProperty) || !materials[0].HasProperty(group.ShaderProperty) ||
                float.IsNaN(group.VisibleValue) || float.IsInfinity(group.VisibleValue) ||
                float.IsNaN(group.HiddenValue) || float.IsInfinity(group.HiddenValue) || group.HiddenValue == group.VisibleValue) ||
                groups.Select(group => group.Index).Distinct().Count() != groups.Count ||
                groups.Select(group => group.ShaderProperty).Distinct(StringComparer.Ordinal).Count() != groups.Count)
                throw new InvalidOperationException("Outfits must use distinct visibility properties on one atlas material.");

            string anchorPath = AnimationUtility.CalculateTransformPath(anchor.transform, cloneRoot.transform);
            foreach (Outfit group in groups)
            {
                string path = group.ObjectPath;
                if (!string.IsNullOrEmpty(path) && (!cloneRoot.transform.Find(path) ||
                    anchorPath == path || anchorPath.StartsWith(path + "/", StringComparison.Ordinal)))
                    throw new InvalidOperationException(group.Label + " cannot switch its original object branch safely.");
            }

            using var serialized = new SerializedObject(descriptor);
            var usesCustomExpressions = serialized.FindProperty("customExpressions");
            var parametersProperty = serialized.FindProperty("expressionParameters");
            var menuProperty = serialized.FindProperty("expressionsMenu");
            var usesCustomLayers = serialized.FindProperty("customizeAnimationLayers");
            var baseLayers = serialized.FindProperty("baseAnimationLayers");
            var specialLayers = serialized.FindProperty("specialAnimationLayers");
            if (usesCustomExpressions == null || parametersProperty == null || menuProperty == null ||
                usesCustomLayers == null || baseLayers == null || specialLayers == null)
                throw new InvalidOperationException("This VRChat SDK version does not expose the expected avatar fields.");

            var originalParameters = usesCustomExpressions.boolValue ? parametersProperty.objectReferenceValue : null;
            var originalMenu = usesCustomExpressions.boolValue ? menuProperty.objectReferenceValue : null;
            VerifyParameterBudget(parameterType, originalParameters, groups.Count);

            var names = CollectParameterNames(descriptor, baseLayers, specialLayers, originalParameters, originalMenu);
            string[] controlNames = groups.Select(group => NextParameterName(names, group.Index)).ToArray();

            var fx = PrepareFxLayer(descriptor, baseLayers, specialLayers, usesCustomLayers.boolValue);
            var fxController = fx.FindPropertyRelative("animatorController");
            var fxMask = fx.FindPropertyRelative("mask");
            var fxIsDefault = fx.FindPropertyRelative("isDefault");
            var sourceFx = fxIsDefault.boolValue ? null : fxController.objectReferenceValue as RuntimeAnimatorController;
            if (sourceFx && fxMask.objectReferenceValue)
                throw new InvalidOperationException("The existing FX playable layer mask can exclude the merged outfit renderer.");

            var overrides = new List<AnimatorOverrideController>();
            AnimatorController sourceController = BaseController(sourceFx, overrides);
            if (sourceFx && !sourceController)
                throw new InvalidOperationException("The avatar's FX controller type cannot be extended safely.");

            AnimatorController controller;
            if (!sourceController)
                controller = AnimatorController.CreateAnimatorControllerAtPath(AssetPath(folder, "Optimizer FX.controller"));
            else if (AssetDatabase.GetAssetPath(sourceController).StartsWith(folder + "/", StringComparison.Ordinal))
                controller = sourceController;
            else
                controller = AvatarAtlasOutfitAnimation.CopyController(sourceController, AssetPath(folder, "Optimizer FX.controller"));
            if (!controller) throw new InvalidOperationException("Unity could not create the outfit FX controller.");

            for (int i = 0; i < groups.Count; i++)
                CreateLayer(controller, anchor, anchorPath, groups[i], controlNames[i], i == 0 && !sourceController);
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);

            var newController = overrides.Count == 0 ? controller : CopyOverrides(overrides, sourceController, controller, folder);
            var newParameters = CreateParameters(parameterType, originalParameters, groups, controlNames, folder);
            var newMenu = CreateMenu(menuType, originalMenu, groups, controlNames, folder);
            fxController.objectReferenceValue = newController;
            fxIsDefault.boolValue = false;
            if (!sourceController) fxMask.objectReferenceValue = null;
            usesCustomLayers.boolValue = true;
            parametersProperty.objectReferenceValue = newParameters;
            menuProperty.objectReferenceValue = newMenu;
            usesCustomExpressions.boolValue = true;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static Type FindSdkType(string name) => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);

        private static SerializedProperty PrepareFxLayer(Component descriptor, SerializedProperty baseLayers,
            SerializedProperty specialLayers, bool customized)
        {
            if (baseLayers.arraySize == 0)
            {
                AddDefaultLayer(baseLayers, "Base");
                var animator = descriptor.GetComponent<Animator>();
                if (!animator || animator.isHuman)
                {
                    AddDefaultLayer(baseLayers, "Additive");
                    AddDefaultLayer(baseLayers, "Gesture");
                }
                AddDefaultLayer(baseLayers, "Action");
            }

            if (specialLayers.arraySize == 0)
            {
                AddDefaultLayer(specialLayers, "Sitting");
                AddDefaultLayer(specialLayers, "TPose");
                AddDefaultLayer(specialLayers, "IKPose");
            }

            if (!customized)
            {
                foreach (var layer in Items(baseLayers).Concat(Items(specialLayers)))
                    layer.FindPropertyRelative("isDefault").boolValue = true;
            }

            var fxLayers = Items(baseLayers).Where(layer => EnumName(layer.FindPropertyRelative("type")) == "FX").ToArray();
            if (fxLayers.Length > 1) throw new InvalidOperationException("The source avatar has more than one FX playable layer.");
            return fxLayers.Length == 0 ? AddDefaultLayer(baseLayers, "FX") : fxLayers[0];
        }

        private static SerializedProperty AddDefaultLayer(SerializedProperty layers, string name)
        {
            int index = layers.arraySize++;
            var layer = layers.GetArrayElementAtIndex(index);
            var type = layer.FindPropertyRelative("type");
            int typeIndex = Array.IndexOf(type.enumNames, name);
            if (typeIndex < 0) throw new InvalidOperationException("This VRChat SDK does not expose the " + name + " playable layer.");
            type.enumValueIndex = typeIndex;
            layer.FindPropertyRelative("isDefault").boolValue = true;
            layer.FindPropertyRelative("animatorController").objectReferenceValue = null;
            layer.FindPropertyRelative("mask").objectReferenceValue = null;
            return layer;
        }

        private static string EnumName(SerializedProperty property)
        {
            int index = property.enumValueIndex;
            return index >= 0 && index < property.enumNames.Length ? property.enumNames[index] : null;
        }

        private static IEnumerable<SerializedProperty> Items(SerializedProperty array)
        {
            for (int i = 0; i < array.arraySize; i++) yield return array.GetArrayElementAtIndex(i);
        }

        private static void VerifyParameterBudget(Type parameterType, Object parameters, int count)
        {
            int limit = (int)FindField(parameterType, "MAX_PARAMETER_COST", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            int cost = parameters ? (int)parameterType.GetMethod("CalcTotalCost", Type.EmptyTypes).Invoke(parameters, null) : 0;
            if (cost + count > limit)
                throw new InvalidOperationException("The outfit controls exceed VRChat's " + limit + "-bit synced parameter budget.");
        }

        private static HashSet<string> CollectParameterNames(Component descriptor, SerializedProperty baseLayers,
            SerializedProperty specialLayers, Object parameters, Object menu)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (parameters && Read(parameters, "parameters") is Array array)
                foreach (object parameter in array)
                    if (parameter != null) names.Add(Read(parameter, "name") as string);

            var visited = new HashSet<Object>();
            var pending = new Stack<Object>();
            if (menu) pending.Push(menu);
            while (pending.Count > 0)
            {
                Object current = pending.Pop();
                if (!visited.Add(current)) continue;
                if (!(Read(current, "controls") is IList controls)) continue;
                foreach (object control in controls)
                {
                    if (control == null) continue;
                    var parameter = Read(control, "parameter");
                    if (parameter != null) names.Add(Read(parameter, "name") as string);
                    if (Read(control, "subParameters") is Array subParameters)
                        foreach (object sub in subParameters)
                            if (sub != null) names.Add(Read(sub, "name") as string);
                    if (Read(control, "subMenu") is Object next && next) pending.Push(next);
                }
            }

            var runtimes = new List<RuntimeAnimatorController>();
            var animator = descriptor.GetComponent<Animator>();
            if (animator) runtimes.Add(animator.runtimeAnimatorController);
            foreach (var layer in Items(baseLayers).Concat(Items(specialLayers)))
                runtimes.Add(layer.FindPropertyRelative("animatorController").objectReferenceValue as RuntimeAnimatorController);
            foreach (RuntimeAnimatorController runtime in runtimes)
            {
                AnimatorController controller = BaseController(runtime);
                if (!controller) continue;
                foreach (AnimatorControllerParameter parameter in controller.parameters) names.Add(parameter.name);
            }
            return names;
        }


        private static string NextParameterName(HashSet<string> used, int index)
        {
            string prefix = "FreeAvatarOptimizer/Outfit" + index;
            string name = prefix;
            for (int suffix = 2; !used.Add(name); suffix++) name = prefix + "_" + suffix;
            return name;
        }

        private static AnimatorController BaseController(RuntimeAnimatorController controller,
            List<AnimatorOverrideController> overrides = null)
        {
            var visited = new HashSet<RuntimeAnimatorController>();
            while (controller is AnimatorOverrideController wrapper)
            {
                if (!visited.Add(wrapper)) return null;
                overrides?.Add(wrapper);
                controller = wrapper.runtimeAnimatorController;
            }
            return controller as AnimatorController;
        }

        private static RuntimeAnimatorController CopyOverrides(IReadOnlyList<AnimatorOverrideController> source,
            AnimatorController original, AnimatorController copy, string folder)
        {
            var generated = new AnimatorOverrideController(copy) { name = "Optimizer FX Overrides" };
            try
            {
                var bindings = new List<KeyValuePair<AnimationClip, AnimationClip>>(generated.overridesCount);
                generated.GetOverrides(bindings);
                string originalPath = AssetDatabase.GetAssetPath(original);
                string copiedPath = AssetDatabase.GetAssetPath(copy);
                var originalClips = new HashSet<AnimationClip>(original.animationClips);
                var copiedClips = new Dictionary<long, AnimationClip>();
                if (!string.Equals(originalPath, copiedPath, StringComparison.Ordinal))
                {
                    foreach (AnimationClip originalClip in originalClips)
                        if (originalClip && AssetDatabase.GetAssetPath(originalClip) == originalPath &&
                            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(originalClip, out string _, out long id))
                            copiedClips[id] = originalClip;
                }

                for (int i = 0; i < bindings.Count; i++)
                {
                    AnimationClip copiedKey = bindings[i].Key;
                    AnimationClip originalKey = originalClips.Contains(copiedKey) ? copiedKey : null;
                    if (!originalKey && AssetDatabase.GetAssetPath(copiedKey) == copiedPath &&
                        AssetDatabase.TryGetGUIDAndLocalFileIdentifier(copiedKey, out string _, out long id))
                        copiedClips.TryGetValue(id, out originalKey);
                    if (!originalKey) continue; // Newly created outfit clips have no source overrides.

                    AnimationClip effective = originalKey;
                    for (int j = source.Count - 1; j >= 0; j--)
                    {
                        var mapped = source[j][effective];
                        if (mapped == effective && effective != originalKey) mapped = source[j][originalKey];
                        if (mapped && mapped != originalKey) effective = mapped;
                    }
                    if (effective != originalKey)
                        bindings[i] = new KeyValuePair<AnimationClip, AnimationClip>(copiedKey, effective);
                }
                generated.ApplyOverrides(bindings);
                AssetDatabase.CreateAsset(generated, AssetPath(folder, "Optimizer FX Overrides.overrideController"));
                return generated;
            }
            catch
            {
                if (!EditorUtility.IsPersistent(generated)) Object.DestroyImmediate(generated);
                throw;
            }
        }

        private static void CreateLayer(AnimatorController controller, Renderer anchor, string anchorPath, Outfit group,
            string parameter, bool useBaseLayer)
        {
            controller.AddParameter(new AnimatorControllerParameter
            {
                name = parameter, type = AnimatorControllerParameterType.Bool, defaultBool = group.DefaultVisible
            });
            string layerName = controller.MakeUniqueLayerName("Atlas Outfit - " + group.Label);
            if (!useBaseLayer) controller.AddLayer(layerName);
            AnimatorControllerLayer[] layers = controller.layers;
            AnimatorControllerLayer layer = layers[layers.Length - 1];
            layer.name = layerName;
            layer.defaultWeight = 1f;
            layer.blendingMode = AnimatorLayerBlendingMode.Override;
            layers[layers.Length - 1] = layer;
            controller.layers = layers;

            AnimatorStateMachine states = layer.stateMachine;
            var binding = EditorCurveBinding.FloatCurve(anchorPath, anchor.GetType(), "material." + group.ShaderProperty);
            AnimatorState hidden = states.AddState("Hidden", new Vector3(280, 55));
            AnimatorState shown = states.AddState("Visible", new Vector3(280, 150));
            hidden.writeDefaultValues = false;
            shown.writeDefaultValues = false;
            hidden.motion = CreateClip(controller, binding, group.ObjectPath, layerName + " Off", group.HiddenValue, false);
            shown.motion = CreateClip(controller, binding, group.ObjectPath, layerName + " On", group.VisibleValue, true);
            states.defaultState = group.DefaultVisible ? shown : hidden;
            Transition(hidden, shown, parameter, AnimatorConditionMode.If);
            Transition(shown, hidden, parameter, AnimatorConditionMode.IfNot);
            EditorUtility.SetDirty(states);
        }

        private static AnimationClip CreateClip(AnimatorController controller, EditorCurveBinding binding, string objectPath, string name, float value, bool visible)
        {
            var clip = new AnimationClip { name = name, frameRate = 60f };
            var curve = AnimationCurve.Constant(0f, 1f / clip.frameRate, value);
            AnimationUtility.SetEditorCurve(clip, binding, curve);
            if (!string.IsNullOrEmpty(objectPath))
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(objectPath, typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0f, 1f / clip.frameRate, visible ? 1f : 0f));
            AssetDatabase.AddObjectToAsset(clip, controller);
            return clip;
        }

        private static void Transition(AnimatorState source, AnimatorState target, string parameter, AnimatorConditionMode mode)
        {
            AnimatorStateTransition transition = source.AddTransition(target);
            transition.hasExitTime = false;
            transition.hasFixedDuration = true;
            transition.duration = 0f;
            transition.AddCondition(mode, 0f, parameter);
        }


        private static ScriptableObject CreateParameters(Type parameterType, Object original, IReadOnlyList<Outfit> groups,
            IReadOnlyList<string> names, string folder)
        {
            var output = original ? (ScriptableObject)Object.Instantiate(original) : ScriptableObject.CreateInstance(parameterType);
            var field = FindField(parameterType, "parameters");
            var old = field.GetValue(output) as Array;
            var element = field.FieldType.GetElementType();
            int start = old?.Length ?? 0;
            var parameters = Array.CreateInstance(element, start + groups.Count);
            if (start > 0) Array.Copy(old, parameters, start);
            for (int i = 0; i < groups.Count; i++)
            {
                var parameter = Activator.CreateInstance(element);
                Write(parameter, "name", names[i]);
                WriteEnum(parameter, "valueType", "Bool");
                Write(parameter, "defaultValue", groups[i].DefaultVisible ? 1f : 0f);
                Write(parameter, "networkSynced", true);
                Write(parameter, "saved", false);
                parameters.SetValue(parameter, start + i);
            }
            field.SetValue(output, parameters);
            Save(output, folder, "Optimizer Parameters");
            return output;
        }

        private static ScriptableObject CreateMenu(Type menuType, Object original, IReadOnlyList<Outfit> groups,
            IReadOnlyList<string> names, string folder)
        {
            var controlsField = FindField(menuType, "controls");
            var controlType = controlsField.FieldType.GetGenericArguments()[0];
            int limit = (int)FindField(menuType, "MAX_CONTROLS", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            if (limit < 2) throw new InvalidOperationException("This SDK does not provide room for outfit controls.");
            var pages = new List<List<object>>();
            for (int start = 0; start < groups.Count;)
            {
                int remaining = groups.Count - start;
                int count = remaining > limit ? limit - 1 : remaining;
                var page = new List<object>(count);
                for (int i = start; i < start + count; i++)
                    page.Add(MenuControl(controlType, groups[i].Label, "Toggle", names[i], null));
                pages.Add(page);
                start += count;
            }

            ScriptableObject outfits = null;
            for (int i = pages.Count - 1; i >= 0; i--)
            {
                var page = ScriptableObject.CreateInstance(menuType);
                IList controls = MenuControls(page, controlsField);
                foreach (object control in pages[i]) controls.Add(control);
                if (outfits) controls.Add(MenuControl(controlType, "More Outfits", "SubMenu", null, outfits));
                Save(page, folder, i == 0 ? "Optimizer Outfits" : "Optimizer Outfits " + (i + 1));
                outfits = page;
            }
            if (!original) return outfits;

            var originalControls = Read(original, "controls") as IList;
            ScriptableObject output;
            if (originalControls == null || originalControls.Count < limit)
            {
                output = (ScriptableObject)Object.Instantiate(original);
                IList controls = MenuControls(output, controlsField);
                string label = controls.Cast<object>().Any(control => control != null && (string)Read(control, "name") == "Outfits")
                    ? "Optimizer Outfits" : "Outfits";
                controls.Add(MenuControl(controlType, label, "SubMenu", null, outfits));
            }
            else
            {
                output = ScriptableObject.CreateInstance(menuType);
                IList controls = MenuControls(output, controlsField);
                string label = string.IsNullOrWhiteSpace(original.name) || original.name == "Outfits" ? "Original Menu" : original.name;
                controls.Add(MenuControl(controlType, label, "SubMenu", null, original));
                controls.Add(MenuControl(controlType, "Outfits", "SubMenu", null, outfits));
            }
            Save(output, folder, "Optimizer Expressions");
            return output;
        }

        private static IList MenuControls(Object menu, FieldInfo field)
        {
            if (field.GetValue(menu) is IList controls) return controls;
            controls = (IList)Activator.CreateInstance(field.FieldType);
            field.SetValue(menu, controls);
            return controls;
        }

        private static object MenuControl(Type controlType, string label, string type, string parameter, Object submenu)
        {
            var control = Activator.CreateInstance(controlType);
            Write(control, "name", label);
            WriteEnum(control, "type", type);
            if (parameter != null)
            {
                var field = FindField(controlType, "parameter");
                var value = Activator.CreateInstance(field.FieldType);
                Write(value, "name", parameter);
                field.SetValue(control, value);
                Write(control, "value", 1f);
            }
            if (submenu) Write(control, "subMenu", submenu);
            return control;
        }

        private static FieldInfo FindField(Type type, string field, BindingFlags flags = BindingFlags.Public | BindingFlags.Instance)
        {
            return type.GetField(field, flags) ?? throw new InvalidOperationException("This VRChat SDK does not expose " + type.Name + "." + field + ".");
        }

        private static object Read(object instance, string field) => FindField(instance.GetType(), field).GetValue(instance);

        private static void Write(object instance, string field, object value) => FindField(instance.GetType(), field).SetValue(instance, value);

        private static void WriteEnum(object instance, string field, string value)
        {
            var target = FindField(instance.GetType(), field);
            target.SetValue(instance, Enum.Parse(target.FieldType, value));
        }

        private static void Save(Object asset, string folder, string name)
        {
            asset.name = name;
            AssetDatabase.CreateAsset(asset, AssetPath(folder, name + ".asset"));
        }

        private static string AssetPath(string folder, string file) => AssetDatabase.GenerateUniqueAssetPath(folder + "/" + file);
    }
}
