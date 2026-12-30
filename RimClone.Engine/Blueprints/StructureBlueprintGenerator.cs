using System.Numerics;

namespace RimClone.Engine.Blueprints;

internal static class StructureBlueprintGenerator
{
    public static EntityBlueprint CreateDefault()
    {
        var nodes = new List<BlueprintNode>(48);
        var links = new List<BlueprintLink>(64);

        // HP values are calibrated for the sandbox 5.5 m / 260 damage charge:
        // the anchor and corner supports break, leaving intact wall panels and
        // the roof/turret as separate connected debris components.
        // The foundation's lower face is exactly local Y = 0.
        int foundation = Add(nodes, new Vector3(0f, 0.16f, 0f),
            new Vector3(4f, 0.16f, 4f), 200f, 1_450f, true,
            new Vector4(0.38f, 0.40f, 0.40f, 1f));

        // Corner columns overlap the foundation and carry the roof.
        int[] posts = new int[4];
        ReadOnlySpan<Vector2> corners =
        [
            new Vector2(-3.45f, -3.45f),
            new Vector2( 3.45f, -3.45f),
            new Vector2(-3.45f,  3.45f),
            new Vector2( 3.45f,  3.45f)
        ];

        for (int i = 0; i < corners.Length; i++)
        {
            Vector2 corner = corners[i];
            posts[i] = Attach(nodes, links, foundation,
                new Vector3(corner.X, 0.12f, corner.Y), new Vector3(0f, -1.24f, 0f),
                new Vector3(0.25f, 1.28f, 0.25f), 35f, 210f, 2,
                new Vector4(0.47f, 0.49f, 0.48f, 1f));
        }

        // Wall panels are deliberately segmented. Lower and upper rows leave
        // continuous horizontal firing slits, while the north lower row has a doorway.
        for (int side = 0; side < 4; side++)
        {
            bool alongX = side < 2;
            float sideOffset = (side % 2 == 0) ? -3.45f : 3.45f;
            int postA = side switch
            {
                0 => posts[0],
                1 => posts[2],
                2 => posts[0],
                _ => posts[1]
            };
            int postB = side switch
            {
                0 => posts[1],
                1 => posts[3],
                2 => posts[2],
                _ => posts[3]
            };

            for (int segment = 0; segment < 3; segment++)
            {
                float along = (segment - 1) * 2.15f;
                Vector3 center = alongX
                    ? new Vector3(along, 0.96f, sideOffset)
                    : new Vector3(sideOffset, 0.96f, along);
                Vector3 size = alongX
                    ? new Vector3(1.08f, 0.64f, 0.12f)
                    : new Vector3(0.12f, 0.64f, 1.08f);

                // Keep the middle lower opening on the north side for access.
                if (!(side == 0 && segment == 1))
                    AddWallPanel(nodes, links, center, size, postA, postB, 75f, 125f);

                Vector3 upperCenter = new(center.X, 2.25f, center.Z);
                Vector3 upperSize = new(size.X, 0.34f, size.Z);
                AddWallPanel(nodes, links, upperCenter, upperSize, postA, postB, 62f, 105f);
            }
        }

        int roof = Add(nodes, new Vector3(0f, 2.70f, 0f),
            new Vector3(3.90f, 0.16f, 3.90f), 180f, 620f, false,
            new Vector4(0.30f, 0.34f, 0.38f, 1f));
        for (int i = 0; i < posts.Length; i++)
            links.Add(new BlueprintLink(posts[i], roof));

        // A low parapet frames the roof and remains connected to the slab.
        int northLip = Add(nodes, new Vector3(0f, 2.91f, -3.48f),
            new Vector3(3.25f, 0.10f, 0.12f), 75f, 82f, false,
            new Vector4(0.40f, 0.44f, 0.46f, 1f));
        int southLip = Add(nodes, new Vector3(0f, 2.91f, 3.48f),
            new Vector3(3.25f, 0.10f, 0.12f), 75f, 82f, false,
            new Vector4(0.40f, 0.44f, 0.46f, 1f));
        int westLip = Add(nodes, new Vector3(-3.48f, 2.91f, 0f),
            new Vector3(0.12f, 0.10f, 3.25f), 75f, 82f, false,
            new Vector4(0.40f, 0.44f, 0.46f, 1f));
        int eastLip = Add(nodes, new Vector3(3.48f, 2.91f, 0f),
            new Vector3(0.12f, 0.10f, 3.25f), 75f, 82f, false,
            new Vector4(0.40f, 0.44f, 0.46f, 1f));
        links.Add(new BlueprintLink(roof, northLip));
        links.Add(new BlueprintLink(roof, southLip));
        links.Add(new BlueprintLink(roof, westLip));
        links.Add(new BlueprintLink(roof, eastLip));

        int turretBase = Attach(nodes, links, roof,
            new Vector3(0f, 0.14f, 0f), new Vector3(0f, -0.12f, 0f),
            new Vector3(0.92f, 0.16f, 0.92f), 140f, 270f, 3,
            new Vector4(0.34f, 0.39f, 0.43f, 1f));

        int turretHousing = Attach(nodes, links, turretBase,
            new Vector3(0f, 0.12f, 0f), new Vector3(0f, -0.34f, 0f),
            new Vector3(0.62f, 0.38f, 0.62f), 130f, 195f, 2,
            new Vector4(0.48f, 0.49f, 0.45f, 1f));

        Attach(nodes, links, turretHousing,
            new Vector3(0f, 0.02f, 0.56f), new Vector3(0f, 0f, -0.68f),
            new Vector3(0.16f, 0.13f, 0.84f), 110f, 55f, 4,
            new Vector4(0.17f, 0.21f, 0.23f, 1f));

        int turretOptic = Attach(nodes, links, turretHousing,
            new Vector3(0f, 0.34f, 0f), new Vector3(0f, -0.08f, 0f),
            new Vector3(0.22f, 0.12f, 0.22f), 95f, 24f, 5,
            new Vector4(0.12f, 0.88f, 0.82f, 1f));

        Attach(nodes, links, turretOptic,
            new Vector3(0f, 0f, 0.19f), new Vector3(0f, 0f, -0.025f),
            new Vector3(0.13f, 0.06f, 0.04f), 55f, 8f, 5,
            new Vector4(0.12f, 0.94f, 0.90f, 1f));

        return new EntityBlueprint("Segmented bunker outpost", nodes.ToArray(), links.ToArray());
    }

    private static void AddWallPanel(
        List<BlueprintNode> nodes,
        List<BlueprintLink> links,
        Vector3 position,
        Vector3 size,
        int postA,
        int postB,
        float hp,
        float mass)
    {
        int index = Add(nodes, position, size, hp, mass, false,
            new Vector4(0.55f, 0.49f, 0.39f, 1f));
        links.Add(new BlueprintLink(postA, index));
        links.Add(new BlueprintLink(postB, index));
    }

    private static int Add(
        List<BlueprintNode> nodes,
        Vector3 position,
        Vector3 size,
        float hp,
        float mass,
        bool anchor,
        Vector4 color)
    {
        int index = nodes.Count;
        nodes.Add(new BlueprintNode(
            new BlueprintTransform(position, Quaternion.Identity, Vector3.One),
            BlueprintPrimitive.Box, size, hp, anchor, mass, 3, color));
        return index;
    }

    private static int Attach(
        List<BlueprintNode> nodes,
        List<BlueprintLink> links,
        int parentIndex,
        Vector3 parentSocket,
        Vector3 childSocket,
        Vector3 size,
        float hp,
        float mass,
        ushort material,
        Vector4 color)
    {
        BlueprintNode parent = nodes[parentIndex];
        Vector3 socketWorld = parent.LocalTransform.Position +
            Vector3.Transform(parentSocket, parent.LocalTransform.Rotation);
        Vector3 childPosition = socketWorld - childSocket;
        int index = nodes.Count;
        nodes.Add(new BlueprintNode(
            new BlueprintTransform(childPosition, Quaternion.Identity, Vector3.One),
            BlueprintPrimitive.Box, size, hp, false, mass, material, color));
        links.Add(new BlueprintLink(parentIndex, index));
        return index;
    }
}
