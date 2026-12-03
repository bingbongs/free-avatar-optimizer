using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace AvatarAtlas
{
    internal static class AvatarAtlasBuilder
    {
        internal const string OutputRoot = "Assets/Free Avatar Optimizer Output";
        internal const string Title = "FREE AVATAR OPTIMIZER";

        internal sealed class Entry
        {
            internal Renderer Renderer;
            internal string Path;
            internal Mesh Mesh;
            internal Material[] Materials;
            internal string AtlasBlocker;
            internal string MergeBlocker;
            internal bool RetargetAnimation;
            internal string Label => string.IsNullOrEmpty(Path) ? Renderer.name : Path;
        }

        internal sealed class Scan
        {
            internal Entry[] Entries;
            internal string ExternalReference;
            internal AvatarAtlasOutfitAnimation.Analysis Outfits;
            internal AvatarAtlasSharedMaterialAnimation.Analysis SharedAnimation;
        }

        internal sealed class Result
        {
            internal string Folder;
            internal GameObject Prefab;
            internal GameObject SceneClone;
            internal int RenderersBefore;
            internal int RenderersAfter;
            internal int SlotsBefore;
            internal int SlotsAfter;
            internal int MaterialsBefore;
            internal int MaterialsAfter;
            internal int Atlases;
            internal int AtlasedSlots;
            internal int RebuiltMeshes;
            internal readonly List<string> Details = new List<string>();
        }

        private sealed class Slot
        {
            internal Material Material;
            internal AvatarAtlasMaterials.Candidate Candidate;
            internal Rect Region = new Rect(0f, 0f, 1f, 1f);
            internal bool Atlased;
            internal string Reason;
        }

        private sealed class Work
        {
            internal Entry Entry;
            internal Renderer Renderer;
            internal Slot[] Slots;
            internal int OutfitId;
            internal Dictionary<string, string> BlendShapeNames;
        }

        internal static Scan Inspect(GameObject source, bool masterAtlas = true)
        {
            var outfits = AvatarAtlasOutfitAnimation.Analyze(source);
            var sharedAnimation = AvatarAtlasSharedMaterialAnimation.Analyze(source);
            var protection = new AvatarAtlasProtection(source, outfits, sharedAnimation);
            return new Scan
            {
                Outfits = outfits,
                SharedAnimation = sharedAnimation,
                ExternalReference = FindExternalReference(source),
                Entries = MeshRenderers(source).Select(renderer =>
                {
                    Mesh mesh = GetMesh(renderer);
                    Material[] materials = renderer.sharedMaterials;
                    string atlasBlocker = FindGeometryBlocker(renderer, mesh, materials) ?? protection.AtlasBlocker(renderer);
                    return new Entry
                    {
                        Renderer = renderer,
                        Path = AnimationUtility.CalculateTransformPath(renderer.transform, source.transform),
                        Mesh = mesh,
                        Materials = materials,
                        AtlasBlocker = atlasBlocker,
                        RetargetAnimation = protection.RetargetAnimation(renderer),
                        MergeBlocker = atlasBlocker ?? protection.MergeBlocker(renderer) ??
                            FindMergeBlocker(renderer, materials, source.transform, masterAtlas)
                    };
                }).ToArray()
            };
        }

        internal static Result Build(GameObject source, IReadOnlyCollection<Renderer> selected, int maxSize, int padding,
            bool placeInScene = true, bool keepUploadId = false, bool masterAtlas = true)
        {
            if (!source || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Choose an avatar root in Edit Mode.");

            Scan scan = Inspect(source, masterAtlas);
            var selection = selected == null ? null : new HashSet<Renderer>(selected);
            if (!scan.Entries.Any(entry => selection == null || selection.Contains(entry.Renderer)))
                throw new InvalidOperationException("Select at least one mesh renderer.");
            bool sceneSource = !EditorUtility.IsPersistent(source) && source.scene.IsValid() && !EditorSceneManager.IsPreviewScene(source.scene);
            bool writePrefab = scan.ExternalReference == null;
            bool buildInScene = sceneSource && placeInScene;
            if (!writePrefab && !buildInScene)
                throw new InvalidOperationException("Add the clone to the source scene to preserve the " + scan.ExternalReference + ".");

            string cloneName = source.name + " (Optimized)";
            var result = new Result
            {
                RenderersBefore = scan.Entries.Length,
                SlotsBefore = scan.Entries.Sum(entry => entry.Materials.Length),
                MaterialsBefore = scan.Entries.SelectMany(entry => entry.Materials).Distinct().Count(material => material)
            };

            string folder = null;
            var generated = new List<Object>();
            var atlases = new List<AvatarAtlasMaterials.Atlas>();
            Scene preview = default;
            GameObject clone = null;
            GameObject sceneClone = null;
            bool completed = false;
            try
            {
                EditorUtility.DisplayProgressBar(Title, "Cloning the avatar", 0.08f);
                if (buildInScene)
                {
                    clone = Object.Instantiate(source, source.transform.parent, false);
                    if (!clone.transform.parent && clone.scene != source.scene)
                        SceneManager.MoveGameObjectToScene(clone, source.scene);
                    clone.name = GameObjectUtility.GetUniqueNameForSibling(clone.transform.parent, cloneName);
                }
                else
                {
                    preview = EditorSceneManager.NewPreviewScene();
                    var staging = EditorUtility.CreateGameObjectWithHideFlags("Optimizer Staging", HideFlags.HideAndDontSave);
                    SceneManager.MoveGameObjectToScene(staging, preview);
                    clone = Object.Instantiate(source, staging.transform, false);
                    clone.transform.SetParent(null, false);
                    clone.name = cloneName;
                }

                if (PrefabUtility.IsOutermostPrefabInstanceRoot(clone))
                    PrefabUtility.UnpackPrefabInstance(clone, masterAtlas ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot,
                        InteractionMode.AutomatedAction);
                if (!keepUploadId)
                    ClearUploadId(clone);

                Renderer[] renderers = MeshRenderers(clone).ToArray();
                if (renderers.Length != scan.Entries.Length)
                    throw new InvalidOperationException("The renderer hierarchy changed during duplication.");

                var work = new List<Work>();
                for (int i = 0; i < scan.Entries.Length; i++)
                {
                    Entry entry = scan.Entries[i];
                    Renderer renderer = renderers[i];
                    if (renderer.GetType() != entry.Renderer.GetType() || GetMesh(renderer) != entry.Mesh ||
                        AnimationUtility.CalculateTransformPath(renderer.transform, clone.transform) != entry.Path)
                        throw new InvalidOperationException("Could not match the cloned renderer at " + entry.Label + ".");
                    if (selection != null && !selection.Contains(entry.Renderer))
                        continue;
                    if (entry.AtlasBlocker != null)
                    {
                        result.Details.Add(entry.Label + " · Kept as authored · " + entry.AtlasBlocker);
                        continue;
                    }

                    work.Add(new Work { Entry = entry, Renderer = renderer, Slots = PrepareSlots(entry) });
                }

                EditorUtility.DisplayProgressBar(Title, "Packing compatible textures", 0.32f);
                var outfitRemaps = new List<AvatarAtlasOutfitAnimation.VisibilityRemap>();
                bool masterBuilt = masterAtlas && work.Count == scan.Entries.Length &&
                    work.All(item => item.Entry.MergeBlocker == null && !item.Entry.RetargetAnimation) &&
                    TryBuildMasterAtlas(work, maxSize, padding, result, atlases, generated);
                if (!masterBuilt)
                {
                    BuildNativeAnimationGroups(clone, scan, work, outfitRemaps, result, generated);
                    // A single renderer with an authored material/shape binding still uses its original material and path.
                    var compatible = work.Where(item => !item.Entry.RetargetAnimation).ToList();
                    PackAtlases(compatible, maxSize, padding, atlases, generated);
                    EditorUtility.DisplayProgressBar(Title, "Combining compatible meshes", 0.65f);
                    RebuildGroups(compatible, result, generated);
                }
                foreach (Work item in work)
                {
                    if (item.Entry.MergeBlocker != null)
                        result.Details.Add(item.Entry.Label + " · Kept separate · " + item.Entry.MergeBlocker);
                    else if (item.Entry.RetargetAnimation)
                        result.Details.Add(item.Entry.Label + " · Kept as authored · No compatible animation group");
                    foreach (string reason in item.Slots.Where(slot => !slot.Atlased && slot.Reason != null).Select(slot => slot.Reason).Distinct())
                        result.Details.Add(item.Entry.Label + " · " + reason);
                }

                Renderer[] finalRenderers = MeshRenderers(clone).ToArray();
                if (masterBuilt && (finalRenderers.Length != 1 || GetMesh(finalRenderers[0]).subMeshCount != 1 ||
                    finalRenderers[0].sharedMaterials.Length != 1 || finalRenderers[0].sharedMaterial != atlases[0].Material))
                    throw new InvalidOperationException("The clone did not end up with one mesh and the master atlas material.");
                var usedMaterials = new HashSet<Material>(finalRenderers.SelectMany(renderer => renderer.sharedMaterials));
                result.RenderersAfter = finalRenderers.Length;
                result.SlotsAfter = finalRenderers.Sum(renderer => renderer.sharedMaterials.Length);
                result.MaterialsAfter = usedMaterials.Count(material => material);
                result.Folder = folder = CreateOutputFolder(cloneName);

                EditorUtility.DisplayProgressBar(Title, "Saving the optimized clone", 0.9f);
                foreach (AvatarAtlasMaterials.Atlas atlas in atlases)
                {
                    Material[] retained = atlas.Materials.Where(usedMaterials.Contains).Distinct().ToArray();
                    if (retained.Length == 0)
                        continue;

                    foreach (Texture2D texture in atlas.Textures)
                    {
                        Texture2D imported = SaveAtlasPng(texture, folder);
                        foreach (Material material in retained)
                            foreach (string property in material.GetTexturePropertyNames())
                                if (material.GetTexture(property) == texture)
                                    material.SetTexture(property, imported);
                    }
                    foreach (Material material in retained)
                        SaveAsset(material, folder, ".mat");
                    result.Atlases++;
                    result.Details.AddRange(atlas.Notes);
                    if (atlas.ResolutionReduced)
                        result.Details.Add("Atlas tiles resized to fit the selected texture size");
                }
                foreach (Mesh mesh in generated.OfType<Mesh>())
                    SaveAsset(mesh, folder, ".asset");
                foreach (Material material in generated.OfType<Material>().Where(material => !EditorUtility.IsPersistent(material)))
                    SaveAsset(material, folder, ".mat");
                int retargeted = scan.Outfits.Apply(clone, folder, outfitRemaps, scan.SharedAnimation.BuildPlan(clone));
                if (retargeted > 0)
                    result.Details.Add("Preserved outfit, material, and shape animation on the combined meshes.");

                if (writePrefab)
                {
                    string prefabPath = folder + "/" + SafeName(cloneName) + ".prefab";
                    result.Prefab = PrefabUtility.SaveAsPrefabAsset(clone, prefabPath, out bool saved);
                    if (!saved || !result.Prefab)
                        throw new InvalidOperationException("Unity could not save the optimized prefab.");
                }

                if (placeInScene)
                {
                    if (buildInScene)
                        sceneClone = clone;
                    else
                    {
                        Scene scene = SceneManager.GetActiveScene();
                        if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                            scene = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
                                .FirstOrDefault(candidate => candidate.isLoaded && !EditorSceneManager.IsPreviewScene(candidate));
                        if (scene.IsValid())
                        {
                            sceneClone = PrefabUtility.InstantiatePrefab(result.Prefab, scene) as GameObject;
                            if (!sceneClone)
                                throw new InvalidOperationException("Unity could not place the optimized prefab in the scene.");
                            sceneClone.name = GameObjectUtility.GetUniqueNameForSibling(null, cloneName);
                        }
                        else
                        {
                            result.Details.Add("The prefab was saved. Open a regular scene to place it in the Hierarchy.");
                        }
                    }

                    if (sceneClone)
                    {
                        result.SceneClone = sceneClone;
                        Undo.RegisterCreatedObjectUndo(sceneClone, "Create Optimized Avatar");
                        EditorSceneManager.MarkSceneDirty(sceneClone.scene);
                    }
                }
                completed = true;
                return result;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (!completed && sceneClone && sceneClone != clone)
                    Object.DestroyImmediate(sceneClone);
                if (preview.IsValid())
                    EditorSceneManager.ClosePreviewScene(preview);
                else if (!completed && clone)
                    Object.DestroyImmediate(clone);

                if (!completed && folder != null)
                    AssetDatabase.DeleteAsset(folder);
                foreach (Object asset in generated)
                    if (asset && !EditorUtility.IsPersistent(asset))
                        Object.DestroyImmediate(asset);
            }
        }

        private static Slot[] PrepareSlots(Entry entry)
        {
            bool[] unitUvs = AvatarAtlasMesh.FindUnitUvSlots(entry.Mesh);
            var slots = new Slot[entry.Materials.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                Material material = entry.Materials[i];
                var slot = new Slot { Material = material };
                slots[i] = slot;
                if (!material)
                    continue;

                if (!AvatarAtlasMaterials.TryDescribe(material, out var candidate, out string reason))
                    slot.Reason = material.name + " · " + reason;
                else if (!unitUvs[i])
                    slot.Reason = material.name + " uses tiled UVs or has no UV0";
                else
                    slot.Candidate = candidate;
            }
            return slots;
        }

        private static bool TryBuildMasterAtlas(List<Work> work, int maxSize, int padding, Result result,
            List<AvatarAtlasMaterials.Atlas> atlases, List<Object> generated)
        {
            for (int i = 0; i < work.Count; i++)
            {
                Work item = work[i];
                foreach (Slot slot in item.Slots)
                    if (slot.Candidate == null)
                        return false;
                for (int j = 0; j < i; j++)
                    if (!CanCombine(item, work[j], masterAtlas: true))
                        return false;
            }

            var byMaterial = work.SelectMany(item => item.Slots).GroupBy(slot => slot.Material).ToArray();
            var candidates = byMaterial.Select(group => group.First().Candidate).ToArray();
            bool compatible = candidates.All(candidate => !IsTransparent(candidate.Material) &&
                AvatarAtlasMaterials.AreCompatible(candidates[0], candidate));
            AvatarAtlasMaterials.Atlas atlas;
            string reason;
            bool packed = compatible
                ? AvatarAtlasMaterials.TryBuild(candidates, maxSize, padding, out atlas, out reason)
                : AvatarAtlasMaterials.TryBuildBaseColor(candidates, maxSize, padding, out atlas, out reason);
            if (!packed)
            {
                result.Details.Add(reason);
                return false;
            }

            atlases.Add(atlas);
            generated.AddRange(atlas.Materials.Distinct());
            generated.AddRange(atlas.Textures);
            atlas.Material.name = "Master Atlas Material";
            for (int i = 0; i < byMaterial.Length; i++)
                foreach (Slot slot in byMaterial[i])
                {
                    slot.Material = atlas.Material;
                    slot.Region = atlas.Rects[i];
                    slot.Atlased = true;
                }

            EditorUtility.DisplayProgressBar(Title, "Building the master mesh", 0.65f);
            Rebuild(work, result, generated, masterAtlas: true);
            return true;
        }

        private static void PackAtlases(List<Work> work, int maxSize, int padding,
            List<AvatarAtlasMaterials.Atlas> atlases, List<Object> generated)
        {
            var byMaterial = work.SelectMany(item => item.Slots).Where(slot => slot.Candidate != null)
                .GroupBy(slot => slot.Material).ToArray();
            var groups = new List<List<IGrouping<Material, Slot>>>();
            foreach (var material in byMaterial)
            {
                Slot slot = material.First();
                var group = groups.FirstOrDefault(bucket => bucket.All(other =>
                    AvatarAtlasMaterials.CanShareAtlas(other.First().Candidate, slot.Candidate)));
                if (group == null)
                {
                    group = new List<IGrouping<Material, Slot>>();
                    groups.Add(group);
                }
                group.Add(material);
            }

            foreach (var group in groups)
            {
                if (group.Count < 2)
                    continue;

                AvatarAtlasMaterials.Candidate[] candidates = group.Select(material => material.First().Candidate).ToArray();
                if (!AvatarAtlasMaterials.TryBuild(candidates, maxSize, padding, out var atlas, out string reason))
                {
                    foreach (Slot slot in group.SelectMany(material => material))
                        slot.Reason = slot.Material.name + " · " + reason;
                    continue;
                }

                atlases.Add(atlas);
                generated.AddRange(atlas.Materials.Distinct());
                generated.AddRange(atlas.Textures);
                for (int i = 0; i < group.Count; i++)
                    foreach (Slot slot in group[i])
                    {
                        slot.Material = atlas.Materials[i];
                        slot.Region = atlas.Rects[i];
                        slot.Atlased = true;
                    }
            }
        }

        private static void RebuildGroups(List<Work> work, Result result, List<Object> generated)
        {
            var groups = new List<List<Work>>();
            foreach (Work item in work)
            {
                List<Work> group = item.Entry.MergeBlocker == null
                    ? groups.FirstOrDefault(existing => existing.All(other => CanCombine(item, other)))
                    : null;
                if (group == null)
                    groups.Add(new List<Work> { item });
                else
                    group.Add(item);
            }

            foreach (List<Work> group in groups)
            {
                if (group.Count == 1 && group[0].Entry.MergeBlocker == null && work.Count > 1)
                    result.Details.Add(group[0].Entry.Label + " · Separate renderer · Different renderer, rig, or prefab settings");
                try
                {
                    if (group.Count > 1 || NeedsSlotRebuild(group[0]))
                        Rebuild(group, result, generated);
                }
                catch (InvalidOperationException ex)
                {
                    result.Details.Add(string.Join(", ", group.Select(item => item.Entry.Label)) + " · " + ex.Message);
                    if (group.Count == 1)
                        continue;
                    foreach (Work item in group.Where(NeedsSlotRebuild))
                    {
                        try { Rebuild(new[] { item }, result, generated); }
                        catch (InvalidOperationException singleError)
                        {
                            result.Details.Add(item.Entry.Label + " · " + singleError.Message);
                        }
                    }
                }
            }
        }

        private static void BuildNativeAnimationGroups(GameObject clone, Scan scan, List<Work> work,
            List<AvatarAtlasOutfitAnimation.VisibilityRemap> outfitRemaps, Result result, List<Object> generated)
        {
            var moved = new HashSet<Work>();
            var byMaterial = work.Where(item => item.Entry.MergeBlocker == null &&
                item.Renderer is SkinnedMeshRenderer && item.Slots.Length == 1 && item.Slots[0].Material &&
                !IsTransparent(item.Slots[0].Material)).GroupBy(item => item.Slots[0].Material);
            foreach (var sameMaterial in byMaterial)
            {
                var groups = new List<List<Work>>();
                foreach (Work item in sameMaterial)
                {
                    var group = groups.FirstOrDefault(existing => existing.All(other =>
                        CanCombine(item, other, masterAtlas: true, remapBlendShapes: true) &&
                        scan.SharedAnimation.CanCombine(item.Entry.Renderer, other.Entry.Renderer)));
                    if (group == null)
                        groups.Add(new List<Work> { item });
                    else
                        group.Add(item);
                }

                foreach (List<Work> group in groups.Where(group => group.Count > 1 && group.Any(item => item.Entry.RetargetAnimation)))
                {
                    if (TryRebuildNativeGroup(clone, scan, group, sameMaterial.Key, outfitRemaps, result, generated))
                        moved.UnionWith(group);
                }
            }
            work.RemoveAll(moved.Contains);
        }

        private static bool TryRebuildNativeGroup(GameObject clone, Scan scan, List<Work> group, Material material,
            List<AvatarAtlasOutfitAnimation.VisibilityRemap> outfitRemaps, Result result, List<Object> generated)
        {
            var outfits = group.Select(item => (item, key: scan.Outfits.VisibilityDriverPath(item.Entry.Renderer)))
                .Where(part => part.key != null).GroupBy(part => part.key).ToArray();
            int uvChannel = -1;
            if (outfits.Length > 0)
            {
                if (outfits.Length > AvatarAtlasMesh.MaxOutfitIds)
                    return false;
                uvChannel = AvatarAtlasMesh.FindOutfitUvChannel(group.Select(item => item.Entry.Mesh));
                var outfitMaterial = new Material(material) { name = material.name + " Outfit Material" };
                if (!AvatarAtlasSourceMaterial.TryConfigureOutfits(outfitMaterial, uvChannel))
                {
                    Object.DestroyImmediate(outfitMaterial);
                    return false;
                }

                foreach (var outfit in outfits)
                {
                    bool visible = StartsVisible(outfit.First().item.Renderer, clone.transform);
                    if (outfit.Any(part => StartsVisible(part.item.Renderer, clone.transform) != visible))
                    {
                        Object.DestroyImmediate(outfitMaterial);
                        return false;
                    }
                }
                material = outfitMaterial;
                generated.Add(material);
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (Work item in group)
            {
                item.Slots[0].Material = material;
                item.BlendShapeNames = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int index = 0; index < item.Entry.Mesh.blendShapeCount; index++)
                {
                    string original = item.Entry.Mesh.GetBlendShapeName(index);
                    string unique = original;
                    for (int suffix = 2; !names.Add(unique); suffix++)
                        unique = original + " (" + suffix + ")";
                    if (unique != original)
                        item.BlendShapeNames.Add(original, unique);
                }
            }

            var anchor = CreateAnimationAnchor(clone, (SkinnedMeshRenderer)group[0].Renderer, material.name);
            string destination = AnimationUtility.CalculateTransformPath(anchor.transform, clone.transform);
            for (int index = 0; index < outfits.Length; index++)
            {
                int id = index + 1;
                string shaderProperty = AvatarAtlasMesh.OutfitDiscardProperty(id);
                material.SetFloat(shaderProperty, StartsVisible(outfits[index].First().item.Renderer, clone.transform) ? 0 : 1);
                foreach (var part in outfits[index])
                {
                    part.item.OutfitId = id;
                    outfitRemaps.Add(new AvatarAtlasOutfitAnimation.VisibilityRemap(part.item.Entry.Path, destination, shaderProperty, 0, 1));
                }
            }
            foreach (Work item in group)
                scan.SharedAnimation.Preserve(item.Entry.Renderer, anchor, item.BlendShapeNames);
            Rebuild(group, result, generated, masterAtlas: true, destination: anchor, outfitUvChannel: uvChannel);
            return true;
        }

        private static bool StartsVisible(Renderer renderer, Transform root)
        {
            if (!renderer.enabled || renderer.forceRenderingOff)
                return false;
            for (Transform node = renderer.transform; node != root; node = node.parent)
                if (!node.gameObject.activeSelf)
                    return false;
            return true;
        }

        private static SkinnedMeshRenderer CreateAnimationAnchor(GameObject clone, SkinnedMeshRenderer source, string materialName)
        {
            // A stable sibling keeps the combined renderer outside the original active-state animation paths.
            var node = new GameObject(GameObjectUtility.GetUniqueNameForSibling(clone.transform, materialName + " Mesh"));
            SceneManager.MoveGameObjectToScene(node, clone.scene);
            node.transform.SetParent(clone.transform, false);
            node.layer = source.gameObject.layer;
            GameObjectUtility.SetStaticEditorFlags(node, GameObjectUtility.GetStaticEditorFlags(source.gameObject));
            var renderer = node.AddComponent<SkinnedMeshRenderer>();
            renderer.rootBone = source.rootBone;
            renderer.quality = source.quality;
            renderer.skinnedMotionVectors = source.skinnedMotionVectors;
            renderer.updateWhenOffscreen = source.updateWhenOffscreen;
            renderer.forceMatrixRecalculationPerRender = source.forceMatrixRecalculationPerRender;
            renderer.shadowCastingMode = source.shadowCastingMode;
            renderer.receiveShadows = source.receiveShadows;
            renderer.motionVectorGenerationMode = source.motionVectorGenerationMode;
            renderer.allowOcclusionWhenDynamic = source.allowOcclusionWhenDynamic;
            renderer.lightProbeUsage = source.lightProbeUsage;
            renderer.reflectionProbeUsage = source.reflectionProbeUsage;
            renderer.probeAnchor = source.probeAnchor;
            renderer.lightProbeProxyVolumeOverride = source.lightProbeProxyVolumeOverride;
            renderer.renderingLayerMask = source.renderingLayerMask;
            renderer.rendererPriority = source.rendererPriority;
            renderer.sortingLayerID = source.sortingLayerID;
            renderer.sortingOrder = source.sortingOrder;
            renderer.staticShadowCaster = source.staticShadowCaster;
            renderer.rayTracingMode = source.rayTracingMode;
            return renderer;
        }

        private static bool NeedsSlotRebuild(Work item) => item.Slots.Any(slot => slot.Atlased) ||
            item.Slots.Where(CanShareSlot).GroupBy(slot => slot.Material).Any(group => group.Count() > 1);

        private static bool CanShareSlot(Slot slot) => slot.Material && slot.Candidate != null && !IsTransparent(slot.Material);

        private static void Rebuild(IReadOnlyList<Work> group, Result result, List<Object> generated,
            bool masterAtlas = false, Renderer destination = null, int outfitUvChannel = -1)
        {
            Renderer anchor = destination ? destination : group.Select(item => item.Renderer).OfType<SkinnedMeshRenderer>().FirstOrDefault();
            if (!anchor)
                anchor = group[0].Renderer;
            var materials = new List<Material>();
            var sharedSlots = new Dictionary<Material, int>();
            var inputs = new List<AvatarAtlasMesh.Input>(group.Count);
            foreach (Work item in group)
            {
                var slots = new AvatarAtlasMesh.Slot[item.Slots.Length];
                for (int i = 0; i < slots.Length; i++)
                {
                    Slot slot = item.Slots[i];
                    bool share = masterAtlas || CanShareSlot(slot);
                    if (!share || !sharedSlots.TryGetValue(slot.Material, out int index))
                    {
                        index = materials.Count;
                        materials.Add(slot.Material);
                        if (share)
                            sharedSlots.Add(slot.Material, index);
                    }
                    slots[i] = new AvatarAtlasMesh.Slot(index, slot.Region.size, slot.Region.position);
                }
                inputs.Add(new AvatarAtlasMesh.Input(item.Entry.Mesh, item.Renderer.transform,
                    item.Renderer as SkinnedMeshRenderer, slots, item.OutfitId, item.BlendShapeNames));
            }

            var geometry = AvatarAtlasMesh.Build(inputs, anchor.transform, materials.Count,
                anchor.name + " Optimized Mesh", (anchor as SkinnedMeshRenderer)?.rootBone, outfitUvChannel: outfitUvChannel);
            generated.Add(geometry.Mesh);
            if (anchor is SkinnedMeshRenderer skinned)
            {
                skinned.sharedMesh = geometry.Mesh;
                skinned.bones = geometry.Bones;
                skinned.localBounds = geometry.LocalBounds;
                for (int i = 0; i < geometry.BlendShapeWeights.Length; i++)
                    skinned.SetBlendShapeWeight(i, geometry.BlendShapeWeights[i]);
            }
            else
            {
                anchor.GetComponent<MeshFilter>().sharedMesh = geometry.Mesh;
                anchor.ResetLocalBounds();
            }
            anchor.sharedMaterials = materials.ToArray();
            if (PrefabUtility.IsPartOfPrefabInstance(anchor))
            {
                PrefabUtility.RecordPrefabInstancePropertyModifications(anchor);
                if (anchor is MeshRenderer)
                    PrefabUtility.RecordPrefabInstancePropertyModifications(anchor.GetComponent<MeshFilter>());
            }

            foreach (Work item in group)
            {
                if (item.Renderer == anchor)
                    continue;
                MeshFilter filter = item.Renderer is MeshRenderer ? item.Renderer.GetComponent<MeshFilter>() : null;
                Object.DestroyImmediate(item.Renderer);
                if (filter)
                    Object.DestroyImmediate(filter);
            }

            result.RebuiltMeshes++;
            result.AtlasedSlots += group.Sum(item => item.Slots.Count(slot => slot.Atlased));
            if (group.Count > 1)
                result.Details.Add("Combined under " + anchor.name + " · " + string.Join(", ", group.Select(item => item.Entry.Label)));
        }

        private static string FindGeometryBlocker(Renderer renderer, Mesh mesh, Material[] materials)
        {
            if (!mesh)
                return "No mesh assigned";
            if (mesh.subMeshCount == 0 || mesh.subMeshCount != materials.Length)
                return "Layered materials or unmatched material slots";
            if (renderer.HasPropertyBlock())
                return "Uses a material property block";
            if (renderer.GetComponent<Cloth>())
                return "Uses cloth simulation";
            if (renderer is MeshRenderer staticRenderer && staticRenderer.additionalVertexStreams)
                return "Uses additional vertex streams";
            return AvatarAtlasMesh.CanRead(mesh, out string reason) ? null : reason;
        }

        private static string FindMergeBlocker(Renderer renderer, Material[] materials, Transform root, bool masterAtlas)
        {
            for (Transform current = renderer.transform; current; current = current.parent)
            {
                if (current.CompareTag("EditorOnly"))
                    return "Uses an EditorOnly object branch";
                if (current == root)
                    break;
            }
            if (materials.Any(material => !material))
                return "Uses a missing material";
            if (!masterAtlas && materials.Any(IsTransparent))
                return "Uses transparent sorting";
            if (renderer.isPartOfStaticBatch || HasLightmap(renderer.lightmapIndex) || HasLightmap(renderer.realtimeLightmapIndex))
                return "Uses static batching or a lightmap";
            return null;
        }

        private static bool HasLightmap(int index) => index >= 0 && index < 65534;

        internal static bool IsTransparent(Material material)
        {
            return material.renderQueue > (int)RenderQueue.GeometryLast ||
                material.GetTag("RenderType", false, string.Empty) == "Transparent" ||
                (material.shader && (material.shader.name.EndsWith("Transparent", StringComparison.OrdinalIgnoreCase) ||
                    material.shader.name.EndsWith("TransparentOutline", StringComparison.OrdinalIgnoreCase)));
        }

        private static bool CanCombine(Work first, Work second, bool masterAtlas = false, bool remapBlendShapes = false)
        {
            if (second.Entry.MergeBlocker != null)
                return false;

            Renderer a = first.Renderer;
            Renderer b = second.Renderer;
            if (PrefabUtility.IsPartOfPrefabInstance(a) || PrefabUtility.IsPartOfPrefabInstance(b) ||
                (!masterAtlas && a.transform.parent != b.transform.parent) ||
                a.gameObject.layer != b.gameObject.layer || GameObjectUtility.GetStaticEditorFlags(a.gameObject) != GameObjectUtility.GetStaticEditorFlags(b.gameObject) ||
                a.shadowCastingMode != b.shadowCastingMode || a.receiveShadows != b.receiveShadows ||
                a.motionVectorGenerationMode != b.motionVectorGenerationMode || a.allowOcclusionWhenDynamic != b.allowOcclusionWhenDynamic ||
                a.lightProbeUsage != b.lightProbeUsage || a.reflectionProbeUsage != b.reflectionProbeUsage ||
                a.probeAnchor != b.probeAnchor || a.lightProbeProxyVolumeOverride != b.lightProbeProxyVolumeOverride ||
                a.renderingLayerMask != b.renderingLayerMask || a.rendererPriority != b.rendererPriority ||
                a.sortingLayerID != b.sortingLayerID || a.sortingOrder != b.sortingOrder ||
                a.staticShadowCaster != b.staticShadowCaster || !CompatibleRayTracing(a, b))
                return false;

            Matrix4x4 matrixA = a.transform.localToWorldMatrix;
            Matrix4x4 matrixB = b.transform.localToWorldMatrix;
            if (!masterAtlas && !matrixA.Equals(matrixB) && (first.Slots.Any(slot => slot.Candidate == null) || second.Slots.Any(slot => slot.Candidate == null) ||
                matrixA.GetColumn(0) != matrixB.GetColumn(0) || matrixA.GetColumn(1) != matrixB.GetColumn(1) || matrixA.GetColumn(2) != matrixB.GetColumn(2)))
                return false;

            if (a is SkinnedMeshRenderer skinA && b is SkinnedMeshRenderer skinB)
            {
                if (skinA.rootBone != skinB.rootBone || skinA.quality != skinB.quality ||
                    skinA.skinnedMotionVectors != skinB.skinnedMotionVectors || skinA.updateWhenOffscreen != skinB.updateWhenOffscreen ||
                    skinA.forceMatrixRecalculationPerRender != skinB.forceMatrixRecalculationPerRender)
                    return false;

                if (!remapBlendShapes)
                {
                    var names = new HashSet<string>();
                    for (int i = 0; i < first.Entry.Mesh.blendShapeCount; i++)
                        names.Add(first.Entry.Mesh.GetBlendShapeName(i));
                    for (int i = 0; i < second.Entry.Mesh.blendShapeCount; i++)
                        if (names.Contains(second.Entry.Mesh.GetBlendShapeName(i)))
                            return false;
                }
            }
            return true;
        }

        private static bool CompatibleRayTracing(Renderer a, Renderer b)
        {
            if (a.rayTracingMode == b.rayTracingMode)
                return true;
            if (b is SkinnedMeshRenderer && a is MeshRenderer)
                (a, b) = (b, a);

            // A rigid attachment becomes weighted geometry when joining a skinned renderer.
            return a is SkinnedMeshRenderer && b is MeshRenderer && a.rayTracingMode == RayTracingMode.DynamicGeometry &&
                (b.rayTracingMode == RayTracingMode.Static || b.rayTracingMode == RayTracingMode.DynamicTransform);
        }

        private static IEnumerable<Renderer> MeshRenderers(GameObject root) =>
            root.GetComponentsInChildren<Renderer>(true).Where(renderer => renderer is SkinnedMeshRenderer || renderer is MeshRenderer);

        private static Mesh GetMesh(Renderer renderer) => renderer is SkinnedMeshRenderer skinned
            ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;

        internal static bool HasUploadId(GameObject avatar)
        {
            Component pipeline = FindUploadPipeline(avatar);
            if (!pipeline)
                return false;
            using (var serialized = new SerializedObject(pipeline))
                return !string.IsNullOrEmpty(serialized.FindProperty("blueprintId")?.stringValue);
        }

        private static void ClearUploadId(GameObject avatar)
        {
            Component pipeline = FindUploadPipeline(avatar);
            if (!pipeline)
                return;
            using (var serialized = new SerializedObject(pipeline))
            {
                SerializedProperty id = serialized.FindProperty("blueprintId");
                if (id == null || string.IsNullOrEmpty(id.stringValue))
                    return;
                id.stringValue = string.Empty;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        private static Component FindUploadPipeline(GameObject avatar) => avatar.GetComponents<Component>()
            .FirstOrDefault(component => component && component.GetType().FullName == "VRC.Core.PipelineManager");

        private static string FindExternalReference(GameObject source)
        {
            if (EditorUtility.IsPersistent(source))
                return null;

            foreach (Component component in source.GetComponentsInChildren<Component>(true))
            {
                if (!component)
                    continue;
                using (var serialized = new SerializedObject(component))
                using (var property = serialized.GetIterator())
                {
                    var visitedReferences = new HashSet<long>();
                    bool enterChildren = true;
                    while (property.Next(enterChildren))
                    {
                        enterChildren = property.propertyType != SerializedPropertyType.ManagedReference ||
                            visitedReferences.Add(property.managedReferenceId);
                        if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_Father")
                            continue;
                        Object reference = property.objectReferenceValue;
                        if (!reference || EditorUtility.IsPersistent(reference))
                            continue;
                        Transform target = reference is Component referencedComponent ? referencedComponent.transform : (reference as GameObject)?.transform;
                        if (target && target != source.transform && !target.IsChildOf(source.transform))
                            return component.GetType().Name + " reference to " + target.name;
                    }
                }
            }
            return null;
        }

        private static string CreateOutputFolder(string name)
        {
            if (!AssetDatabase.IsValidFolder(OutputRoot) &&
                string.IsNullOrEmpty(AssetDatabase.CreateFolder("Assets", Path.GetFileName(OutputRoot))))
                throw new IOException("Could not create the optimizer output folder.");
            string uniquePath = AssetDatabase.GenerateUniqueAssetPath(OutputRoot + "/" + SafeName(name));
            string guid = AssetDatabase.CreateFolder(OutputRoot, Path.GetFileName(uniquePath));
            if (string.IsNullOrEmpty(guid))
                throw new IOException("Could not create an output folder for this avatar.");
            return AssetDatabase.GUIDToAssetPath(guid);
        }

        private static string SafeName(string name)
        {
            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            string result = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim(' ', '.');
            if (result.Length > 80)
                result = result.Substring(0, 80).TrimEnd(' ', '.');
            return string.IsNullOrEmpty(result) ? "Optimized Avatar" : result;
        }

        private static Texture2D SaveAtlasPng(Texture2D texture, string folder)
        {
            string path = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + SafeName(texture.name) + ".png");
            byte[] png = texture.EncodeToPNG();
            if (png == null || png.Length == 0)
                throw new IOException("Unity could not encode " + texture.name + " as a PNG.");
            File.WriteAllBytes(path, png);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer))
                throw new IOException("Unity could not import " + path + ".");

            importer.sRGBTexture = GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat);
            importer.alphaSource = TextureImporterAlphaSource.FromInput;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = Mathf.Max(texture.width, texture.height);
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = texture.mipmapCount > 1;
            importer.wrapMode = texture.wrapMode;
            importer.filterMode = texture.filterMode;
            importer.anisoLevel = texture.anisoLevel;
            importer.SaveAndReimport();

            Texture2D imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (!imported)
                throw new IOException("Unity could not load " + path + ".");
            return imported;
        }

        private static void SaveAsset(Object asset, string folder, string extension)
        {
            string path = AssetDatabase.GenerateUniqueAssetPath(folder + "/" + SafeName(asset.name) + extension);
            AssetDatabase.CreateAsset(asset, path);
            if (!EditorUtility.IsPersistent(asset))
                throw new IOException("Unity did not save " + path + ".");
        }
    }
}
