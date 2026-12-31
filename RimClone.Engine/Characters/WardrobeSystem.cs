using System.Numerics;

namespace RimClone.Engine.Characters;

internal readonly record struct WardrobeGeometry(
    HumanoidSkinVertex[] Vertices,
    uint[] Indices,
    int BodyIndexCount,
    int FirstIndex,
    int IndexCount);

internal static class WardrobeSystem
{

    public static WardrobeGeometry AppendShell(
        HumanoidSkinVertex[] bodyVertices,
        uint[] bodyIndices,
        HumanoidAnatomicalZone[] triangleZones,
        float sourceHeight)
    {
        if (bodyIndices.Length == 0 ||
            bodyIndices.Length % 3 != 0 ||
            triangleZones.Length != bodyIndices.Length / 3)
            throw new ArgumentException("Humanoid source geometry is not a valid triangle list.");

        var vertices = new HumanoidSkinVertex[
            checked(bodyVertices.Length + bodyIndices.Length)];
        bodyVertices.CopyTo(vertices, 0);

        var indices = new uint[checked(bodyIndices.Length * 2)];
        bodyIndices.CopyTo(indices, 0);

        int shellVertexBase = bodyVertices.Length;
        int shellIndexBase = bodyIndices.Length;
        float shellOffset = Math.Clamp(sourceHeight * (0.018f / 1.80f), 1e-4f, sourceHeight * 0.03f);

        for (int triangle = 0; triangle < triangleZones.Length; triangle++)
        {
            int source = triangle * 3;
            HumanoidSkinVertex a = bodyVertices[checked((int)bodyIndices[source])];
            HumanoidSkinVertex b = bodyVertices[checked((int)bodyIndices[source + 1])];
            HumanoidSkinVertex c = bodyVertices[checked((int)bodyIndices[source + 2])];

            Vector3 faceNormal = Vector3.Cross(
                b.Position - a.Position,
                c.Position - a.Position);
            faceNormal = faceNormal.LengthSquared() > 1e-12f
                ? Vector3.Normalize(faceNormal)
                : Vector3.UnitY;

            Vector3 triangleNormal = a.Normal + b.Normal + c.Normal;
            triangleNormal = triangleNormal.LengthSquared() > 1e-12f
                ? Vector3.Normalize(triangleNormal)
                : faceNormal;
            Vector3 triangleCenter = (a.Position + b.Position + c.Position) / 3f;
            bool visorTriangle =
                triangleZones[triangle] == HumanoidAnatomicalZone.Head &&
                triangleNormal.Z > 0.60f &&
                MathF.Abs(triangleNormal.X) < 0.58f &&
                triangleCenter.Y > sourceHeight * 0.80f &&
                triangleCenter.Y < sourceHeight * 0.97f;

            Vector4 color = ZoneColor(triangleZones[triangle]);
            Vector4 material = ZoneMaterial(triangleZones[triangle]);

            for (int corner = 0; corner < 3; corner++)
            {
                HumanoidSkinVertex vertex = corner switch
                {
                    0 => a,
                    1 => b,
                    _ => c
                };

                Vector3 normal = vertex.Normal.LengthSquared() > 1e-12f
                    ? Vector3.Normalize(vertex.Normal)
                    : faceNormal;

                // Preserve the original JOINTS_0 / WEIGHTS_0 exactly.
                Vector4 sourceMaterial = vertex.Material;
                vertex.Position += normal * shellOffset;
                vertex.Normal = normal;
                vertex.BaseColor = color;
                vertex.Material = material;

                // Preserve the source GLB's Beta_Joints mask when clothing is
                // enabled: those hinge triangles stay dark brushed steel rather
                // than being painted over as fabric sleeves or trousers.
                if (sourceMaterial.Y >= 0.60f)
                {
                    vertex.BaseColor = new Vector4(0.10f, 0.12f, 0.14f, 1f);
                    vertex.Material.Y = 0.85f;
                    vertex.Material.Z = 0.35f;
                }

                // All three triangle corners carry the same flat mask.
                vertex.Material.W = visorTriangle ? 0.78f : 0f;

                int outputVertex = shellVertexBase + source + corner;
                vertices[outputVertex] = vertex;
                indices[shellIndexBase + source + corner] = checked((uint)outputVertex);
            }
        }

        return new WardrobeGeometry(
            vertices,
            indices,
            bodyIndices.Length,
            bodyIndices.Length,
            bodyIndices.Length);
    }

    private static Vector4 ZoneColor(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => new Vector4(0.16f, 0.19f, 0.22f, 1f), // gunmetal helmet
        HumanoidAnatomicalZone.Torso => new Vector4(0.075f, 0.085f, 0.095f, 1f), // graphite carrier
        HumanoidAnatomicalZone.Arms => new Vector4(0.10f, 0.12f, 0.09f, 1f), // dark olive fabric
        HumanoidAnatomicalZone.Hands => new Vector4(0.035f, 0.042f, 0.040f, 1f),
        HumanoidAnatomicalZone.Legs => new Vector4(0.075f, 0.095f, 0.060f, 1f), // olive trousers
        HumanoidAnatomicalZone.Feet => new Vector4(0.018f, 0.021f, 0.024f, 1f), // black boots
        _ => new Vector4(0.10f, 0.12f, 0.09f, 1f)
    };

    // x: texture layer, y: metallic, z: roughness, w: emissive visor mask.
    private static Vector4 ZoneMaterial(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => new Vector4(0f, 0.85f, 0.35f, 0f),
        HumanoidAnatomicalZone.Torso => new Vector4(0f, 0.16f, 0.88f, 0f),
        HumanoidAnatomicalZone.Arms => new Vector4(0f, 0.08f, 0.88f, 0f),
        HumanoidAnatomicalZone.Hands => new Vector4(0f, 0.12f, 0.86f, 0f),
        HumanoidAnatomicalZone.Legs => new Vector4(0f, 0.04f, 0.89f, 0f),
        HumanoidAnatomicalZone.Feet => new Vector4(0f, 0.22f, 0.72f, 0f),
        _ => new Vector4(0f, 0.08f, 0.84f, 0f)
    };
}
