using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AvatarAtlas
{
    internal static class AvatarAtlasMaterials
    {
        private static readonly string[] LilToonShaders =
        {
            "lilToon", "Hidden/lilToonOutline", "Hidden/lilToonCutout", "Hidden/lilToonCutoutOutline",
            "Hidden/lilToonTransparent", "Hidden/lilToonTransparentOutline", "Hidden/lilToonLite",
            "Hidden/lilToonLiteOutline", "Hidden/lilToonLiteCutout", "Hidden/lilToonLiteCutoutOutline",
            "Hidden/lilToonLiteTransparent", "Hidden/lilToonLiteTransparentOutline"
        };

        private static readonly string[] StandardShaders =
        {
            "Standard", "Standard (Specular setup)", "VRChat/Mobile/Standard Lite"
        };

        private static readonly string[] SimpleShaders =
        {
            "Unlit/Texture", "Unlit/Transparent", "Unlit/Transparent Cutout", "Legacy Shaders/Diffuse",
            "VRChat/Mobile/Diffuse", "VRChat/Mobile/Toon Lit", "VRChat/Mobile/MatCap Lit"
        };

        private static readonly string[] LilToonUvEffects =
        {
            "_UseMain2ndTex", "_UseMain3rdTex", "_UseParallax", "_UsePOM", "_UseGlitter",
            "_UseAudioLink", "_UDIMDiscardCompile"
        };

        private static readonly string[] LilToonAlignedMaps =
        {
            "_MainTex", "_OutlineTex", "_MainColorAdjustMask", "_AlphaMask"
        };

        private static readonly string[] LilToonMainAliases = { "_BaseMap", "_BaseColorMap" };

        private static readonly string[] StandardAlignedMaps =
        {
            "_MainTex", "_MetallicGlossMap", "_SpecGlossMap", "_OcclusionMap", "_DetailMask", "_EmissionMap"
        };

        internal sealed class Candidate
        {
            internal Material Material { get; }
            internal SortedDictionary<string, TextureSlot> Maps { get; }
            internal HashSet<string> MainAliases { get; }

            internal Candidate(Material material, SortedDictionary<string, TextureSlot> maps, HashSet<string> mainAliases)
            {
                Material = material;
                Maps = maps;
                MainAliases = mainAliases;
            }
        }

        internal sealed class TextureSlot
        {
            internal Texture2D Texture { get; }
            internal bool Srgb { get; }

            internal TextureSlot(Texture2D texture, bool srgb)
            {
                Texture = texture;
                Srgb = srgb;
            }
        }

        internal sealed class Atlas
        {
            internal Material Material => Materials[0];
            internal IReadOnlyList<Material> Materials { get; }
            internal IReadOnlyList<Texture2D> Textures { get; }
            internal IReadOnlyList<Rect> Rects { get; }
            internal bool ResolutionReduced { get; }
            internal IReadOnlyList<string> Notes { get; }

            internal Atlas(Material material, Texture2D[] textures, Rect[] rects, bool resolutionReduced,
                IReadOnlyList<string> notes = null)
                : this(Enumerable.Repeat(material, rects.Length).ToArray(), textures, rects, resolutionReduced, notes)
            {
            }

            internal Atlas(Material[] materials, Texture2D[] textures, Rect[] rects, bool resolutionReduced,
                IReadOnlyList<string> notes = null)
            {
                Materials = materials;
                Textures = textures;
                Rects = rects;
                ResolutionReduced = resolutionReduced;
                Notes = notes ?? Array.Empty<string>();
            }
        }

        internal static bool TryDescribe(Material material, out Candidate candidate, out string reason)
        {
            candidate = null;
            if (!material || !material.shader || material.shader.name == "Hidden/InternalErrorShader")
                return Decline("The material or shader is missing.", out reason);
            if (material.isVariant)
                return Decline("The material inherits a Material Variant.", out reason);

            Shader shader = material.shader;
            bool lilToon = LilToonShaders.Contains(shader.name);
            bool standard = StandardShaders.Contains(shader.name);
            if (!lilToon && !standard && !SimpleShaders.Contains(shader.name))
                return Decline($"Texture atlasing is unavailable for {shader.name}.", out reason);
            if (lilToon && (LilToonUvEffects.Any(property => IsEnabled(material, property)) ||
                HasVectorValue(material, "_MainTex_ScrollRotate") || HasVectorValue(material, "_OutlineTex_ScrollRotate") ||
                (material.HasProperty("_DissolveParams") && material.GetVector("_DissolveParams").x != 0)))
                return Decline("The shader uses an effect that depends on the original UV layout.", out reason);

            var maps = new SortedDictionary<string, TextureSlot>(StringComparer.Ordinal);
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            foreach (string property in material.GetTexturePropertyNames())
            {
                Texture texture = material.GetTexture(property);
                if (!texture)
                    continue;

                if (lilToon && LilToonMainAliases.Contains(property) && texture == material.GetTexture("_MainTex") &&
                    HasIdentityTransform(material, property))
                {
                    aliases.Add(property);
                    continue;
                }

                bool aligned = lilToon ? LilToonAlignedMaps.Contains(property) :
                    standard ? StandardAlignedMaps.Contains(property) : property == "_MainTex";
                if (!aligned && IsIndependentTexture(shader.name, property, texture))
                    continue;
                if (!aligned)
                    return Decline($"The shader samples {property} outside the supported UV0 layout.", out reason);
                if (!HasIdentityTransform(material, property))
                    return Decline($"{property} uses texture tiling or offset.", out reason);
                if (!(texture is Texture2D image) || IsUnsupportedFormat(image))
                    return Decline($"{property} must be a supported 2D color or mask texture.", out reason);

                var importer = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(image)) as TextureImporter;
                if (importer != null && (importer.textureType == TextureImporterType.NormalMap ||
                    importer.mipmapFilter != TextureImporterMipFilter.BoxFilter || importer.mipMapsPreserveCoverage ||
                    importer.borderMipmap || importer.fadeout))
                    return Decline($"{property} uses normal-map encoding or custom mipmap settings.", out reason);
                bool srgb = importer != null ? importer.sRGBTexture : GraphicsFormatUtility.IsSRGBFormat(image.graphicsFormat);
                maps.Add(property, new TextureSlot(image, srgb));
            }

            if (!maps.ContainsKey("_MainTex"))
                return Decline("The material has no assigned main texture.", out reason);

            candidate = new Candidate(material, maps, aliases);
            reason = null;
            return true;
        }

        internal static bool AreCompatible(Candidate a, Candidate b)
        {
            if (!CanShareAtlas(a, b))
                return false;
            Material first = a.Material;
            Material second = b.Material;
            if (first == second)
                return true;
            Shader shader = first.shader;
            if (shader != second.shader || first.renderQueue != second.renderQueue ||
                first.enableInstancing != second.enableInstancing || first.doubleSidedGI != second.doubleSidedGI ||
                first.globalIlluminationFlags != second.globalIlluminationFlags ||
                !a.MainAliases.SetEquals(b.MainAliases) ||
                !first.shaderKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal)
                    .SequenceEqual(second.shaderKeywords.OrderBy(keyword => keyword, StringComparer.Ordinal)) ||
                !SerializedRenderSettingsMatch(first, second))
                return false;

            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                int property = shader.GetPropertyNameId(i);
                switch (shader.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color:
                        if (!first.GetColor(property).Equals(second.GetColor(property))) return false;
                        break;
                    case ShaderPropertyType.Vector:
                        if (!first.GetVector(property).Equals(second.GetVector(property))) return false;
                        break;
                    case ShaderPropertyType.Int:
                        if (first.GetInteger(property) != second.GetInteger(property)) return false;
                        break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        if (!first.GetFloat(property).Equals(second.GetFloat(property))) return false;
                        break;
                    case ShaderPropertyType.Texture:
                        string name = shader.GetPropertyName(i);
                        if (a.Maps.ContainsKey(name) || a.MainAliases.Contains(name)) break;
                        if (first.GetTexture(property) != second.GetTexture(property) ||
                            !first.GetTextureOffset(property).Equals(second.GetTextureOffset(property)) ||
                            !first.GetTextureScale(property).Equals(second.GetTextureScale(property))) return false;
                        break;
                    default:
                        return false;
                }
            }

            return true;
        }

        internal static bool CanShareAtlas(Candidate a, Candidate b)
        {
            if (a == null || b == null || a.Maps.Count != b.Maps.Count)
                return false;
            foreach (var pair in a.Maps)
                if (!b.Maps.TryGetValue(pair.Key, out TextureSlot other) || !SamplersMatch(pair.Value, other))
                    return false;
            return true;
        }

        internal static bool TryBuild(IReadOnlyList<Candidate> candidates, int maxSize, int padding,
            out Atlas result, out string reason)
        {
            result = null;
            if (candidates == null || candidates.Count == 0 || candidates[0] == null ||
                candidates.Any(candidate => !CanShareAtlas(candidates[0], candidate)))
                return Decline("These materials cannot share atlas texture pages.", out reason);

            if (maxSize < 16 || maxSize > 8192 || !Mathf.IsPowerOfTwo(maxSize) || padding < 1 || padding >= maxSize / 2)
                return Decline("The atlas size or padding is invalid.", out reason);

            var uniqueTiles = new List<Candidate>();
            var tileBySource = new Dictionary<Material, int>();
            foreach (Candidate candidate in candidates)
            {
                if (tileBySource.ContainsKey(candidate.Material)) continue;
                int tile = uniqueTiles.FindIndex(other => other.Maps.All(map => map.Value.Texture == candidate.Maps[map.Key].Texture));
                if (tile < 0)
                {
                    tile = uniqueTiles.Count;
                    uniqueTiles.Add(candidate);
                }
                tileBySource.Add(candidate.Material, tile);
            }

            Vector2Int[] desired = uniqueTiles.Select(candidate => new Vector2Int(
                candidate.Maps.Values.Max(map => map.Texture.width),
                candidate.Maps.Values.Max(map => map.Texture.height))).ToArray();
            if (!TryFit(desired, maxSize, padding, out RectInt[] tiles, out Vector2Int size, out bool reduced))
                return Decline("The material tiles do not fit at this atlas size and padding.", out reason);

            var textures = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
            var compatibleMaterials = new List<(Candidate source, Material output)>();
            var materialBySource = new Dictionary<Material, Material>();
            try
            {
                foreach (var pair in candidates[0].Maps)
                    textures.Add(pair.Key, BuildTexture(uniqueTiles, pair.Key, pair.Value, tiles, size, padding));

                foreach (Candidate candidate in candidates)
                {
                    if (materialBySource.ContainsKey(candidate.Material)) continue;
                    Material material = compatibleMaterials.FirstOrDefault(pair => AreCompatible(pair.source, candidate)).output;
                    if (!material)
                    {
                        material = new Material(candidate.Material) { name = candidate.Material.name + " Atlas" };
                        compatibleMaterials.Add((candidate, material));
                        foreach (var pair in textures) material.SetTexture(pair.Key, pair.Value);

                        // lilToon mirrors its main map into these aliases for other editor and pipeline integrations.
                        foreach (string alias in candidate.MainAliases) material.SetTexture(alias, textures["_MainTex"]);
                    }
                    materialBySource.Add(candidate.Material, material);
                }

                Rect[] rects = candidates.Select(candidate =>
                {
                    RectInt tile = tiles[tileBySource[candidate.Material]];
                    return new Rect((float)tile.x / size.x, (float)tile.y / size.y,
                        (float)tile.width / size.x, (float)tile.height / size.y);
                }).ToArray();
                result = new Atlas(candidates.Select(candidate => materialBySource[candidate.Material]).ToArray(),
                    textures.Values.ToArray(), rects, reduced);
                reason = null;
                return true;
            }
            catch (Exception exception)
            {
                foreach (var pair in compatibleMaterials) Object.DestroyImmediate(pair.output);
                foreach (Texture2D texture in textures.Values) Object.DestroyImmediate(texture);
                return Decline($"Atlas textures could not be created. {exception.Message}", out reason);
            }
        }

        internal static bool TryBuildBaseColor(IReadOnlyList<Candidate> candidates, int maxSize, int padding,
            out Atlas result, out string reason)
        {
            result = null;
            if (maxSize < 16 || maxSize > 8192 || !Mathf.IsPowerOfTwo(maxSize) || padding < 1 || padding >= maxSize / 2)
                return Decline("The atlas size or padding is invalid.", out reason);

            TextureSlot[] maps = candidates.Select(candidate => candidate.Maps["_MainTex"]).ToArray();
            var sizes = maps.Select(map => new Vector2Int(map.Texture.width, map.Texture.height)).ToArray();
            if (!TryFit(sizes, maxSize, padding, out RectInt[] tiles, out Vector2Int size, out bool reduced))
                return Decline("The base color tiles do not fit at this atlas size and padding.", out reason);

            bool[] blended = candidates.Select(candidate => AvatarAtlasBuilder.IsTransparent(candidate.Material)).ToArray();
            bool[] cutouts = candidates.Select(candidate =>
                candidate.Material.GetTag("RenderType", false, "") == "TransparentCutout" ||
                candidate.Material.IsKeywordEnabled("_ALPHATEST_ON")).ToArray();
            bool useCutout = cutouts.Any(value => value);
            bool useBlend = blended.Any(value => value);
            Shader shader = Shader.Find(useBlend ? "Free Avatar Optimizer/Master Atlas" :
                useCutout ? "Unlit/Transparent Cutout" : "Unlit/Texture");
            if (!shader)
                return Decline("The master atlas shader is unavailable.", out reason);

            Texture2D texture = null;
            Material material = null;
            try
            {
                var pixels = new Color32[size.x * size.y];
                var rects = new Rect[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    Material source = candidates[i].Material;
                    TextureSlot map = maps[i];
                    Color tint = source.HasProperty("_Color") ? source.GetColor("_Color") : Color.white;
                    float cutoff = !AvatarAtlasBuilder.IsTransparent(source) && source.HasProperty("_Cutoff")
                        ? source.GetFloat("_Cutoff") : 0.5f;
                    Color32[] input = ReadTexture(map.Texture, map.Srgb);
                    for (int p = 0; p < input.Length; p++)
                    {
                        Color color = input[p];
                        if (map.Srgb) color = color.linear;
                        color = (color * tint).gamma;
                        if (!blended[i])
                            color.a = !cutouts[i] || color.a >= cutoff ? 1f : 0f;
                        input[p] = color;
                    }
                    RectInt tile = tiles[i];
                    FillTile(pixels, size.x, tile, padding, map.Texture, input, true);
                    rects[i] = new Rect((float)tile.x / size.x, (float)tile.y / size.y,
                        (float)tile.width / size.x, (float)tile.height / size.y);
                }

                // Keep every mip footprint inside the padded tiles.
                int mipCount = 1 + Mathf.FloorToInt(Mathf.Log(padding, 2f));
                texture = new Texture2D(size.x, size.y, TextureFormat.RGBA32, mipCount, false)
                {
                    name = "Master Base Color Atlas",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Trilinear
                };
                texture.SetPixels32(pixels);
                texture.Apply(mipCount > 1, false);
                material = new Material(shader) { mainTexture = texture };
                if (useCutout && !useBlend) material.SetFloat("_Cutoff", 0.5f);
                result = new Atlas(material, new[] { texture }, rects, reduced,
                    new[] { "Baked an unlit base color atlas. Source lighting and shader effects are omitted." });
                reason = null;
                return true;
            }
            catch (Exception exception)
            {
                if (material) Object.DestroyImmediate(material);
                if (texture) Object.DestroyImmediate(texture);
                return Decline("The base color atlas could not be created. " + exception.Message, out reason);
            }
        }

        private static bool IsEnabled(Material material, string property)
        {
            if (!material.HasProperty(property)) return false;
            Shader shader = material.shader;
            int index = shader.FindPropertyIndex(property);
            return shader.GetPropertyType(index) == ShaderPropertyType.Int
                ? material.GetInteger(property) != 0
                : material.GetFloat(property) != 0;
        }

        private static bool HasVectorValue(Material material, string property)
        {
            return material.HasProperty(property) && !material.GetVector(property).Equals(Vector4.zero);
        }

        private static bool HasIdentityTransform(Material material, string property)
        {
            return material.GetTextureScale(property).Equals(Vector2.one) &&
                material.GetTextureOffset(property).Equals(Vector2.zero);
        }

        private static bool IsIndependentTexture(string shader, string property, Texture texture)
        {
            if (texture.width == 1 && texture.height == 1 && texture is Texture2D) return true;
            return shader == "VRChat/Mobile/MatCap Lit" && property == "_MatCap";
        }

        private static bool IsUnsupportedFormat(Texture2D texture)
        {
            GraphicsFormat format = texture.graphicsFormat;
            return GraphicsFormatUtility.IsHDRFormat(format) || GraphicsFormatUtility.IsSignedFormat(format) ||
                GraphicsFormatUtility.IsIntegerFormat(format) || GraphicsFormatUtility.IsDepthFormat(format);
        }

        private static bool SamplersMatch(TextureSlot first, TextureSlot second)
        {
            Texture2D a = first.Texture;
            Texture2D b = second.Texture;
            return first.Srgb == second.Srgb && a.filterMode == b.filterMode && a.anisoLevel == b.anisoLevel &&
                a.mipMapBias.Equals(b.mipMapBias) && (a.mipmapCount > 1) == (b.mipmapCount > 1);
        }

        private static bool SerializedRenderSettingsMatch(Material first, Material second)
        {
            using (var firstData = new SerializedObject(first))
            using (var secondData = new SerializedObject(second))
            {
                return SerializedProperty.DataEquals(firstData.FindProperty("stringTagMap"), secondData.FindProperty("stringTagMap")) &&
                    SerializedProperty.DataEquals(firstData.FindProperty("disabledShaderPasses"), secondData.FindProperty("disabledShaderPasses"));
            }
        }

        private static bool Decline(string message, out string reason)
        {
            reason = message;
            return false;
        }

        internal static bool TryFit(Vector2Int[] desired, int maxSize, int padding, out RectInt[] tiles,
            out Vector2Int size, out bool reduced)
        {
            if (TryPack(desired, maxSize, padding, out tiles, out size))
            {
                reduced = false;
                return true;
            }

            reduced = true;
            var scaled = new Vector2Int[desired.Length];
            for (int i = 0; i < scaled.Length; i++) scaled[i] = Vector2Int.one;
            if (!TryPack(scaled, maxSize, padding, out tiles, out size))
                return false;

            float lower = 0;
            float upper = 1;
            for (int attempt = 0; attempt < 14; attempt++)
            {
                float scale = (lower + upper) * 0.5f;
                for (int i = 0; i < scaled.Length; i++)
                    scaled[i] = new Vector2Int(Mathf.Max(1, Mathf.FloorToInt(desired[i].x * scale)),
                        Mathf.Max(1, Mathf.FloorToInt(desired[i].y * scale)));
                if (TryPack(scaled, maxSize, padding, out RectInt[] trial, out Vector2Int trialSize))
                {
                    lower = scale;
                    tiles = trial;
                    size = trialSize;
                }
                else
                {
                    upper = scale;
                }
            }

            return true;
        }

        private static bool TryPack(Vector2Int[] dimensions, int maxSize, int padding, out RectInt[] tiles,
            out Vector2Int size)
        {
            int minimumWidth = Mathf.NextPowerOfTwo(dimensions.Max(tile => tile.x) + padding * 2);
            int minimumHeight = Mathf.NextPowerOfTwo(dimensions.Max(tile => tile.y) + padding * 2);
            tiles = null;
            size = Vector2Int.zero;
            if (minimumWidth > maxSize || minimumHeight > maxSize) return false;

            int[] order = Enumerable.Range(0, dimensions.Length)
                .OrderByDescending(i => Mathf.Max(dimensions[i].x, dimensions[i].y))
                .ThenByDescending(i => dimensions[i].x * (long)dimensions[i].y).ToArray();
            long minimumArea = dimensions.Sum(tile => (tile.x + padding * 2L) * (tile.y + padding * 2L));
            long bestArea = long.MaxValue;
            for (int width = minimumWidth; width <= maxSize; width *= 2)
            for (int height = minimumHeight; height <= maxSize; height *= 2)
            {
                long area = width * (long)height;
                if (area < minimumArea || area >= bestArea) continue;
                if (!TryPackAtSize(dimensions, order, width, height, padding, out RectInt[] trial)) continue;
                bestArea = area;
                size = new Vector2Int(width, height);
                tiles = trial;
            }

            return tiles != null;
        }

        private static bool TryPackAtSize(Vector2Int[] dimensions, int[] order, int width, int height,
            int padding, out RectInt[] tiles)
        {
            tiles = new RectInt[dimensions.Length];
            var spaces = new List<RectInt> { new RectInt(0, 0, width, height) };
            foreach (int index in order)
            {
                Vector2Int tile = dimensions[index];
                int outerWidth = tile.x + 2 * padding;
                int outerHeight = tile.y + 2 * padding;
                int best = -1;
                int bestSide = int.MaxValue;
                for (int i = 0; i < spaces.Count; i++)
                {
                    RectInt space = spaces[i];
                    if (space.width < outerWidth || space.height < outerHeight) continue;
                    int side = Mathf.Min(space.width - outerWidth, space.height - outerHeight);
                    if (side >= bestSide) continue;
                    best = i;
                    bestSide = side;
                }

                if (best < 0) return false;
                RectInt available = spaces[best];
                spaces.RemoveAt(best);
                tiles[index] = new RectInt(available.x + padding, available.y + padding, tile.x, tile.y);
                int right = available.width - outerWidth;
                int above = available.height - outerHeight;
                bool fullHeightOnRight = right > above;
                if (right > 0)
                    spaces.Add(new RectInt(available.x + outerWidth, available.y,
                        right, fullHeightOnRight ? available.height : outerHeight));
                if (above > 0)
                    spaces.Add(new RectInt(available.x, available.y + outerHeight,
                        fullHeightOnRight ? outerWidth : available.width, above));
            }

            return true;
        }

        private static Texture2D BuildTexture(IReadOnlyList<Candidate> candidates, string property, TextureSlot reference,
            RectInt[] tiles, Vector2Int size, int padding)
        {
            Texture2D source = reference.Texture;
            // Stop generating mips before a filter footprint can extend beyond the padded tile.
            int mipCount = source.mipmapCount > 1
                ? Mathf.Min(1 + Mathf.FloorToInt(Mathf.Log(Mathf.Max(size.x, size.y), 2)),
                    1 + Mathf.FloorToInt(Mathf.Log(Mathf.Max(1, padding / Mathf.Max(1, source.anisoLevel)), 2)))
                : 1;
            var atlas = new Texture2D(size.x, size.y, TextureFormat.RGBA32, mipCount, !reference.Srgb)
            {
                name = candidates[0].Material.name + " " + property.TrimStart('_') + " Atlas",
                filterMode = source.filterMode,
                anisoLevel = source.anisoLevel,
                mipMapBias = source.mipMapBias,
                wrapMode = TextureWrapMode.Clamp
            };

            try
            {
                var pixels = new Color32[size.x * size.y];
                var tilePixels = new Dictionary<Texture2D, Color32[]>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    Texture2D image = candidates[i].Maps[property].Texture;
                    if (!tilePixels.TryGetValue(image, out Color32[] input))
                    {
                        input = ReadTexture(image, reference.Srgb);
                        tilePixels.Add(image, input);
                    }

                    FillTile(pixels, size.x, tiles[i], padding, image, input, reference.Srgb);
                }

                atlas.SetPixels32(pixels);
                atlas.Apply(mipCount > 1, false);
                return atlas;
            }
            catch
            {
                Object.DestroyImmediate(atlas);
                throw;
            }
        }

        internal static Color32[] ReadTexture(Texture2D image, bool srgb)
        {
            if (image.isReadable)
            {
                try { return image.GetPixels32(); }
                catch (UnityException) { /* Some compressed formats only support GPU readback. */ }
            }

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException($"{image.name} needs an active Unity graphics device for readback.");

            RenderTexture savedTarget = RenderTexture.active;
            bool savedColorWrite = GL.sRGBWrite;
            var target = RenderTexture.GetTemporary(image.width, image.height, 0, RenderTextureFormat.ARGB32,
                srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            Texture2D readable = null;
            try
            {
                GL.sRGBWrite = srgb && QualitySettings.activeColorSpace == ColorSpace.Linear;
                Graphics.Blit(image, target);
                RenderTexture.active = target;
                readable = new Texture2D(image.width, image.height, TextureFormat.RGBA32, false, !srgb);
                readable.ReadPixels(new Rect(0, 0, image.width, image.height), 0, 0, false);
                return readable.GetPixels32();
            }
            finally
            {
                GL.sRGBWrite = savedColorWrite;
                RenderTexture.active = savedTarget;
                if (readable) Object.DestroyImmediate(readable);
                RenderTexture.ReleaseTemporary(target);
            }
        }

        private static void FillTile(Color32[] output, int stride, RectInt tile, int padding,
            Texture2D source, Color32[] pixels, bool srgb)
        {
            bool exactSize = tile.width == source.width && tile.height == source.height;
            for (int y = -padding; y < tile.height + padding; y++)
            {
                int outputBase = (tile.y + y) * stride + tile.x;
                int tileY = WrapPixel(y, tile.height, source.wrapModeV);
                for (int x = -padding; x < tile.width + padding; x++)
                {
                    int tileX = WrapPixel(x, tile.width, source.wrapModeU);
                    if (exactSize)
                    {
                        output[outputBase + x] = pixels[tileY * source.width + tileX];
                        continue;
                    }

                    float sourceX = (tileX + 0.5f) * source.width / tile.width - 0.5f;
                    float sourceY = (tileY + 0.5f) * source.height / tile.height - 0.5f;
                    if (source.filterMode == FilterMode.Point)
                    {
                        int nearestX = Mathf.Clamp(Mathf.FloorToInt(sourceX + 0.5f), 0, source.width - 1);
                        int nearestY = Mathf.Clamp(Mathf.FloorToInt(sourceY + 0.5f), 0, source.height - 1);
                        output[outputBase + x] = pixels[nearestY * source.width + nearestX];
                    }
                    else
                    {
                        output[outputBase + x] = SampleLinear(source, pixels, sourceX, sourceY, srgb);
                    }
                }
            }
        }

        private static Color32 SampleLinear(Texture2D texture, Color32[] pixels, float x, float y, bool srgb)
        {
            int x0 = Mathf.FloorToInt(x);
            int y0 = Mathf.FloorToInt(y);
            int left = WrapPixel(x0, texture.width, texture.wrapModeU);
            int right = WrapPixel(x0 + 1, texture.width, texture.wrapModeU);
            int bottom = WrapPixel(y0, texture.height, texture.wrapModeV) * texture.width;
            int top = WrapPixel(y0 + 1, texture.height, texture.wrapModeV) * texture.width;
            Color lowerLeft = pixels[bottom + left];
            Color lowerRight = pixels[bottom + right];
            Color upperLeft = pixels[top + left];
            Color upperRight = pixels[top + right];
            if (srgb && QualitySettings.activeColorSpace == ColorSpace.Linear)
            {
                Color linear = Color.LerpUnclamped(Color.LerpUnclamped(lowerLeft.linear, lowerRight.linear, x - x0),
                    Color.LerpUnclamped(upperLeft.linear, upperRight.linear, x - x0), y - y0);
                return linear.gamma;
            }

            return Color.LerpUnclamped(Color.LerpUnclamped(lowerLeft, lowerRight, x - x0),
                Color.LerpUnclamped(upperLeft, upperRight, x - x0), y - y0);
        }

        internal static int WrapPixel(int pixel, int size, TextureWrapMode wrap)
        {
            switch (wrap)
            {
                case TextureWrapMode.Repeat:
                    return (pixel % size + size) % size;
                case TextureWrapMode.Mirror:
                    int period = size * 2;
                    int repeated = (pixel % period + period) % period;
                    return repeated < size ? repeated : period - 1 - repeated;
                case TextureWrapMode.MirrorOnce:
                    return Mathf.Clamp(pixel < 0 ? -pixel - 1 : pixel, 0, size - 1);
                default:
                    return Mathf.Clamp(pixel, 0, size - 1);
            }
        }
    }
}
