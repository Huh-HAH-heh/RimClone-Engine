using System.Numerics;

namespace RimClone.Engine.Blueprints;

internal static class UnitBlueprintGenerator
{
    public static EntityBlueprint CreateRobot()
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
            // 0: anchored torso/central frame.
            Node(new Vector3(0f, 1.25f, 0f), new Vector3(0.34f, 0.5f, 0.23f),
                BlueprintPrimitive.Box, 260f, true, 42f, 2, new Vector4(0.24f, 0.62f, 0.78f, 1f)),
            Node(new Vector3(0f, 2.0f, 0f), new Vector3(0.23f, 0.29f, 0.23f),
                BlueprintPrimitive.Capsule, 120f, false, 12f, 4, new Vector4(0.72f, 0.82f, 0.86f, 1f)),
            Node(new Vector3(-0.52f, 1.45f, 0f), new Vector3(0.16f, 0.34f, 0.16f),
                BlueprintPrimitive.Capsule, 95f, false, 8f, 2, new Vector4(0.28f, 0.54f, 0.70f, 1f)),
            Node(new Vector3( 0.52f, 1.45f, 0f), new Vector3(0.16f, 0.34f, 0.16f),
                BlueprintPrimitive.Capsule, 95f, false, 8f, 2, new Vector4(0.28f, 0.54f, 0.70f, 1f)),
            Node(new Vector3(-0.66f, 0.92f, 0f), new Vector3(0.13f, 0.31f, 0.13f),
                BlueprintPrimitive.Capsule, 82f, false, 6f, 2, new Vector4(0.35f, 0.58f, 0.72f, 1f)),
            Node(new Vector3( 0.66f, 0.92f, 0f), new Vector3(0.13f, 0.31f, 0.13f),
                BlueprintPrimitive.Capsule, 82f, false, 6f, 2, new Vector4(0.35f, 0.58f, 0.72f, 1f)),
            Node(new Vector3(-0.2f, 0.48f, 0f), new Vector3(0.18f, 0.31f, 0.18f),
                BlueprintPrimitive.Capsule, 145f, false, 18f, 2, new Vector4(0.24f, 0.47f, 0.62f, 1f)),
            Node(new Vector3( 0.2f, 0.48f, 0f), new Vector3(0.18f, 0.31f, 0.18f),
                BlueprintPrimitive.Capsule, 145f, false, 18f, 2, new Vector4(0.24f, 0.47f, 0.62f, 1f)),
            Node(new Vector3(-0.2f, 0.08f, 0.1f), new Vector3(0.25f, 0.1f, 0.34f),
                BlueprintPrimitive.Box, 75f, false, 7f, 3, new Vector4(0.16f, 0.22f, 0.26f, 1f)),
            Node(new Vector3( 0.2f, 0.08f, 0.1f), new Vector3(0.25f, 0.1f, 0.34f),
                BlueprintPrimitive.Box, 75f, false, 7f, 3, new Vector4(0.16f, 0.22f, 0.26f, 1f)),
            Node(new Vector3(-0.48f, 1.62f, 0f), new Vector3(0.17f, 0.15f, 0.17f),
                BlueprintPrimitive.Cylinder, 80f, false, 4f, 2, new Vector4(0.42f, 0.72f, 0.82f, 1f)),
            Node(new Vector3(0.48f, 1.62f, 0f), new Vector3(0.17f, 0.15f, 0.17f),
                BlueprintPrimitive.Cylinder, 80f, false, 4f, 2, new Vector4(0.42f, 0.72f, 0.82f, 1f))
        };

        var links = new[]
        {
            new BlueprintLink(0, 1),
            new BlueprintLink(0, 10), new BlueprintLink(0, 11),
            new BlueprintLink(10, 2), new BlueprintLink(11, 3),
            new BlueprintLink(2, 4), new BlueprintLink(3, 5),
            new BlueprintLink(0, 6), new BlueprintLink(0, 7),
            new BlueprintLink(6, 8), new BlueprintLink(7, 9)
        };

        return new EntityBlueprint("Procedural robot", nodes, links);
    }
}
