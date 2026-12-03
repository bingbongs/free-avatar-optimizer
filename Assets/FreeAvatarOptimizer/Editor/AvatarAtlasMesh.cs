using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AvatarAtlas
{
    internal static class AvatarAtlasMesh
    {
        internal const int MaxOutfitIds = 16;

        internal readonly struct Slot
        {
            public readonly int OutputSubmesh;
            public readonly Vector2 UvScale;
            public readonly Vector2 UvOffset;

            public Slot(int outputSubmesh, Vector2 uvScale, Vector2 uvOffset)
            {
                OutputSubmesh = outputSubmesh;
                UvScale = uvScale;
                UvOffset = uvOffset;
            }

            public bool RemapsUv => !UvScale.Equals(Vector2.one) || !UvOffset.Equals(Vector2.zero);
        }

        internal sealed class Input
        {
            public readonly Mesh Mesh;
            public readonly Transform Transform;
            public readonly SkinnedMeshRenderer Skinned;
            public readonly Slot[] Slots;
            public readonly int OutfitId;
            public readonly IReadOnlyDictionary<string, string> BlendShapeRenames;

            public Input(Mesh mesh, Transform transform, SkinnedMeshRenderer skinned, Slot[] slots, int outfitId = 0,
                IReadOnlyDictionary<string, string> blendShapeRenames = null)
            {
                Mesh = mesh;
                Transform = transform;
                Skinned = skinned;
                Slots = slots;
                OutfitId = outfitId;
                BlendShapeRenames = blendShapeRenames;
            }

            internal string GetOutputBlendShapeName(string sourceName)
            {
                if (BlendShapeRenames == null || !BlendShapeRenames.TryGetValue(sourceName, out string destinationName))
                    return sourceName;
                if (string.IsNullOrWhiteSpace(destinationName))
                    throw new InvalidOperationException($"{Mesh.name} needs an output name for blend shape '{sourceName}'.");
                return destinationName;
            }
        }

        internal sealed class Result
        {
            public Mesh Mesh;
            public Transform[] Bones;
            public float[] BlendShapeWeights;
            public int CoincidentTrianglesRemoved;
            public Bounds LocalBounds;
        }

        private sealed class Source
        {
            public Input Input;
            public Matrix4x4 ToDestination;
            public Matrix4x4 ToDestinationNormal;
            public bool ReversesWinding;
            public int FirstVertex;
            public Vector3[] Vertices;
            public Vector3[] Normals;
            public Vector4[] Tangents;
            public Color[] Colors;
            public Vector4[][] Uvs = new Vector4[8][];
            public int[] UvDimensions = new int[8];
            public int[] WeightStarts;
            public byte[] WeightCounts;
            public BoneWeight1[] Weights;
            public int RigidBone = -1;
            public List<int> OriginalVertices = new List<int>();
            public List<(Vector2 Scale, Vector2 Offset)> UvTransforms = new List<(Vector2, Vector2)>();
        }

        internal static int FindOutfitUvChannel(IEnumerable<Mesh> meshes)
        {
            Mesh[] sources = meshes.ToArray();
            for (var channel = 3; channel >= 1; channel--)
            {
                var attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + channel);
                if (sources.All(mesh => !mesh.HasVertexAttribute(attribute)))
                    return channel;
            }
            return -1;
        }

        internal static string OutfitDiscardProperty(int outfitId)
        {
            if (outfitId < 1 || outfitId > MaxOutfitIds)
                throw new ArgumentOutOfRangeException(nameof(outfitId));
            var tile = outfitId - 1;
            return $"_UDIMDiscardRow{tile / 4}_{tile % 4}";
        }

        public static bool CanRead(Mesh mesh, out string reason)
        {
            if (!mesh || mesh.vertexCount == 0 || mesh.subMeshCount == 0)
            {
                reason = "No mesh geometry.";
                return false;
            }

            try
            {
                using (var snapshots = MeshUtility.AcquireReadOnlyMeshData(mesh))
                {
                    var data = snapshots[0];
                    if (!data.HasVertexAttribute(VertexAttribute.Position))
                    {
                        reason = "Missing vertex positions.";
                        return false;
                    }

                    for (var i = 0; i < data.subMeshCount; i++)
                    {
                        if (data.GetSubMesh(i).topology != MeshTopology.Triangles)
                        {
                            reason = "Uses a non-triangle submesh.";
                            return false;
                        }
                    }
                }
            }
            catch (Exception error)
            {
                reason = $"Unity could not read the mesh. {error.Message}";
                return false;
            }

            reason = null;
            return true;
        }

        internal static bool[] FindUnitUvSlots(Mesh mesh)
        {
            const float tolerance = 0.00001f;
            using (var snapshots = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = snapshots[0];
                var valid = new bool[data.subMeshCount];
                if (!data.HasVertexAttribute(VertexAttribute.TexCoord0))
                    return valid;

                var uvs = ReadArray<Vector2>(data.vertexCount, values => data.GetUVs(0, values));
                for (var slot = 0; slot < valid.Length; slot++)
                {
                    var indexCount = data.GetSubMesh(slot).indexCount;
                    if (indexCount == 0)
                        continue;

                    using (var indices = new NativeArray<int>(indexCount, Allocator.Temp))
                    {
                        data.GetIndices(indices, slot, true);
                        valid[slot] = true;
                        foreach (var index in indices)
                        {
                            var uv = uvs[index];
                            if (uv.x >= -tolerance && uv.y >= -tolerance && uv.x <= 1f + tolerance && uv.y <= 1f + tolerance)
                                continue;
                            valid[slot] = false;
                            break;
                        }
                    }
                }

                return valid;
            }
        }

        internal static Rect?[] FindUvBounds(Mesh mesh)
        {
            using (var snapshots = MeshUtility.AcquireReadOnlyMeshData(mesh))
            {
                var data = snapshots[0];
                var bounds = new Rect?[data.subMeshCount];
                bool hasUvs = data.HasVertexAttribute(VertexAttribute.TexCoord0);
                var uvs = hasUvs ? ReadArray<Vector2>(data.vertexCount, values => data.GetUVs(0, values)) : null;
                for (var slot = 0; slot < bounds.Length; slot++)
                {
                    var indexCount = data.GetSubMesh(slot).indexCount;
                    if (indexCount == 0 || uvs == null)
                    {
                        bounds[slot] = new Rect(0f, 0f, 1f, 1f);
                        continue;
                    }

                    using (var indices = new NativeArray<int>(indexCount, Allocator.Temp))
                    {
                        data.GetIndices(indices, slot, true);
                        var min = Vector2.zero;
                        var max = Vector2.one;
                        bool finite = true;
                        foreach (var index in indices)
                        {
                            var uv = uvs[index];
                            if (float.IsNaN(uv.x) || float.IsNaN(uv.y) || float.IsInfinity(uv.x) || float.IsInfinity(uv.y))
                            {
                                finite = false;
                                break;
                            }
                            min = Vector2.Min(min, uv);
                            max = Vector2.Max(max, uv);
                        }
                        if (finite && !float.IsInfinity(max.x - min.x) && !float.IsInfinity(max.y - min.y))
                            bounds[slot] = Rect.MinMaxRect(min.x, min.y, max.x, max.y);
                    }
                }
                return bounds;
            }
        }

        public static Result Build(IReadOnlyList<Input> inputs, Transform destination, int outputSubmeshCount, string name,
            Transform destinationRootBone = null, bool removeCoincidentTriangles = false, int outfitUvChannel = -1)
        {
            if (inputs.Count == 0 || outputSubmeshCount < 1)
                throw new ArgumentException("A mesh build needs at least one input and one output submesh.");

            var skinned = inputs.Any(input => input.Skinned != null);
            if (inputs.Any(input => input.OutfitId < 0 || input.OutfitId > MaxOutfitIds))
                throw new ArgumentOutOfRangeException(nameof(inputs), $"Outfit IDs must be between 0 and {MaxOutfitIds}.");
            bool hasOutfits = inputs.Any(input => input.OutfitId != 0);
            if (outfitUvChannel != -1)
            {
                if (outfitUvChannel < 1 || outfitUvChannel > 3)
                    throw new ArgumentOutOfRangeException(nameof(outfitUvChannel), "Outfit tiles need UV1, UV2, or UV3.");
                var attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + outfitUvChannel);
                if (inputs.Any(input => input.Mesh.HasVertexAttribute(attribute)))
                    throw new InvalidOperationException($"An input mesh already uses UV{outfitUvChannel} for its own vertex data.");
            }
            else if (hasOutfits)
            {
                throw new InvalidOperationException("Outfit tiles need a free UV channel before combining.");
            }
            if (hasOutfits && removeCoincidentTriangles)
                throw new InvalidOperationException("Outfit tiles must retain triangles even when outfit layers overlap.");

            var outputIndices = Enumerable.Range(0, outputSubmeshCount).Select(_ => new List<int>()).ToArray();
            var bones = new List<Transform>();
            var bindPoses = new List<Matrix4x4>();
            var sharedBones = new Dictionary<(Transform Bone, Matrix4x4 BindPose), int>();
            var sources = new List<Source>(inputs.Count);
            var vertexCount = 0;
            foreach (var input in inputs)
            {
                if (input.Slots.Length != input.Mesh.subMeshCount)
                    throw new ArgumentException($"{input.Mesh.name} needs a mapping for every submesh.");

                var source = ReadSource(input, destination, vertexCount, outputIndices);
                if (skinned)
                    ReadSkin(source, bones, bindPoses, sharedBones, inputs.Count == 1);
                sources.Add(source);
                vertexCount += source.OriginalVertices.Count;
            }

            var mesh = new Mesh { name = name, indexFormat = vertexCount > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            try
            {
                WriteVertices(mesh, sources, vertexCount);
                if (outfitUvChannel >= 1)
                    WriteOutfitUvs(mesh, sources, vertexCount, outfitUvChannel);
                int removed = removeCoincidentTriangles ? RemoveCoincidentTriangles(mesh.vertices, outputIndices[0]) : 0;
                mesh.subMeshCount = outputSubmeshCount;
                for (var i = 0; i < outputSubmeshCount; i++)
                    mesh.SetTriangles(outputIndices[i], i, false);
                mesh.RecalculateBounds();
                var meshBounds = TransformBounds(sources[0].Input.Mesh.bounds, sources[0].ToDestination);
                for (var i = 1; i < sources.Count; i++)
                    meshBounds.Encapsulate(TransformBounds(sources[i].Input.Mesh.bounds, sources[i].ToDestination));
                mesh.bounds = meshBounds;

                if (skinned)
                    WriteSkin(mesh, sources, vertexCount, bindPoses);
                var shapeWeights = WriteBlendShapes(mesh, sources, vertexCount, skinned);

                return new Result
                {
                    Mesh = mesh,
                    Bones = bones.ToArray(),
                    BlendShapeWeights = shapeWeights,
                    CoincidentTrianglesRemoved = removed,
                    LocalBounds = skinned ? SkinBounds(inputs, destination, destinationRootBone) : mesh.bounds
                };
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(mesh);
                throw;
            }
        }

        private static int RemoveCoincidentTriangles(Vector3[] vertices, List<int> indices)
        {
            // Match positions to 10 micrometers in mesh space and preserve opposite-facing triangles.
            var positions = new Dictionary<Vector3Int, int>();
            var vertexKeys = new int[vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                var key = Vector3Int.RoundToInt(vertices[i] * 100000f);
                if (!positions.TryGetValue(key, out int id))
                {
                    id = positions.Count;
                    positions.Add(key, id);
                }
                vertexKeys[i] = id;
            }

            // Keep the last layer in merge order when faces share a position and winding.
            var faces = new HashSet<(int, int, int)>();
            int write = indices.Count;
            for (int i = indices.Count - 3; i >= 0; i -= 3)
            {
                int a = vertexKeys[indices[i]];
                int b = vertexKeys[indices[i + 1]];
                int c = vertexKeys[indices[i + 2]];
                var face = a <= b && a <= c ? (a, b, c) : b <= c ? (b, c, a) : (c, a, b);
                if (a != b && b != c && a != c && !faces.Add(face))
                    continue;
                write -= 3;
                indices[write] = indices[i];
                indices[write + 1] = indices[i + 1];
                indices[write + 2] = indices[i + 2];
            }
            indices.RemoveRange(0, write);
            return write / 3;
        }

        private static Source ReadSource(Input input, Transform destination, int firstVertex, List<int>[] outputIndices)
        {
            var sourceMatrix = input.Transform.localToWorldMatrix;
            var toDestination = input.Transform == destination || sourceMatrix.Equals(destination.localToWorldMatrix)
                ? Matrix4x4.identity
                : destination.worldToLocalMatrix * sourceMatrix;
            if (toDestination.determinant == 0f)
                throw new InvalidOperationException($"{input.Transform.name} has a zero-scale transform.");

            var source = new Source
            {
                Input = input,
                ToDestination = toDestination,
                ToDestinationNormal = toDestination.inverse.transpose,
                ReversesWinding = toDestination.determinant < 0f,
                FirstVertex = firstVertex
            };

            using (var snapshots = MeshUtility.AcquireReadOnlyMeshData(input.Mesh))
            {
                var data = snapshots[0];
                var count = data.vertexCount;
                source.Vertices = ReadArray<Vector3>(count, data.GetVertices);
                if (data.HasVertexAttribute(VertexAttribute.Normal))
                    source.Normals = ReadArray<Vector3>(count, data.GetNormals);
                if (data.HasVertexAttribute(VertexAttribute.Tangent))
                    source.Tangents = ReadArray<Vector4>(count, data.GetTangents);
                if (data.HasVertexAttribute(VertexAttribute.Color))
                    source.Colors = ReadArray<Color>(count, data.GetColors);
                for (var channel = 0; channel < source.Uvs.Length; channel++)
                {
                    var attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + channel);
                    if (!data.HasVertexAttribute(attribute))
                        continue;
                    source.UvDimensions[channel] = data.GetVertexAttributeDimension(attribute);
                    source.Uvs[channel] = ReadArray<Vector4>(count, values => data.GetUVs(channel, values));
                }

                var mappedVertices = new Dictionary<(int Vertex, Vector2 Scale, Vector2 Offset), int>();
                var mappedOriginals = new bool[count];
                for (var vertex = 0; vertex < count; vertex++)
                {
                    source.OriginalVertices.Add(vertex);
                    source.UvTransforms.Add((Vector2.one, Vector2.zero));
                }

                for (var submesh = 0; submesh < data.subMeshCount; submesh++)
                {
                    var slot = input.Slots[submesh];
                    var descriptor = data.GetSubMesh(submesh);
                    if (descriptor.topology != MeshTopology.Triangles)
                        throw new InvalidOperationException($"{input.Mesh.name} has a non-triangle submesh.");
                    if (slot.OutputSubmesh < 0 || slot.OutputSubmesh >= outputIndices.Length)
                        throw new ArgumentOutOfRangeException(nameof(input), "Output submesh is out of range.");
                    if (slot.RemapsUv)
                        source.UvDimensions[0] = Math.Max(2, source.UvDimensions[0]);

                    using (var indices = new NativeArray<int>(descriptor.indexCount, Allocator.Temp))
                    {
                        data.GetIndices(indices, submesh, true);
                        var destinationIndices = outputIndices[slot.OutputSubmesh];
                        for (var i = 0; i < indices.Length; i += 3)
                        {
                            destinationIndices.Add(MapVertex(indices[i], slot));
                            destinationIndices.Add(MapVertex(indices[i + (source.ReversesWinding ? 2 : 1)], slot));
                            destinationIndices.Add(MapVertex(indices[i + (source.ReversesWinding ? 1 : 2)], slot));
                        }
                    }
                }

                int MapVertex(int vertex, Slot slot)
                {
                    var key = (vertex, slot.UvScale, slot.UvOffset);
                    if (mappedVertices.TryGetValue(key, out var existing))
                        return firstVertex + existing;

                    int index;
                    if (!mappedOriginals[vertex])
                    {
                        index = vertex;
                        mappedOriginals[vertex] = true;
                        source.UvTransforms[index] = (slot.UvScale, slot.UvOffset);
                    }
                    else
                    {
                        index = source.OriginalVertices.Count;
                        source.OriginalVertices.Add(vertex);
                        source.UvTransforms.Add((slot.UvScale, slot.UvOffset));
                    }

                    mappedVertices.Add(key, index);
                    return firstVertex + index;
                }
            }

            return source;
        }

        private static T[] ReadArray<T>(int count, Action<NativeArray<T>> read) where T : struct
        {
            using (var data = new NativeArray<T>(count, Allocator.Temp))
            {
                read(data);
                return data.ToArray();
            }
        }

        private static void WriteVertices(Mesh mesh, List<Source> sources, int count)
        {
            var positions = new Vector3[count];
            var normals = sources.Any(source => source.Normals != null) ? new Vector3[count] : null;
            var tangents = sources.Any(source => source.Tangents != null) ? new Vector4[count] : null;
            var colors = sources.Any(source => source.Colors != null) ? new Color[count] : null;
            foreach (var source in sources)
            {
                for (var i = 0; i < source.OriginalVertices.Count; i++)
                {
                    var original = source.OriginalVertices[i];
                    var output = source.FirstVertex + i;
                    positions[output] = source.ToDestination.MultiplyPoint3x4(source.Vertices[original]);
                    if (source.Normals != null)
                        normals[output] = source.ToDestinationNormal.MultiplyVector(source.Normals[original]);
                    if (tangents != null)
                    {
                        var tangent = source.Tangents?[original] ?? new Vector4(0, 0, 0, 1);
                        var direction = source.ToDestination.MultiplyVector(tangent);
                        tangents[output] = new Vector4(direction.x, direction.y, direction.z,
                            source.ReversesWinding ? -tangent.w : tangent.w);
                    }

                    if (colors != null)
                        colors[output] = source.Colors?[original] ?? Color.white;
                }
            }

            mesh.SetVertices(positions);
            if (normals != null)
                mesh.SetNormals(normals);
            if (tangents != null)
                mesh.SetTangents(tangents);
            if (colors != null)
                mesh.SetColors(colors);

            for (var channel = 0; channel < 8; channel++)
            {
                var dimension = sources.Max(source => source.UvDimensions[channel]);
                if (dimension == 0)
                    continue;

                var values = new Vector4[count];
                foreach (var source in sources)
                {
                    for (var i = 0; i < source.OriginalVertices.Count; i++)
                    {
                        var value = source.Uvs[channel]?[source.OriginalVertices[i]] ?? Vector4.zero;
                        if (channel == 0)
                        {
                            var (scale, offset) = source.UvTransforms[i];
                            if (!scale.Equals(Vector2.one) || !offset.Equals(Vector2.zero))
                            {
                                value.x = value.x * scale.x + offset.x;
                                value.y = value.y * scale.y + offset.y;
                            }
                        }

                        values[source.FirstVertex + i] = value;
                    }
                }

                switch (dimension)
                {
                    case 1:
                        using (var scalars = new NativeArray<float>(Array.ConvertAll(values, value => value.x), Allocator.Temp))
                            mesh.SetUVs(channel, scalars);
                        break;
                    case 2:
                        mesh.SetUVs(channel, Array.ConvertAll(values, value => (Vector2)value));
                        break;
                    case 3:
                        mesh.SetUVs(channel, Array.ConvertAll(values, value => (Vector3)value));
                        break;
                    case 4:
                        mesh.SetUVs(channel, values);
                        break;
                }
            }
        }

        private static void WriteOutfitUvs(Mesh mesh, List<Source> sources, int count, int channel)
        {
            var uvs = new Vector2[count];
            foreach (var source in sources)
            {
                var tile = source.Input.OutfitId - 1;
                // Both native grid implementations ignore coordinates outside 0–3.
                var center = tile < 0 ? new Vector2(-0.5f, -0.5f) : new Vector2(tile % 4 + 0.5f, tile / 4 + 0.5f);
                for (var i = 0; i < source.OriginalVertices.Count; i++)
                    uvs[source.FirstVertex + i] = center;
            }
            mesh.SetUVs(channel, uvs);
        }

        private static void ReadSkin(Source source, List<Transform> bones, List<Matrix4x4> bindPoses,
            Dictionary<(Transform Bone, Matrix4x4 BindPose), int> sharedBones, bool preserveBoneOrder)
        {
            var input = source.Input;
            var toSource = source.ToDestination.inverse;
            var weightsPerVertex = input.Skinned ? input.Mesh.GetBonesPerVertex() : default;
            if (!input.Skinned || (!preserveBoneOrder && weightsPerVertex.Length == 0))
            {
                // The source transform continues to drive a rigid piece after its renderer is combined.
                source.RigidBone = AddBone(input.Transform, toSource, false, bones, bindPoses, sharedBones);
                return;
            }

            var rendererBones = input.Skinned.bones;
            var sourceBindPoses = input.Mesh.bindposes;
            var boneIndices = new int[sourceBindPoses.Length];
            for (var i = 0; i < sourceBindPoses.Length; i++)
            {
                var bone = i < rendererBones.Length ? rendererBones[i] : null;
                var bindPose = sourceBindPoses[i] * toSource;
                boneIndices[i] = AddBone(bone, bindPose, preserveBoneOrder, bones, bindPoses, sharedBones);
            }

            if (preserveBoneOrder && rendererBones.Length > sourceBindPoses.Length)
                bones.AddRange(rendererBones.Skip(sourceBindPoses.Length));

            source.WeightCounts = weightsPerVertex.ToArray();
            source.Weights = input.Mesh.GetAllBoneWeights().ToArray();
            source.WeightStarts = new int[source.WeightCounts.Length];
            var start = 0;
            for (var i = 0; i < source.WeightCounts.Length; i++)
            {
                source.WeightStarts[i] = start;
                start += source.WeightCounts[i];
            }

            for (var i = 0; i < source.Weights.Length; i++)
            {
                var weight = source.Weights[i];
                if (weight.boneIndex < 0 || weight.boneIndex >= boneIndices.Length)
                    throw new InvalidOperationException($"{input.Mesh.name} has a skin weight without a corresponding bind pose.");
                weight.boneIndex = boneIndices[weight.boneIndex];
                source.Weights[i] = weight;
            }
        }

        private static int AddBone(Transform bone, Matrix4x4 bindPose, bool preserveBoneOrder, List<Transform> bones,
            List<Matrix4x4> bindPoses, Dictionary<(Transform Bone, Matrix4x4 BindPose), int> sharedBones)
        {
            var key = (bone, bindPose);
            if (!preserveBoneOrder && sharedBones.TryGetValue(key, out var existing))
                return existing;

            var index = bones.Count;
            sharedBones[key] = index;
            bones.Add(bone);
            bindPoses.Add(bindPose);
            return index;
        }

        private static void WriteSkin(Mesh mesh, List<Source> sources, int count, List<Matrix4x4> bindPoses)
        {
            mesh.bindposes = bindPoses.ToArray();
            var counts = new byte[count];
            var weights = new List<BoneWeight1>();
            foreach (var source in sources)
            {
                if (source.RigidBone >= 0)
                {
                    var rigidWeight = new BoneWeight1 { boneIndex = source.RigidBone, weight = 1f };
                    for (var i = 0; i < source.OriginalVertices.Count; i++)
                    {
                        counts[source.FirstVertex + i] = 1;
                        weights.Add(rigidWeight);
                    }
                    continue;
                }

                if (source.WeightCounts.Length == 0)
                    continue;
                for (var i = 0; i < source.OriginalVertices.Count; i++)
                {
                    var original = source.OriginalVertices[i];
                    var weightCount = source.WeightCounts[original];
                    var start = source.WeightStarts[original];
                    counts[source.FirstVertex + i] = weightCount;
                    for (var weight = 0; weight < weightCount; weight++)
                        weights.Add(source.Weights[start + weight]);
                }
            }

            if (weights.Count == 0)
                return;
            using (var nativeCounts = new NativeArray<byte>(counts, Allocator.Temp))
            using (var nativeWeights = new NativeArray<BoneWeight1>(weights.ToArray(), Allocator.Temp))
                mesh.SetBoneWeights(nativeCounts, nativeWeights);
        }

        private static float[] WriteBlendShapes(Mesh mesh, List<Source> sources, int count, bool skinned)
        {
            if (sources.All(source => source.Input.Mesh.blendShapeCount == 0 || (skinned && !source.Input.Skinned)))
                return Array.Empty<float>();

            var weights = new List<float>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var positions = new Vector3[count];
            var normals = new Vector3[count];
            var tangents = new Vector3[count];
            foreach (var source in sources)
            {
                var originalMesh = source.Input.Mesh;
                if (originalMesh.blendShapeCount == 0 || (skinned && !source.Input.Skinned))
                    continue;

                var deltaPositions = new Vector3[originalMesh.vertexCount];
                var deltaNormals = new Vector3[originalMesh.vertexCount];
                var deltaTangents = new Vector3[originalMesh.vertexCount];
                for (var shape = 0; shape < originalMesh.blendShapeCount; shape++)
                {
                    var name = source.Input.GetOutputBlendShapeName(originalMesh.GetBlendShapeName(shape));
                    if (!names.Add(name))
                        throw new InvalidOperationException($"Multiple meshes use the blend shape '{name}'. Keep those renderers separate to retain independent weights.");

                    weights.Add(source.Input.Skinned ? source.Input.Skinned.GetBlendShapeWeight(shape) : 0f);
                    for (var frame = 0; frame < originalMesh.GetBlendShapeFrameCount(shape); frame++)
                    {
                        originalMesh.GetBlendShapeFrameVertices(shape, frame, deltaPositions, deltaNormals, deltaTangents);
                        for (var i = 0; i < source.OriginalVertices.Count; i++)
                        {
                            var original = source.OriginalVertices[i];
                            var output = source.FirstVertex + i;
                            positions[output] = source.ToDestination.MultiplyVector(deltaPositions[original]);
                            normals[output] = source.ToDestinationNormal.MultiplyVector(deltaNormals[original]);
                            tangents[output] = source.ToDestination.MultiplyVector(deltaTangents[original]);
                        }

                        mesh.AddBlendShapeFrame(name, originalMesh.GetBlendShapeFrameWeight(shape, frame), positions, normals, tangents);
                    }
                }

                Array.Clear(positions, source.FirstVertex, source.OriginalVertices.Count);
                Array.Clear(normals, source.FirstVertex, source.OriginalVertices.Count);
                Array.Clear(tangents, source.FirstVertex, source.OriginalVertices.Count);
            }

            return weights.ToArray();
        }

        private static Bounds SkinBounds(IReadOnlyList<Input> inputs, Transform destination, Transform destinationRootBone)
        {
            var anchor = inputs.FirstOrDefault(input => input.Transform == destination)?.Skinned;
            var boundsTransform = destinationRootBone ? destinationRootBone : anchor && anchor.rootBone ? anchor.rootBone : destination;
            var result = new Bounds();
            for (var i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i];
                var renderer = input.Skinned;
                var sourceBoundsTransform = renderer && renderer.rootBone ? renderer.rootBone : input.Transform;
                var source = renderer ? renderer.localBounds : input.Mesh.bounds;
                if (sourceBoundsTransform != boundsTransform)
                    source = TransformBounds(source, boundsTransform.worldToLocalMatrix * sourceBoundsTransform.localToWorldMatrix);

                if (i == 0)
                    result = source;
                else
                    result.Encapsulate(source);
            }

            return result;
        }

        private static Bounds TransformBounds(Bounds bounds, Matrix4x4 matrix)
        {
            var extents = bounds.extents;
            var x = matrix.MultiplyVector(new Vector3(extents.x, 0, 0));
            var y = matrix.MultiplyVector(new Vector3(0, extents.y, 0));
            var z = matrix.MultiplyVector(new Vector3(0, 0, extents.z));
            return new Bounds(matrix.MultiplyPoint3x4(bounds.center), 2 * new Vector3(
                Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
                Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
                Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z)));
        }
    }
}
