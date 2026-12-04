using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SF6Viewer.Formats.Mesh;

/// <summary>
/// RE Engine .mesh parser for Street Fighter 6 (file suffix .230110883).
/// Internal versions: 220705151 (launch, used by many mods) and 230403828 (current game, adds blend shapes).
/// Both use the same header layout.
/// Ported from NSACloud/RE-Mesh-Editor (modules/mesh/file_re_mesh.py and re_mesh_parse.py).
/// Reads only what the viewer needs: LOD0 geometry, materials, and the skeleton.
/// Shadow and occlusion meshes, blend shapes, and streaming buffers are skipped.
/// </summary>
public static class MeshFile
{
    public const uint Magic = 0x4853454D;          // "MESH"
    public const uint MplyMagic = 0x594C504D;      // "MPLY" (stage meshes, not supported)
    public static readonly uint[] Sf6InternalVersions = [220705151, 230403828];

    private enum ElementType : ushort { Position = 0, NorTan = 1, Uv = 2, Uv2 = 3, Weight = 4, Color = 5, Sf6Unknown = 6, ExtraWeight = 7 }

    public static (uint version, uint fileSize) ReadHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) throw new InvalidDataException("File is too small to be a mesh");
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (magic == MplyMagic) throw new NotSupportedException("MPLY meshes (mostly stages) are not supported");
        if (magic != Magic) throw new InvalidDataException("Not a RE Engine .mesh file");
        return (BinaryPrimitives.ReadUInt32LittleEndian(data[4..]), BinaryPrimitives.ReadUInt32LittleEndian(data[8..]));
    }

    public static MeshData Read(byte[] data)
    {
        var (version, _) = ReadHeader(data);
        if (!Sf6InternalVersions.Contains(version))
            throw new NotSupportedException($"Mesh internal version {version} is not supported (SF6: {string.Join(", ", Sf6InternalVersions)})");

        var r = new Reader(data);

        // ---- File header (SF6 layout) ----
        r.Pos = 16;
        ushort contentFlags = r.U16();
        r.I16();                          // unknown count
        int nameCount = r.I16();
        r.I16(); r.U32(); r.U32();        // unknown
        long meshGroupOffset = r.I64();
        r.I64();                          // shadow mesh groups
        r.I64();                          // occlusion mesh groups
        r.I64();                          // normal recalc
        r.I64();                          // blend shapes
        long meshBufferOffset = r.I64();
        r.I64();                          // unknown
        r.I64();                          // floats
        long aabbOffset = r.I64();
        long skeletonOffset = r.I64();
        long materialRemapOffset = r.I64();
        long boneRemapOffset = r.I64();
        r.I64();                          // blend shape names
        long streamingInfoOffset = r.I64();
        long nameOffsetsOffset = r.I64();

        if (meshGroupOffset == 0 || meshBufferOffset == 0)
            throw new InvalidDataException("Mesh has no geometry");

        if (streamingInfoOffset != 0)
        {
            r.Pos = streamingInfoOffset;
            if (r.U32() != 0)
                throw new NotSupportedException("This mesh keeps geometry in a separate streaming file, which is not supported yet");
        }

        // ---- Names ----
        var names = new List<string>(nameCount);
        if (nameOffsetsOffset != 0)
        {
            for (int i = 0; i < nameCount; i++)
            {
                r.Pos = nameOffsetsOffset + i * 8L;
                names.Add(r.CString(r.I64()));
            }
        }

        // ---- Main mesh header ----
        r.Pos = meshGroupOffset;
        int lodGroupCount = r.I8();
        int materialCount = r.I8();
        r.I8();                           // uv count
        r.I8();                           // skin weight count
        r.U16();                          // total mesh count
        bool index32 = r.I8() != 0;
        r.U8();                           // shared lod bits
        r.Skip(16);                       // bounding sphere
        var bboxMin = r.Vec3(); r.F32();
        var bboxMax = r.Vec3(); r.F32();
        r.I64();                          // offset of offsets
        if (lodGroupCount <= 0) throw new InvalidDataException("Mesh has no LODs");
        long lod0Offset = r.I64();

        // ---- LOD0 group ----
        r.Pos = lod0Offset;
        int groupCount = r.U8();
        r.U8(); r.U16();                  // vertex format, reserved
        r.F32();                          // LOD distance
        r.I64();                          // offset of offsets
        r.Skip(groupCount * 8);           // mesh group offsets (groups follow in order)
        r.Align(16);

        var parts = new List<(int group, int material, int faceCount, int faceStart, int vertexStart)>();
        for (int g = 0; g < groupCount; g++)
        {
            int groupId = r.U8();
            int subCount = r.U8();
            r.U16(); r.U16(); r.U16();
            r.U32();                      // vertex count
            r.U32();                      // face count
            for (int s = 0; s < subCount; s++)
            {
                int mat = r.U8();
                r.U8();                   // isQuad
                int vbIndex = r.U8();
                r.U8();
                int faceCount = (int)r.U32();
                int faceStart = (int)r.U32();
                int vertexStart = (int)r.U32();
                r.U32(); r.U32();         // streaming offsets
                if (vbIndex != 0) throw new NotSupportedException("Submesh uses a streaming vertex buffer");
                parts.Add((groupId, mat, faceCount, faceStart, vertexStart));
            }
        }

        // ---- Vertex / index buffers ----
        r.Pos = meshBufferOffset;
        long elementOffset = r.I64();
        long vertexBufferOffset = r.I64();
        r.I64();                          // secondary weights (unused in SF6)
        r.U32();                          // total buffer size
        int vertexBufferSize = (int)r.U32();
        r.U16();                          // main element count
        int elementCount = r.U16();
        int faceBufferEnd = (int)r.U32();
        long faceBufferOffset = vertexBufferOffset + vertexBufferSize;
        int faceBufferSize = faceBufferEnd - vertexBufferSize;

        var elements = new List<(ElementType type, int stride, int start)>();
        r.Pos = elementOffset;
        for (int i = 0; i < elementCount; i++)
            elements.Add(((ElementType)r.U16(), r.U16(), (int)r.U32()));

        var vb = data.AsSpan((int)vertexBufferOffset, vertexBufferSize);
        var posElem = elements.FirstOrDefault(e => e.type == ElementType.Position);
        int posIndex = elements.IndexOf(posElem);
        if (posIndex < 0) throw new InvalidDataException("Mesh has no position data");
        int posEnd = posIndex + 1 < elements.Count ? elements[posIndex + 1].start : vertexBufferSize;
        int vertexCount = (posEnd - posElem.start) / 12;

        var mesh = new MeshData
        {
            VertexCount = vertexCount,
            BoundsMin = bboxMin,
            BoundsMax = bboxMax,
            Positions = new float[vertexCount * 3],
            Normals = new float[vertexCount * 3],
            Tangents = new float[vertexCount * 4],
            Uv0 = new float[vertexCount * 2],
            SubMeshes = [],
            MaterialNames = [],
        };

        var seen = new HashSet<ElementType>();
        foreach (var e in elements)
        {
            if (!seen.Add(e.type)) continue;   // a repeated element entry belongs to a unique shadow LOD; skip it
            var src = vb[e.start..];
            switch (e.type)
            {
                case ElementType.Position:
                    for (int i = 0; i < vertexCount * 3; i++)
                        mesh.Positions[i] = BinaryPrimitives.ReadSingleLittleEndian(src[(i * 4)..]);
                    break;
                case ElementType.NorTan:
                    for (int v = 0; v < vertexCount; v++)
                    {
                        var p = src.Slice(v * 8, 8);
                        mesh.Normals[v * 3] = (sbyte)p[0] / 127f;
                        mesh.Normals[v * 3 + 1] = (sbyte)p[1] / 127f;
                        mesh.Normals[v * 3 + 2] = (sbyte)p[2] / 127f;
                        mesh.Tangents[v * 4] = (sbyte)p[4] / 127f;
                        mesh.Tangents[v * 4 + 1] = (sbyte)p[5] / 127f;
                        mesh.Tangents[v * 4 + 2] = (sbyte)p[6] / 127f;
                        mesh.Tangents[v * 4 + 3] = (sbyte)p[7] < 0 ? -1f : 1f;
                    }
                    break;
                case ElementType.Uv:
                case ElementType.Uv2:
                {
                    // UVs are half floats in D3D convention (v=0 at the top). Textures are uploaded top row first,
                    // so they are used as-is with no flip.
                    var uv = e.type == ElementType.Uv ? mesh.Uv0 : (mesh.Uv1 = new float[vertexCount * 2]);
                    for (int i = 0; i < vertexCount * 2; i++)
                        uv[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(src[(i * 2)..]);
                    break;
                }
                case ElementType.Weight:
                {
                    // 16 bytes per vertex: 8 bytes of packed indices (SF6: six 10-bit indices) + 8 weight bytes
                    mesh.BoneIndices = new ushort[vertexCount * 6];
                    mesh.BoneWeights = new float[vertexCount * 6];
                    for (int v = 0; v < vertexCount; v++)
                    {
                        var p = src.Slice(v * 16, 16);
                        ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(p);
                        int[] shifts = [0, 10, 20, 32, 42, 52];
                        for (int k = 0; k < 6; k++)
                        {
                            mesh.BoneIndices[v * 6 + k] = (ushort)((packed >> shifts[k]) & 0x3FF);
                            mesh.BoneWeights[v * 6 + k] = p[8 + k] / 255f;
                        }
                    }
                    break;
                }
                case ElementType.Color:
                    mesh.Colors = src[..(vertexCount * 4)].ToArray();
                    break;
            }
        }

        // ---- Indices: one shared array, with each submesh's vertexStart already added ----
        var fb = data.AsSpan((int)faceBufferOffset, faceBufferSize);
        int totalIndices = parts.Sum(p => p.faceCount);
        mesh.Indices = new uint[totalIndices];
        int cursor = 0;
        foreach (var p in parts)
        {
            for (int i = 0; i < p.faceCount; i++)
            {
                int idx = p.faceStart + i;
                uint local = index32
                    ? BinaryPrimitives.ReadUInt32LittleEndian(fb[(idx * 4)..])
                    : BinaryPrimitives.ReadUInt16LittleEndian(fb[(idx * 2)..]);
                mesh.Indices[cursor + i] = local + (uint)p.vertexStart;
            }
            mesh.SubMeshes.Add(new SubMesh(p.group, p.material, cursor, p.faceCount));
            cursor += p.faceCount;
        }

        // ---- Material names ----
        if (materialRemapOffset != 0)
        {
            r.Pos = materialRemapOffset;
            for (int i = 0; i < materialCount; i++)
            {
                int n = r.U16();
                mesh.MaterialNames.Add(n < names.Count ? names[n] : $"material_{i}");
            }
        }

        // ---- Skeleton (used from Phase 3) ----
        if ((contentFlags & 0x2) != 0 && skeletonOffset != 0)
            mesh.Bones = ReadSkeleton(r, skeletonOffset, boneRemapOffset, names, out mesh.WeightedBoneMap);

        return mesh;
    }

    private static List<Bone> ReadSkeleton(Reader r, long offset, long boneRemapOffset, List<string> names, out int[] weightedBoneMap)
    {
        r.Pos = offset;
        int boneCount = (int)r.U32();
        int remapCount = (int)r.U32();
        r.I64();
        long headerOffset = r.I64();
        long localOffset = r.I64();
        r.I64();                          // world matrices
        long inverseOffset = r.I64();
        weightedBoneMap = new int[remapCount];
        for (int i = 0; i < remapCount; i++) weightedBoneMap[i] = r.U16();

        var boneNames = new string[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            r.Pos = boneRemapOffset + i * 2L;
            int n = r.U16();
            boneNames[i] = n < names.Count ? names[n] : $"bone_{i}";
        }

        var bones = new List<Bone>(boneCount);
        for (int i = 0; i < boneCount; i++)
        {
            r.Pos = headerOffset + i * 16L;
            r.U16();
            int parent = r.I16();
            r.Pos = localOffset + i * 64L;
            var local = r.Mat4();
            r.Pos = inverseOffset + i * 64L;
            var inverse = r.Mat4();
            bones.Add(new Bone(boneNames[i], parent, local, inverse));
        }
        return bones;
    }

    /// <summary>Little-endian cursor over a byte array.</summary>
    private sealed class Reader(byte[] data)
    {
        public long Pos;
        private ReadOnlySpan<byte> Take(int n)
        {
            if (Pos < 0 || Pos + n > data.Length) throw new InvalidDataException($"Read past end of mesh at 0x{Pos:X}");
            var s = data.AsSpan((int)Pos, n);
            Pos += n;
            return s;
        }
        public byte U8() => Take(1)[0];
        public sbyte I8() => (sbyte)Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        public Vector3 Vec3() => new(F32(), F32(), F32());
        public void Skip(int n) => Pos += n;
        public void Align(int a) => Pos = (Pos + a - 1) / a * a;
        public Matrix4x4 Mat4() => new(F32(), F32(), F32(), F32(), F32(), F32(), F32(), F32(),
                                       F32(), F32(), F32(), F32(), F32(), F32(), F32(), F32());
        public string CString(long at)
        {
            int start = (int)at, end = start;
            while (end < data.Length && data[end] != 0) end++;
            return Encoding.UTF8.GetString(data, start, end - start);
        }
    }
}

/// <summary>Engine-neutral mesh data in a GPU-friendly layout (shared vertex arrays plus index ranges).</summary>
public sealed class MeshData
{
    public int VertexCount { get; init; }
    public Vector3 BoundsMin { get; init; }
    public Vector3 BoundsMax { get; init; }
    public required float[] Positions { get; init; }   // xyz
    public required float[] Normals { get; init; }     // xyz
    public required float[] Tangents { get; init; }    // xyz + handedness
    public required float[] Uv0 { get; init; }         // uv
    public float[]? Uv1 { get; set; }
    public byte[]? Colors { get; set; }                 // rgba8
    public ushort[]? BoneIndices { get; set; }          // 6 per vertex, indexes WeightedBoneMap
    public float[]? BoneWeights { get; set; }           // 6 per vertex
    public uint[] Indices { get; set; } = [];
    public required List<SubMesh> SubMeshes { get; init; }
    public required List<string> MaterialNames { get; init; }
    public List<Bone> Bones { get; set; } = [];
    public int[] WeightedBoneMap = [];
}

/// <param name="Group">Visibility group ID (in SF6, parts can be toggled per group)</param>
public sealed record SubMesh(int Group, int MaterialIndex, int IndexStart, int IndexCount);

public sealed record Bone(string Name, int Parent, Matrix4x4 LocalTransform, Matrix4x4 InverseBind);
