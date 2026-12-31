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
                vertex.Position += normal * shellOffset;
                vertex.Normal = normal;
                vertex.BaseColor = color;
                vertex.Material = material;
                vertex.IsWardrobeShell = true;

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
        HumanoidAnatomicalZone.Head => new Vector4(0.075f, 0.09f, 0.105f, 1f),
        HumanoidAnatomicalZone.Torso => new Vector4(0.19f, 0.235f, 0.15f, 1f),
        HumanoidAnatomicalZone.Arms => new Vector4(0.15f, 0.19f, 0.12f, 1f),
        HumanoidAnatomicalZone.Hands => new Vector4(0.055f, 0.065f, 0.07f, 1f),
        HumanoidAnatomicalZone.Legs => new Vector4(0.105f, 0.145f, 0.10f, 1f),
        HumanoidAnatomicalZone.Feet => new Vector4(0.045f, 0.05f, 0.055f, 1f),
        _ => new Vector4(0.15f, 0.18f, 0.14f, 1f)
    };

    private static Vector4 ZoneMaterial(HumanoidAnatomicalZone zone) => zone switch
    {
        HumanoidAnatomicalZone.Head => new Vector4(0f, 0.60f, 0.32f, 0f),
        HumanoidAnatomicalZone.Torso => new Vector4(0f, 0.20f, 0.70f, 0f),
        HumanoidAnatomicalZone.Arms => new Vector4(0f, 0.14f, 0.78f, 0f),
        HumanoidAnatomicalZone.Hands => new Vector4(0f, 0.12f, 0.82f, 0f),
        HumanoidAnatomicalZone.Legs => new Vector4(0f, 0.13f, 0.80f, 0f),
        HumanoidAnatomicalZone.Feet => new Vector4(0f, 0.24f, 0.62f, 0f),
        _ => new Vector4(0f, 0.15f, 0.76f, 0f)
    };
}
