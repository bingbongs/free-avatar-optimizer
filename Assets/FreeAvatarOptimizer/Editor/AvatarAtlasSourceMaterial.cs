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
    internal static class AvatarAtlasSourceMaterial
    {
        private enum Alpha { Opaque, Cutout, Transparent }
        private enum Page { Color, OutlineColor, OutlineMask }
        private static readonly Vector4 NeutralTone = new Vector4(0f, 1f, 1f, 1f);
        private static readonly string[] LilLightingGlobals =
        {
            "_AsUnlit", "_FlipNormal", "_BackfaceForceShadow", "_BackfaceColor", "_VertexLightStrength",
            "_LightMinLimit", "_LightMaxLimit", "_BeforeExposureLimit", "_MonochromeLighting",
            "_lilDirectionalLightStrength", "_LightDirectionOverride", "_AAStrength", "_EnvRimBorder", "_EnvRimBlur",
            "_UseShadow", "_UseRimShade", "_UseRim", "_UseBacklight"
        };
        private static readonly string[] LilLightingKeywords =
        {
            "_REQUIRE_UV2", "AUTO_KEY_VALUE", "_METALLICGLOSSMAP", "GEOM_TYPE_LEAF", "ANTI_FLICKER"
        };

        private sealed class Tile
        {
            internal Rect Bounds;
            internal Map Main, Outline, WidthMask, AlphaMask;
            internal Color Tint = Color.white, OutlineTint = Color.white;
            internal Vector4 Tone = NeutralTone, OutlineTone = NeutralTone;
            internal Alpha AlphaMode;
            internal float Cutoff, OutlineWidth, OutlineTintMix;
            internal int WidthChannel, MaskMode;
            internal float MaskScale = 1f, MaskOffset;
            internal bool IgnoreAlpha;
        }

        private sealed class Map
        {
            internal Texture2D Image;
            internal Vector2 Scale, Offset;
            internal TextureWrapMode WrapU, WrapV;
            internal FilterMode Filter;
            internal int Width, Height;
            internal bool Srgb;
        }

        internal static bool TryBuild(IReadOnlyList<Material> materials, IReadOnlyList<Rect> uvBounds, int maxSize,
            int padding, out AvatarAtlasMaterials.Atlas atlas, out string reason)
        {
            atlas = null;
            reason = null;
            if (materials == null || uvBounds == null || materials.Count == 0 || materials.Count != uvBounds.Count ||
                uvBounds.Any(bounds => !Valid(bounds)))
                return Fail("Every source slot needs finite, nonempty atlas UV bounds.", out reason);
            if (maxSize < 16 || maxSize > 8192 || !Mathf.IsPowerOfTwo(maxSize) || padding < 1 || padding * 2 >= maxSize)
                return Fail("The atlas size or padding is invalid.", out reason);

            var notes = new HashSet<string>(StringComparer.Ordinal);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Tile[] tiles = materials.Select((material, index) => Describe(material, uvBounds[index], linear, notes)).ToArray();
            bool transparent = tiles.Any(tile => tile.AlphaMode == Alpha.Transparent);
            bool cutout = tiles.Any(tile => tile.AlphaMode == Alpha.Cutout);
            bool outlines = tiles.Any(tile => tile.OutlineWidth > 0);
            Material template = ChooseSource(materials, transparent, cutout, outlines);
            if (!template)
                return Fail("No selected source shader can represent the combined atlas and its alpha mode. Keep shaders and their slots for these materials.", out reason);

            if (materials.Any(material => material && material.shader != template.shader))
                notes.Add("One material uses " + template.shader.name + ". Surfaces from other source shaders share its lighting and rendering options.");
            bool outlineSupported = outlines && (IsPoi(template) || IsLil(template) && Named(template, "Outline"));
            if (outlines && !outlineSupported)
                notes.Add("The chosen source shader does not have the outline pass used by some source materials.");
            if (materials.Where(material => material && material.shader == template.shader).Distinct().Count() > 1)
                notes.Add("The source shader's lighting, culling, and other global options are shared across the combined material.");

            Vector2Int[] desired = tiles.Select(tile => TileSize(tile, maxSize)).ToArray();
            if (!AvatarAtlasMaterials.TryFit(desired, maxSize, padding, out RectInt[] packed, out Vector2Int size, out bool reduced))
                return Fail("The material tiles do not fit the selected atlas size.", out reason);

            var textures = new List<Texture2D>();
            Material output = null;
            try
            {
                output = new Material(template) { name = template.name + " Source Shader Atlas" };
                if (IsLil(template))
                    CopyDominantLilLighting(output, materials);
                var readable = new Dictionary<Texture2D, Color32[]>();
                Texture2D main = BakePage(tiles, packed, size, padding, Page.Color, linear, readable);
                textures.Add(main);
                SetMap(output, MainProperty(template), main);
                if (IsLil(output))
                {
                    SetMap(output, "_BaseMap", main);
                    SetMap(output, "_BaseColorMap", main);
                }
                SetColor(output, MainTintProperty(output), Color.white);
                ConfigureMain(output, transparent, cutout);

                if (outlineSupported)
                {
                    Texture2D color = BakePage(tiles, packed, size, padding, Page.OutlineColor, linear, readable);
                    textures.Add(color);
                    Texture2D mask = BakePage(tiles, packed, size, padding, Page.OutlineMask, linear, readable);
                    textures.Add(mask);
                    ConfigureOutline(output, color, mask, tiles.Max(tile => tile.OutlineWidth), transparent);
                }

                var rects = packed.Select(tile => new Rect((float)tile.x / size.x, (float)tile.y / size.y,
                    (float)tile.width / size.x, (float)tile.height / size.y)).ToArray();
                atlas = new AvatarAtlasMaterials.Atlas(output, textures.ToArray(), rects, reduced,
                    notes.OrderBy(note => note, StringComparer.Ordinal).ToArray());
                return true;
            }
            catch (Exception exception)
            {
                if (output) Object.DestroyImmediate(output);
                foreach (Texture2D texture in textures) Object.DestroyImmediate(texture);
                return Fail("Source-shader atlas generation failed. " + exception.Message, out reason);
            }
        }

        internal static string OutfitProperty(int group) => "_UDIMDiscardRow" + ((group - 1) / 4) + "_" + ((group - 1) % 4);

        internal static bool UsesTransparency(Material material) => material && material.shader &&
            ClassifyAlpha(material) == Alpha.Transparent;

        internal static bool TryConfigureOutfits(Material material, int uvChannel, out string reason)
        {
            reason = null;
            if (!material || uvChannel < 1 || uvChannel > 3 || !material.HasProperty("_UDIMDiscardUV") ||
                !Enumerable.Range(1, 16).All(group => material.HasProperty(OutfitProperty(group))))
                return Fail("The source shader does not support native outfit UV tiles on an available UV channel.", out reason);

            if (IsPoi(material) && material.HasProperty("_EnableUDIMDiscardOptions"))
            {
                SetNumber(material, "_EnableUDIMDiscardOptions", 1);
                material.EnableKeyword("POI_UDIMDISCARD");
                for (int group = 1; group <= 16; group++)
                    material.SetOverrideTag(OutfitProperty(group) + "Animated", "1");
            }
            else if (IsLil(material) && material.HasProperty("_UDIMDiscardCompile") && !Named(material, "Lite"))
            {
                SetNumber(material, "_UDIMDiscardCompile", 1);
            }
            else
            {
                return Fail("The selected source shader has no supported native outfit discard.", out reason);
            }

            SetNumber(material, "_UDIMDiscardUV", uvChannel);
            SetNumber(material, "_UDIMDiscardMode", 0);
            for (int group = 1; group <= 16; group++) SetOutfitVisible(material, group, true);
            return true;
        }

        internal static void SetOutfitVisible(Material material, int group, bool visible)
        {
            if (group >= 1 && group <= 16) SetNumber(material, OutfitProperty(group), visible ? 0 : 1);
        }

        private static Material ChooseSource(IReadOnlyList<Material> materials, bool transparent, bool cutout, bool outlines)
        {
            var sources = materials.Where(material => material && material.shader && MainProperty(material) != null &&
                Number(material, "_ShaderOptimizerEnabled", 0) == 0).ToArray();
            var counts = sources.GroupBy(material => material.shader).ToDictionary(group => group.Key, group => group.Count());
            return sources.Where(material => CanRepresentAlpha(material, transparent, cutout))
                .OrderByDescending(material => counts[material.shader])
                .ThenByDescending(material => outlines && (IsPoi(material) || Named(material, "Outline")))
                .ThenByDescending(material => IsPoi(material) || IsLil(material))
                .ThenByDescending(material => materials.Count(other => other && other.shader == material.shader &&
                    other.shaderKeywords.SequenceEqual(material.shaderKeywords)))
                .FirstOrDefault();
        }

        private static bool CanRepresentAlpha(Material material, bool transparent, bool cutout)
        {
            if (IsPoi(material)) return material.HasProperty("_Mode") && material.HasProperty("_SrcBlend");
            if (IsLil(material))
            {
                if (Named(material, "Fur") || Named(material, "Refraction") || Named(material, "Gem")) return false;
                if (transparent) return Named(material, "Transparent");
                return !cutout || Named(material, "Cutout") || Named(material, "Transparent");
            }
            if (IsStandard(material)) return true;
            if (transparent) return material.shader.name == "Unlit/Transparent";
            if (cutout) return material.shader.name == "Unlit/Transparent Cutout";
            return material.shader.name == "Unlit/Texture" || material.shader.name == "VRChat/Mobile/Toon Lit" ||
                material.shader.name == "VRChat/Mobile/Diffuse";
        }

        private static void CopyDominantLilLighting(Material target, IReadOnlyList<Material> materials)
        {
            Material donor = materials.Where(material => material && material.shader && IsLil(material) &&
                    !UsesTransparency(material) && !Named(material, "Fur") && !Named(material, "Refraction") && !Named(material, "Gem"))
                .GroupBy(material => (material.shader, Number(material, "_UseShadow", 0), Number(material, "_UseRimShade", 0),
                    Number(material, "_UseRim", 0), Number(material, "_UseBacklight", 0)))
                .OrderByDescending(group => group.Count()).Select(group => group.First()).FirstOrDefault();
            if (!donor) return;

            Shader shader = target.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                string name = shader.GetPropertyName(i);
                if (!LilLightingGlobals.Contains(name) && !name.StartsWith("_Shadow", StringComparison.Ordinal) &&
                    !name.StartsWith("_Rim", StringComparison.Ordinal) && !name.StartsWith("_Backlight", StringComparison.Ordinal))
                    continue;
                int sourceIndex = donor.shader.FindPropertyIndex(name);
                ShaderPropertyType type = shader.GetPropertyType(i);
                if (sourceIndex < 0 || donor.shader.GetPropertyType(sourceIndex) != type) continue;

                switch (type)
                {
                    case ShaderPropertyType.Color: target.SetColor(name, donor.GetColor(name)); break;
                    case ShaderPropertyType.Vector: target.SetVector(name, donor.GetVector(name)); break;
                    case ShaderPropertyType.Int: target.SetInteger(name, donor.GetInteger(name)); break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: target.SetFloat(name, donor.GetFloat(name)); break;
                    case ShaderPropertyType.Texture:
                        // The former shader variant's UV0 masks no longer match the new atlas coordinates.
                        target.SetTexture(name, null);
                        break;
                }
            }

            foreach (string keyword in LilLightingKeywords)
                if (shader.keywordSpace.FindKeyword(keyword).isValid && donor.shader.keywordSpace.FindKeyword(keyword).isValid)
                    SetKeyword(target, keyword, donor.IsKeywordEnabled(keyword));
        }

        private static Tile Describe(Material material, Rect bounds, bool linear, HashSet<string> notes)
        {
            var tile = new Tile { Bounds = bounds };
            if (!material || !material.shader)
            {
                notes.Add("A slot without a source material uses neutral white.");
                return tile;
            }

            bool poi = IsPoi(material);
            bool lil = IsLil(material);
            tile.Main = MapFrom(material, MainProperty(material), notes);
            tile.Tint = ReadColor(material, MainTintProperty(material), linear);
            tile.AlphaMode = ClassifyAlpha(material);
            tile.Cutoff = IsStandard(material) && tile.AlphaMode == Alpha.Transparent ? 0f :
                Mathf.Clamp01(Number(material, "_Cutoff", tile.AlphaMode == Alpha.Cutout ? .5f : 0));
            tile.IgnoreAlpha = poi && Number(material, "_MainIgnoreTexAlpha", 0) != 0;
            if (lil) tile.Tone = Vector(material, "_MainTexHSVG", NeutralTone);
            tile.MaskMode = Mathf.RoundToInt(Number(material, poi ? "_MainAlphaMaskMode" : "_AlphaMaskMode", 0));
            tile.AlphaMask = tile.MaskMode == 0 ? null : MapFrom(material, "_AlphaMask", notes);
            tile.MaskScale = Number(material, poi ? "_AlphaMaskBlendStrength" : "_AlphaMaskScale", 1);
            tile.MaskOffset = Number(material, "_AlphaMaskValue", 0);
            if (lil && tile.AlphaMask != null && tile.Main != null)
            {
                tile.AlphaMask.Offset += Vector2.Scale(tile.Main.Offset, tile.AlphaMask.Scale);
                tile.AlphaMask.Scale = Vector2.Scale(tile.AlphaMask.Scale, tile.Main.Scale);
            }

            bool outline = poi && Number(material, "_EnableOutlines", 0) > 0 ||
                lil && (Named(material, "Outline") || Number(material, "_UseOutline", 0) > 0);
            if (outline)
            {
                tile.OutlineWidth = Mathf.Max(0, Number(material, poi ? "_LineWidth" : "_OutlineWidth", 0));
                tile.Outline = MapFrom(material, poi ? "_OutlineTexture" : "_OutlineTex", notes);
                tile.OutlineTint = ReadColor(material, poi ? "_LineColor" : "_OutlineColor", linear);
                tile.WidthMask = MapFrom(material, poi ? "_OutlineMask" : "_OutlineWidthMask", notes);
                tile.WidthChannel = poi ? Mathf.RoundToInt(Number(material, "_OutlineMaskChannel", 0)) : 0;
                tile.OutlineTintMix = poi ? Number(material, "_OutlineTintMix", 0) : 0;
                if (lil) tile.OutlineTone = Vector(material, "_OutlineTexHSVG", NeutralTone);
            }

            if (poi && (Number(material, "_MainTexUV", 0) != 0 || Vector(material, "_MainTexPan", Vector4.zero) != Vector4.zero ||
                Number(material, "_MainTexStochastic", 0) != 0 || Number(material, "_MainColorAdjustToggle", 0) != 0) ||
                lil && (Vector(material, "_MainTex_ScrollRotate", Vector4.zero) != Vector4.zero ||
                Number(material, "_UseMain2ndTex", 0) != 0 || Number(material, "_UseMain3rdTex", 0) != 0))
                notes.Add(material.name + " uses source UV or layer effects that may differ on a single atlas material.");
            return tile;
        }

        private static Alpha ClassifyAlpha(Material material)
        {
            if (IsPoi(material))
            {
                if (Number(material, "_AlphaForceOpaque", 0) != 0) return Alpha.Opaque;
                int mode = Mathf.RoundToInt(Number(material, "_Mode", 0));
                if (mode == 1) return Alpha.Cutout;
                if (mode >= 2 || Number(material, "_DstBlend", 0) != 0) return Alpha.Transparent;
                return Alpha.Opaque;
            }
            if (IsLil(material) && Named(material, "Transparent"))
                return Number(material, "_SrcBlend", 1) == (int)BlendMode.One && Number(material, "_DstBlend", 0) == 0
                    ? Alpha.Cutout : Alpha.Transparent;
            if (Named(material, "Cutout") || material.GetTag("RenderType", false) == "TransparentCutout" ||
                material.IsKeywordEnabled("_ALPHATEST_ON") || IsStandard(material) && Number(material, "_Mode", 0) == 1)
                return Alpha.Cutout;
            if (Named(material, "Transparent") || material.GetTag("RenderType", false) == "Transparent" ||
                material.renderQueue >= (int)RenderQueue.Transparent || IsStandard(material) && Number(material, "_Mode", 0) >= 2)
                return Alpha.Transparent;
            return Alpha.Opaque;
        }

        private static void ConfigureMain(Material material, bool transparent, bool cutout)
        {
            bool poi = IsPoi(material);
            bool lil = IsLil(material);
            bool nativeTransparent = lil && Named(material, "Transparent");
            if (poi)
            {
                SetNumber(material, "_Mode", transparent ? 9 : cutout ? 1 : 0);
                SetNumber(material, "_AlphaForceOpaque", transparent || cutout ? 0 : 1);
                SetNumber(material, "_AlphaPremultiply", 0);
                SetNumber(material, "_AlphaToCoverage", 0);
                SetNumber(material, "_AlphaSharpenedA2C", 0);
                SetNumber(material, "_MainAlphaMaskMode", 0);
                SetNumber(material, "_MainIgnoreTexAlpha", 0);
                SetNumber(material, "_MainTexUV", 0);
                SetNumber(material, "_MainTexStochastic", 0);
                SetVector(material, "_MainTexPan", Vector4.zero);
                material.EnableKeyword("PROP_MAINTEX");
            }
            else if (lil)
            {
                SetNumber(material, "_AlphaMaskMode", 0);
                SetVector(material, "_MainTex_ScrollRotate", Vector4.zero);
                SetVector(material, "_MainTexHSVG", NeutralTone);
            }
            else if (IsStandard(material))
            {
                SetNumber(material, "_Mode", transparent ? 2 : cutout ? 1 : 0);
                SetKeyword(material, "_ALPHATEST_ON", cutout && !transparent);
                SetKeyword(material, "_ALPHABLEND_ON", transparent);
                SetKeyword(material, "_ALPHAPREMULTIPLY_ON", false);
            }

            bool blend = transparent || nativeTransparent;
            SetNumber(material, "_BlendOp", (int)BlendOp.Add);
            SetNumber(material, "_SrcBlend", blend && !nativeTransparent ? (int)BlendMode.SrcAlpha : (int)BlendMode.One);
            SetNumber(material, "_DstBlend", blend ? (int)BlendMode.OneMinusSrcAlpha : (int)BlendMode.Zero);
            SetNumber(material, "_ZWrite", transparent && IsStandard(material) ? 0 : 1);
            SetNumber(material, "_Cutoff", blend ? .001f : cutout ? .5f : 0);
            if (poi)
            {
                SetNumber(material, "_AddSrcBlend", transparent ? (int)BlendMode.SrcAlpha : (int)BlendMode.One);
                SetNumber(material, "_AddDstBlend", (int)BlendMode.One);
            }
            material.renderQueue = transparent ? poi ? 2460 : (int)RenderQueue.Transparent :
                nativeTransparent ? 2460 : cutout ? (int)RenderQueue.AlphaTest : (int)RenderQueue.Geometry;
            material.SetOverrideTag("RenderType", blend && !poi ? "Transparent" : blend || cutout ? "TransparentCutout" : "Opaque");
        }

        private static void ConfigureOutline(Material material, Texture2D color, Texture2D mask, float width, bool transparent)
        {
            bool poi = IsPoi(material);
            SetColor(material, poi ? "_LineColor" : "_OutlineColor", Color.white);
            SetNumber(material, poi ? "_LineWidth" : "_OutlineWidth", width);
            SetMap(material, poi ? "_OutlineTexture" : "_OutlineTex", color);
            SetMap(material, poi ? "_OutlineMask" : "_OutlineWidthMask", mask);
            if (poi)
            {
                SetNumber(material, "_EnableOutlines", 1);
                SetNumber(material, "_OutlineMaskChannel", 0);
                SetNumber(material, "_OutlineAlphaMaskChannel", 3);
                SetNumber(material, "_OutlineColorMaskChannel", 4);
                SetNumber(material, "_OutlineTintMix", 0);
                SetNumber(material, "_OutlineTextureUV", 0);
                SetNumber(material, "_OutlineMaskUV", 0);
                SetNumber(material, "_OutlineGlobalMask", 0);
                SetVector(material, "_OutlineTexturePan", Vector4.zero);
                SetVector(material, "_OutlineMaskPan", Vector4.zero);
                SetVector(material, "_OutlineMaskVertexMask", Vector4.zero);
                material.EnableKeyword("PROP_OUTLINEMASK");
                material.EnableKeyword("PROP_OUTLINETEXTURE");
            }
            else
            {
                SetNumber(material, "_OutlineVertexR2Width", 0);
                SetColor(material, "_OutlineLitColor", Color.clear);
                SetVector(material, "_OutlineTex_ScrollRotate", Vector4.zero);
                SetVector(material, "_OutlineTexHSVG", NeutralTone);
            }

            if (transparent)
            {
                SetNumber(material, "_OutlineSrcBlend", poi ? (int)BlendMode.SrcAlpha : (int)BlendMode.One);
                SetNumber(material, "_OutlineDstBlend", (int)BlendMode.OneMinusSrcAlpha);
            }
        }

        private static Texture2D BakePage(Tile[] tiles, RectInt[] packed, Vector2Int size, int padding, Page page, bool linear,
            Dictionary<Texture2D, Color32[]> readable)
        {
            bool colorPage = page != Page.OutlineMask;
            bool mipmaps = colorPage && tiles.Any(tile => tile.Main != null && tile.Main.Image.mipmapCount > 1);
            int mipCount = mipmaps ? 1 + Mathf.FloorToInt(Mathf.Log(padding, 2)) : 1;
            var texture = new Texture2D(size.x, size.y, TextureFormat.RGBA32, mipCount, !colorPage)
            {
                name = page == Page.Color ? "Source Shader Atlas Color" : page == Page.OutlineColor ?
                    "Source Shader Atlas Outline" : "Source Shader Atlas Outline Mask",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = page == Page.OutlineMask || tiles.Any(tile => tile.Main != null && tile.Main.Filter != FilterMode.Point)
                    ? FilterMode.Bilinear : FilterMode.Point
            };
            try
            {
                float maxWidth = tiles.Max(tile => tile.OutlineWidth);
                var pixels = new Color32[size.x * size.y];
                for (int i = 0; i < tiles.Length; i++)
                    BakeTile(pixels, size.x, tiles[i], packed[i], padding, page, linear, maxWidth, readable);
                texture.SetPixels32(pixels);
                texture.Apply(mipCount > 1, false);
                return texture;
            }
            catch
            {
                Object.DestroyImmediate(texture);
                throw;
            }
        }

        private static void BakeTile(Color32[] output, int stride, Tile tile, RectInt rect, int padding, Page page,
            bool linear, float maxWidth, Dictionary<Texture2D, Color32[]> readable)
        {
            if (page != Page.Color && tile.OutlineWidth <= 0) return;
            Color32[] main = Pixels(tile.Main, readable);
            Color32[] line = page == Page.OutlineColor ? Pixels(tile.Outline, readable) : null;
            Color32[] width = page == Page.OutlineMask ? Pixels(tile.WidthMask, readable) : null;
            Color32[] mask = Pixels(tile.AlphaMask, readable);
            bool raw = tile.Main != null && tile.Main.Filter == FilterMode.Point && (!linear || tile.Main.Srgb) &&
                tile.Tint == Color.white && tile.Tone == NeutralTone && tile.MaskMode == 0;

            for (int y = -padding; y < rect.height + padding; y++)
            {
                int row = (rect.y + y) * stride + rect.x;
                float v = tile.Bounds.yMin + (y + .5f) * tile.Bounds.height / rect.height;
                for (int x = -padding; x < rect.width + padding; x++)
                {
                    float u = tile.Bounds.xMin + (x + .5f) * tile.Bounds.width / rect.width;
                    if (page == Page.Color && raw)
                    {
                        Color32 pixel = Point(tile.Main, main, u, v);
                        pixel.a = (byte)Mathf.RoundToInt(255 * AlphaAt(tile, pixel.a / 255f, 1));
                        output[row + x] = pixel;
                        continue;
                    }

                    Color baseColor = Sample(tile.Main, main, u, v, linear);
                    if (tile.Tone != NeutralTone) baseColor = ApplyTone(baseColor, tile.Tone);
                    baseColor *= tile.Tint;
                    float alpha = AlphaAt(tile, baseColor.a, Sample(tile.AlphaMask, mask, u, v, linear).r);
                    if (page == Page.OutlineMask)
                    {
                        float value = width == null || tile.WidthChannel >= 4 ? 1f :
                            Sample(tile.WidthMask, width, u, v, linear)[Mathf.Clamp(tile.WidthChannel, 0, 3)];
                        output[row + x] = new Color(value * tile.OutlineWidth / maxWidth, 1, 1, alpha);
                    }
                    else if (page == Page.OutlineColor)
                    {
                        Color color = Sample(tile.Outline, line, u, v, linear);
                        if (tile.OutlineTone != NeutralTone) color = ApplyTone(color, tile.OutlineTone);
                        color *= Color.Lerp(Color.white, baseColor, tile.OutlineTintMix) * tile.OutlineTint;
                        color.a = alpha * tile.OutlineTint.a;
                        output[row + x] = linear ? color.gamma : color;
                    }
                    else
                    {
                        baseColor.a = alpha;
                        output[row + x] = linear ? baseColor.gamma : baseColor;
                    }
                }
            }
        }

        private static float AlphaAt(Tile tile, float alpha, float mask)
        {
            if (tile.AlphaMode == Alpha.Opaque) return 1f;
            if (tile.IgnoreAlpha) alpha = 1f;
            float value = Mathf.Clamp01(mask * tile.MaskScale + tile.MaskOffset);
            switch (tile.MaskMode)
            {
                case 1: alpha = value; break;
                case 2: alpha *= value; break;
                case 3: alpha = Mathf.Clamp01(alpha + value); break;
                case 4: alpha = Mathf.Clamp01(alpha - value); break;
            }
            return alpha < tile.Cutoff ? 0f : tile.AlphaMode == Alpha.Cutout ? 1f : alpha;
        }

        private static Color32[] Pixels(Map map, Dictionary<Texture2D, Color32[]> readable)
        {
            if (map == null) return null;
            if (!readable.TryGetValue(map.Image, out Color32[] pixels))
            {
                pixels = AvatarAtlasMaterials.ReadTexture(map.Image, map.Srgb);
                readable.Add(map.Image, pixels);
            }
            return pixels;
        }

        private static Vector2Int TileSize(Tile tile, int maxSize)
        {
            var size = Vector2Int.one;
            foreach (Map map in new[] { tile.Main, tile.Outline, tile.WidthMask, tile.AlphaMask })
            {
                if (map == null) continue;
                size.x = Mathf.Max(size.x, PixelSpan(tile.Bounds.width, map.Scale.x, map.Width, maxSize));
                size.y = Mathf.Max(size.y, PixelSpan(tile.Bounds.height, map.Scale.y, map.Height, maxSize));
            }
            return size;
        }

        private static int PixelSpan(float uvSpan, float scale, int sourceSize, int limit) =>
            (int)Math.Min(limit * 128, Math.Max(1, Math.Ceiling((double)uvSpan * Math.Abs(scale) * sourceSize)));

        private static Map MapFrom(Material material, string property, HashSet<string> notes)
        {
            if (property == null || !material.HasProperty(property)) return null;
            Texture assigned = material.GetTexture(property);
            if (!assigned) return null;
            if (!(assigned is Texture2D texture))
            {
                notes.Add(material.name + " uses a non-2D texture in " + property + ".");
                return null;
            }
            string path = AssetDatabase.GetAssetPath(texture);
            var importer = string.IsNullOrEmpty(path) ? null : AssetImporter.GetAtPath(path) as TextureImporter;
            return new Map
            {
                Image = texture, Width = texture.width, Height = texture.height, WrapU = texture.wrapModeU,
                WrapV = texture.wrapModeV, Filter = texture.filterMode,
                Scale = material.GetTextureScale(property), Offset = material.GetTextureOffset(property),
                Srgb = importer ? importer.sRGBTexture : GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat)
            };
        }

        private static Color32 Point(Map map, Color32[] pixels, float u, float v)
        {
            int x = Mathf.FloorToInt(Wrap(u * map.Scale.x + map.Offset.x, map.WrapU) * map.Width);
            int y = Mathf.FloorToInt(Wrap(v * map.Scale.y + map.Offset.y, map.WrapV) * map.Height);
            return pixels[WrapPixel(y, map.Height, map.WrapV) * map.Width + WrapPixel(x, map.Width, map.WrapU)];
        }

        private static Color Sample(Map map, Color32[] pixels, float u, float v, bool linear)
        {
            if (map == null) return Color.white;
            bool decode = linear && map.Srgb;
            if (map.Filter == FilterMode.Point) return Decode(Point(map, pixels, u, v), decode);
            float sx = Wrap(u * map.Scale.x + map.Offset.x, map.WrapU) * map.Width - .5f;
            float sy = Wrap(v * map.Scale.y + map.Offset.y, map.WrapV) * map.Height - .5f;
            int x = Mathf.FloorToInt(sx), y = Mathf.FloorToInt(sy);
            int left = WrapPixel(x, map.Width, map.WrapU), right = WrapPixel(x + 1, map.Width, map.WrapU);
            int bottom = WrapPixel(y, map.Height, map.WrapV) * map.Width, top = WrapPixel(y + 1, map.Height, map.WrapV) * map.Width;
            return Color.LerpUnclamped(
                Color.LerpUnclamped(Decode(pixels[bottom + left], decode), Decode(pixels[bottom + right], decode), sx - x),
                Color.LerpUnclamped(Decode(pixels[top + left], decode), Decode(pixels[top + right], decode), sx - x), sy - y);
        }

        private static Color Decode(Color32 pixel, bool linear) => linear ? ((Color)pixel).linear : (Color)pixel;

        private static int WrapPixel(int value, int size, TextureWrapMode mode) => AvatarAtlasMaterials.WrapPixel(value, size, mode);

        private static float Wrap(float uv, TextureWrapMode mode)
        {
            if (!Finite(uv)) return 0;
            switch (mode)
            {
                case TextureWrapMode.Repeat: return uv - Mathf.Floor(uv);
                case TextureWrapMode.Mirror: return 1f - Mathf.Abs(uv - 2f * Mathf.Floor(uv * .5f) - 1f);
                case TextureWrapMode.MirrorOnce: return Mathf.Clamp01(Mathf.Abs(uv));
                default: return Mathf.Clamp01(uv);
            }
        }

        private static Color ApplyTone(Color color, Vector4 tone)
        {
            Color rgb = new Color(Mathf.Pow(Mathf.Abs(color.r), tone.w), Mathf.Pow(Mathf.Abs(color.g), tone.w),
                Mathf.Pow(Mathf.Abs(color.b), tone.w), color.a);
            Color.RGBToHSV(rgb, out float hue, out float saturation, out float value);
            rgb = Color.HSVToRGB(Mathf.Repeat(hue + tone.x, 1), Mathf.Clamp01(saturation * tone.y), Mathf.Clamp01(value * tone.z));
            rgb.a = color.a;
            return rgb;
        }

        private static string MainProperty(Material material) =>
            new[] { "_MainTex", "_BaseMap", "_BaseColorMap", "_ColorMap", "_AlbedoMap" }
                .FirstOrDefault(property => material.HasProperty(property) && material.GetTexture(property)) ??
            new[] { "_MainTex", "_BaseMap", "_BaseColorMap" }.FirstOrDefault(material.HasProperty);

        private static string MainTintProperty(Material material) =>
            new[] { "_Color", "_BaseColor", "_TintColor", "_MainColor" }.FirstOrDefault(material.HasProperty);

        private static bool IsPoi(Material material) => Named(material, "Poiyomi");
        private static bool IsLil(Material material) => Named(material, "lilToon");
        private static bool IsStandard(Material material) => material.shader.name == "Standard" || material.shader.name == "Standard (Specular setup)";
        private static bool Named(Material material, string name) => material.shader.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;

        private static float Number(Material material, string property, float fallback)
        {
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0) return fallback;
            return material.shader.GetPropertyType(index) == ShaderPropertyType.Int ? material.GetInteger(property) : material.GetFloat(property);
        }

        private static Vector4 Vector(Material material, string property, Vector4 fallback) =>
            material.HasProperty(property) ? material.GetVector(property) : fallback;

        private static Color ReadColor(Material material, string property, bool linear)
        {
            int index = property == null ? -1 : material.shader.FindPropertyIndex(property);
            if (index < 0 || material.shader.GetPropertyType(index) != ShaderPropertyType.Color) return Color.white;
            Color color = material.GetColor(property);
            return linear && (material.shader.GetPropertyFlags(index) & ShaderPropertyFlags.HDR) == 0 ? color.linear : color;
        }

        private static void SetNumber(Material material, string property, float value)
        {
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0) return;
            if (material.shader.GetPropertyType(index) == ShaderPropertyType.Int) material.SetInteger(property, Mathf.RoundToInt(value));
            else material.SetFloat(property, value);
        }

        private static void SetMap(Material material, string property, Texture2D texture)
        {
            if (property == null || !material.HasProperty(property)) return;
            material.SetTexture(property, texture);
            material.SetTextureScale(property, Vector2.one);
            material.SetTextureOffset(property, Vector2.zero);
        }

        private static void SetVector(Material material, string property, Vector4 value)
        {
            if (material.HasProperty(property)) material.SetVector(property, value);
        }

        private static void SetColor(Material material, string property, Color value)
        {
            if (property != null && material.HasProperty(property)) material.SetColor(property, value);
        }

        private static void SetKeyword(Material material, string keyword, bool enabled)
        {
            if (enabled) material.EnableKeyword(keyword);
            else material.DisableKeyword(keyword);
        }

        private static bool Valid(Rect rect) => Finite(rect.xMin) && Finite(rect.yMin) && Finite(rect.xMax) &&
            Finite(rect.yMax) && rect.width > 0 && rect.height > 0;

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool Fail(string message, out string reason)
        {
            reason = message;
            return false;
        }
    }
}
