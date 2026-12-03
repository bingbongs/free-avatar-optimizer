using System;
using System.Linq;
using UnityEngine;

namespace AvatarAtlas
{
    internal static class AvatarAtlasSourceMaterial
    {
        internal static bool TryConfigureOutfits(Material material, int uvChannel)
        {
            string shaderName = material.shader.name;
            if (uvChannel < 1 || uvChannel > 3 || !material.HasProperty("_UDIMDiscardUV") ||
                !Enumerable.Range(1, AvatarAtlasMesh.MaxOutfitIds).All(id => material.HasProperty(AvatarAtlasMesh.OutfitDiscardProperty(id))))
                return false;

            if (shaderName.IndexOf("Poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !shaderName.StartsWith("Hidden/Locked/", StringComparison.Ordinal) &&
                material.HasProperty("_EnableUDIMDiscardOptions") && material.GetFloat("_EnableUDIMDiscardOptions") == 0)
            {
                material.SetFloat("_EnableUDIMDiscardOptions", 1);
                material.EnableKeyword("POI_UDIMDISCARD");
                for (int id = 1; id <= AvatarAtlasMesh.MaxOutfitIds; id++)
                    material.SetOverrideTag(AvatarAtlasMesh.OutfitDiscardProperty(id) + "Animated", "1");
            }
            else if (shaderName.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0 &&
                shaderName.IndexOf("Lite", StringComparison.OrdinalIgnoreCase) < 0 &&
                material.HasProperty("_UDIMDiscardCompile") && material.GetFloat("_UDIMDiscardCompile") == 0)
            {
                material.SetFloat("_UDIMDiscardCompile", 1);
            }
            else
            {
                return false;
            }

            material.SetFloat("_UDIMDiscardUV", uvChannel);
            material.SetFloat("_UDIMDiscardMode", 0);
            for (int id = 1; id <= AvatarAtlasMesh.MaxOutfitIds; id++)
                material.SetFloat(AvatarAtlasMesh.OutfitDiscardProperty(id), 0);
            return true;
        }
    }
}
