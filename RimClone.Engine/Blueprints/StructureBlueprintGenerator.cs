using System.Numerics;

namespace RimClone.Engine.Blueprints;

internal static class StructureBlueprintGenerator
{
    public static EntityBlueprint CreateDefault()
    {
        static BlueprintNode Node(
            Vector3 position,
            Vector3 size,
            BlueprintPrimitive primitive,
            float hp,
            bool anchor,
            float mass,
            ushort material,
            Vector4 color) =>
            new(
                new BlueprintTransform(position, Quaternion.Identity, Vector3.One),
                primitive, size, hp, anchor, mass, material, color);

        var nodes = new[]
        {
            // 0: foundation is the structural anchor.
            Node(new Vector3(0f, 0f, 0f), new Vector3(4f, 0.22f, 4f),
                BlueprintPrimitive.Box, 900f, true, 1200f, 3, new Vector4(0.42f, 0.39f, 0.34f, 1f)),
            // 1-4: four load-bearing columns.
            Node(new Vector3(-3.35f, 2.0f, -3.35f), new Vector3(0.24f, 2f, 0.24f),
                BlueprintPrimitive.Box, 330f, false, 180f, 2, new Vector4(0.48f, 0.46f, 0.42f, 1f)),
            Node(new Vector3( 3.35f, 2.0f, -3.35f), new Vector3(0.24f, 2f, 0.24f),
                BlueprintPrimitive.Box, 330f, false, 180f, 2, new Vector4(0.48f, 0.46f, 0.42f, 1f)),
            Node(new Vector3(-3.35f, 2.0f,  3.35f), new Vector3(0.24f, 2f, 0.24f),
                BlueprintPrimitive.Box, 330f, false, 180f, 2, new Vector4(0.48f, 0.46f, 0.42f, 1f)),
            Node(new Vector3( 3.35f, 2.0f,  3.35f), new Vector3(0.24f, 2f, 0.24f),
                BlueprintPrimitive.Box, 330f, false, 180f, 2, new Vector4(0.48f, 0.46f, 0.42f, 1f)),
            // 5-8: four structural wall panels.
            Node(new Vector3(0f, 2.1f, -3.35f), new Vector3(3.05f, 1.2f, 0.12f),
                BlueprintPrimitive.Box, 210f, false, 250f, 3, new Vector4(0.58f, 0.49f, 0.37f, 1f)),
            Node(new Vector3(0f, 2.1f,  3.35f), new Vector3(3.05f, 1.2f, 0.12f),
                BlueprintPrimitive.Box, 210f, false, 250f, 3, new Vector4(0.58f, 0.49f, 0.37f, 1f)),
            Node(new Vector3(-3.35f, 2.1f, 0f), new Vector3(0.12f, 1.2f, 3.05f),
                BlueprintPrimitive.Box, 210f, false, 250f, 3, new Vector4(0.58f, 0.49f, 0.37f, 1f)),
            Node(new Vector3( 3.35f, 2.1f, 0f), new Vector3(0.12f, 1.2f, 3.05f),
                BlueprintPrimitive.Box, 210f, false, 250f, 3, new Vector4(0.58f, 0.49f, 0.37f, 1f)),
            // 9: roof and 10: inner floor.
            Node(new Vector3(0f, 4.08f, 0f), new Vector3(3.9f, 0.18f, 3.9f),
                BlueprintPrimitive.Box, 460f, false, 520f, 2, new Vector4(0.31f, 0.34f, 0.38f, 1f)),
            Node(new Vector3(0f, 0.72f, 0f), new Vector3(3.12f, 0.12f, 3.12f),
                BlueprintPrimitive.Box, 250f, false, 340f, 3, new Vector4(0.52f, 0.48f, 0.41f, 1f))
        };

        var links = new[]
        {
            new BlueprintLink(0, 1), new BlueprintLink(0, 2),
            new BlueprintLink(0, 3), new BlueprintLink(0, 4),
            new BlueprintLink(1, 5), new BlueprintLink(2, 5),
            new BlueprintLink(3, 6), new BlueprintLink(4, 6),
            new BlueprintLink(1, 7), new BlueprintLink(3, 7),
            new BlueprintLink(2, 8), new BlueprintLink(4, 8),
            new BlueprintLink(1, 9), new BlueprintLink(2, 9),
            new BlueprintLink(3, 9), new BlueprintLink(4, 9),
            new BlueprintLink(0, 10), new BlueprintLink(5, 10),
            new BlueprintLink(6, 10), new BlueprintLink(7, 10),
            new BlueprintLink(8, 10)
        };

        return new EntityBlueprint("Procedural structure", nodes, links);
    }
}
