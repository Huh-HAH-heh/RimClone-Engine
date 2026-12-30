using System.Numerics;

namespace RimClone.Engine.Blueprints;

internal enum UnitBlueprintVariant : byte
{
    LightScout,
    AssaultMech,
    Soldier,
    Turret
}

internal static class UnitBlueprintGenerator
{
    private static readonly Vector4 Armor = new(0.20f, 0.43f, 0.56f, 1f);
    private static readonly Vector4 ArmorLight = new(0.37f, 0.61f, 0.69f, 1f);
    private static readonly Vector4 Joint = new(0.075f, 0.105f, 0.13f, 1f);
    private static readonly Vector4 Trim = new(0.78f, 0.37f, 0.13f, 1f);
    private static readonly Vector4 Visor = new(0.12f, 0.94f, 0.92f, 1f);

    private static readonly EntityBlueprint Assault = BuildAssaultMech();
    private static readonly EntityBlueprint Scout = ScaleBlueprint(Assault, 0.84f, "Light scout mech");
    private static readonly EntityBlueprint SoldierUnit = ScaleBlueprint(Assault, 0.57f, "Infantry exosuit");
    private static readonly EntityBlueprint TurretUnit = BuildTurret();

    public static EntityBlueprint CreateRobot(UnitBlueprintVariant variant = UnitBlueprintVariant.AssaultMech) =>
        variant switch
        {
            UnitBlueprintVariant.LightScout => Scout,
            UnitBlueprintVariant.Soldier => SoldierUnit,
            UnitBlueprintVariant.Turret => TurretUnit,
            _ => Assault
        };

    private static EntityBlueprint BuildAssaultMech()
    {
        var nodes = new List<BlueprintNode>(40);
        var links = new List<BlueprintLink>(48);

        int pelvis = AddRoot(nodes, new Vector3(0f, 1.86f, 0f),
            new Vector3(0.42f, 0.24f, 0.32f), 320f, 46f, 2, Armor);

        // The pelvis is the single anchor. Both leg chains are built by matching
        // opposing sockets; their feet terminate exactly at local Y = 0.
        for (int sideIndex = 0; sideIndex < 2; sideIndex++)
        {
            float side = sideIndex == 0 ? -1f : 1f;
            int thigh = Attach(nodes, links, pelvis,
                new Vector3(side * 0.27f, -0.20f, 0f), new Vector3(0f, 0.32f, 0f),
                new Vector3(0.22f, 0.36f, 0.24f), BlueprintPrimitive.Box,
                180f, 19f, 2, ArmorLight);

            int knee = Attach(nodes, links, thigh,
                new Vector3(0f, -0.32f, 0f), new Vector3(0f, 0.10f, 0f),
                new Vector3(0.19f, 0.18f, 0.20f), BlueprintPrimitive.Box,
                115f, 12f, 4, Joint);

            int shin = Attach(nodes, links, knee,
                new Vector3(0f, -0.14f, 0f), new Vector3(0f, 0.29f, 0f),
                new Vector3(0.18f, 0.33f, 0.22f), BlueprintPrimitive.Box,
                165f, 18f, 2, Armor);

            int foot = Attach(nodes, links, shin,
                new Vector3(0f, -0.29f, 0f), new Vector3(0f, 0.08f, -0.04f),
                new Vector3(0.32f, 0.12f, 0.43f), BlueprintPrimitive.Box,
                130f, 15f, 3, Joint);

            Attach(nodes, links, foot,
                new Vector3(0f, 0.105f, 0.13f), new Vector3(0f, -0.035f, 0f),
                new Vector3(0.22f, 0.035f, 0.18f), BlueprintPrimitive.Box,
                65f, 5f, 3, Trim);
        }

        int torso = Attach(nodes, links, pelvis,
            new Vector3(0f, 0.20f, 0f), new Vector3(0f, -0.40f, 0f),
            new Vector3(0.52f, 0.44f, 0.32f), BlueprintPrimitive.Box,
            360f, 52f, 2, Armor);

        Attach(nodes, links, torso,
            new Vector3(0f, 0.02f, 0.29f), new Vector3(0f, 0f, -0.04f),
            new Vector3(0.37f, 0.27f, 0.075f), BlueprintPrimitive.Box,
            180f, 14f, 3, ArmorLight);

        Attach(nodes, links, torso,
            new Vector3(0f, -0.30f, 0.24f), new Vector3(0f, 0.07f, -0.025f),
            new Vector3(0.26f, 0.12f, 0.065f), BlueprintPrimitive.Box,
            95f, 9f, 3, Trim);

        int neck = Attach(nodes, links, torso,
            new Vector3(0f, 0.40f, 0f), new Vector3(0f, -0.08f, 0f),
            new Vector3(0.14f, 0.12f, 0.14f), BlueprintPrimitive.Cylinder,
            90f, 8f, 4, Joint);

        int head = Attach(nodes, links, neck,
            new Vector3(0f, 0.08f, 0f), new Vector3(0f, -0.14f, 0f),
            new Vector3(0.25f, 0.18f, 0.22f), BlueprintPrimitive.Box,
            170f, 14f, 2, ArmorLight);

        Attach(nodes, links, head,
            new Vector3(0f, 0.015f, 0.19f), new Vector3(0f, 0f, -0.03f),
            new Vector3(0.18f, 0.07f, 0.04f), BlueprintPrimitive.Box,
            110f, 4f, 5, Visor);

        int powerPack = Attach(nodes, links, torso,
            new Vector3(0f, 0.02f, -0.29f), new Vector3(0f, 0f, 0.10f),
            new Vector3(0.28f, 0.31f, 0.16f), BlueprintPrimitive.Box,
            205f, 24f, 3, Joint);

        for (int sideIndex = 0; sideIndex < 2; sideIndex++)
        {
            float side = sideIndex == 0 ? -1f : 1f;

            Attach(nodes, links, powerPack,
                new Vector3(side * 0.24f, 0.06f, -0.02f), new Vector3(-side * 0.07f, 0f, 0f),
                new Vector3(0.09f, 0.25f, 0.10f), BlueprintPrimitive.Cylinder,
                80f, 5f, 4, Trim);

            Attach(nodes, links, torso,
                new Vector3(side * 0.48f, 0.28f, 0f), new Vector3(-side * 0.23f, 0f, 0f),
                new Vector3(0.27f, 0.20f, 0.31f), BlueprintPrimitive.Box,
                155f, 13f, 2, ArmorLight);

            int shoulder = Attach(nodes, links, torso,
                new Vector3(side * 0.48f, 0.22f, 0f), new Vector3(-side * 0.12f, 0f, 0f),
                new Vector3(0.16f, 0.16f, 0.16f), BlueprintPrimitive.Cylinder,
                100f, 9f, 4, Joint);

            int upperArm = Attach(nodes, links, shoulder,
                new Vector3(0f, -0.12f, 0f), new Vector3(0f, 0.24f, 0f),
                new Vector3(0.16f, 0.28f, 0.17f), BlueprintPrimitive.Box,
                135f, 12f, 2, Armor);

            int elbow = Attach(nodes, links, upperArm,
                new Vector3(0f, -0.24f, 0f), new Vector3(0f, 0.11f, 0f),
                new Vector3(0.15f, 0.15f, 0.16f), BlueprintPrimitive.Cylinder,
                85f, 7f, 4, Joint);

            int forearm = Attach(nodes, links, elbow,
                new Vector3(0f, -0.11f, 0f), new Vector3(0f, 0.20f, 0f),
                new Vector3(0.18f, 0.24f, 0.19f), BlueprintPrimitive.Box,
                145f, 13f, 2, ArmorLight);

            int hand = Attach(nodes, links, forearm,
                new Vector3(0f, -0.20f, 0f), new Vector3(0f, 0.08f, 0f),
                new Vector3(0.19f, 0.12f, 0.20f), BlueprintPrimitive.Box,
                90f, 8f, 4, Joint);

            Attach(nodes, links, hand,
                new Vector3(0f, 0f, 0.18f), new Vector3(0f, 0f, -0.025f),
                new Vector3(0.15f, 0.075f, 0.12f), BlueprintPrimitive.Box,
                65f, 5f, 3, Trim);

            // The right manipulator carries an integrated short cannon; the left
            // remains a broad articulated gripping hand.
            if (side > 0f)
            {
                Attach(nodes, links, forearm,
                    new Vector3(0f, 0.015f, 0.17f), new Vector3(0f, 0f, -0.15f),
                    new Vector3(0.12f, 0.12f, 0.31f), BlueprintPrimitive.Cylinder,
                    115f, 11f, 4, Joint);
            }
        }

        return new EntityBlueprint("Assault mech", nodes.ToArray(), links.ToArray(), isUnit: true);
    }

    private static EntityBlueprint BuildTurret()
    {
        var nodes = new List<BlueprintNode>(10);
        var links = new List<BlueprintLink>(12);
        int baseNode = AddRoot(nodes, new Vector3(0f, 0.15f, 0f),
            new Vector3(0.68f, 0.15f, 0.68f), 520f, 68f, 3, Joint);

        int housing = Attach(nodes, links, baseNode,
            new Vector3(0f, 0.11f, 0f), new Vector3(0f, -0.34f, 0f),
            new Vector3(0.56f, 0.36f, 0.56f), BlueprintPrimitive.Box,
            310f, 42f, 2, Armor);

        Attach(nodes, links, housing,
            new Vector3(0f, 0.30f, 0.52f), new Vector3(0f, 0f, -0.68f),
            new Vector3(0.15f, 0.13f, 0.82f), BlueprintPrimitive.Box,
            155f, 19f, 4, Joint);

        int optic = Attach(nodes, links, housing,
            new Vector3(0f, 0.35f, 0f), new Vector3(0f, -0.08f, 0f),
            new Vector3(0.20f, 0.12f, 0.20f), BlueprintPrimitive.Cylinder,
            105f, 8f, 5, Visor);

        Attach(nodes, links, optic,
            new Vector3(0f, 0f, 0.17f), new Vector3(0f, 0f, -0.025f),
            new Vector3(0.12f, 0.055f, 0.04f), BlueprintPrimitive.Box,
            65f, 3f, 5, Visor);

        return new EntityBlueprint("Parametric defense turret", nodes.ToArray(), links.ToArray(), isUnit: true);
    }

    private static EntityBlueprint ScaleBlueprint(EntityBlueprint source, float scale, string name)
    {
        var nodes = new BlueprintNode[source.Nodes.Length];
        float massScale = scale * scale * scale;
        for (int i = 0; i < nodes.Length; i++)
        {
            BlueprintNode node = source.Nodes[i];
            BlueprintTransform transform = node.LocalTransform with
            {
                Position = node.LocalTransform.Position * scale
            };
            nodes[i] = node with
            {
                LocalTransform = transform,
                Size = node.Size * scale,
                Mass = MathF.Max(0.05f, node.Mass * massScale)
            };
        }

        return new EntityBlueprint(name, nodes, (BlueprintLink[])source.Links.Clone(), source.IsUnit);
    }

    private static int AddRoot(
        List<BlueprintNode> nodes,
        Vector3 position,
        Vector3 size,
        float hp,
        float mass,
        ushort material,
        Vector4 color)
    {
        int index = nodes.Count;
        nodes.Add(new BlueprintNode(
            new BlueprintTransform(position, Quaternion.Identity, Vector3.One),
            BlueprintPrimitive.Box, size, hp, true, mass, material, color));
        return index;
    }

    private static int Attach(
        List<BlueprintNode> nodes,
        List<BlueprintLink> links,
        int parentIndex,
        Vector3 parentSocket,
        Vector3 childSocket,
        Vector3 size,
        BlueprintPrimitive primitive,
        float hp,
        float mass,
        ushort material,
        Vector4 color)
    {
        BlueprintNode parent = nodes[parentIndex];
        Quaternion childRotation = Quaternion.Identity;
        Vector3 parentWorldSocket = parent.LocalTransform.Position +
            Vector3.Transform(parentSocket, parent.LocalTransform.Rotation);
        Vector3 childPosition = parentWorldSocket -
            Vector3.Transform(childSocket, childRotation);

        int index = nodes.Count;
        nodes.Add(new BlueprintNode(
            new BlueprintTransform(childPosition, childRotation, Vector3.One),
            primitive, size, hp, false, mass, material, color));
        links.Add(new BlueprintLink(parentIndex, index));
        return index;
    }
}
