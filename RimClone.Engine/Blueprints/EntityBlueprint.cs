using System.Numerics;

namespace RimClone.Engine.Blueprints;

internal enum BlueprintPrimitive : byte
{
    Box,
    Capsule,
    Cylinder,
    Wedge
}

internal readonly record struct BlueprintTransform(
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Scale)
{
    public static BlueprintTransform Identity =>
        new(Vector3.Zero, Quaternion.Identity, Vector3.One);
}

internal readonly record struct BlueprintNode(
    BlueprintTransform LocalTransform,
    BlueprintPrimitive Primitive,
    Vector3 Size,
    float MaxHp,
    bool IsAnchor,
    float Mass,
    ushort MaterialId,
    Vector4 BaseColor);

internal readonly record struct BlueprintLink(int NodeA, int NodeB);

internal sealed class EntityBlueprint
{
    public string Name { get; }
    public bool IsUnit { get; }
    public BlueprintNode[] Nodes { get; }
    public BlueprintLink[] Links { get; }
    internal int[][] Neighbours { get; }

    public EntityBlueprint(string name, BlueprintNode[] nodes, BlueprintLink[] links, bool isUnit = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(links);
        if (nodes.Length == 0)
            throw new ArgumentException("An entity blueprint must contain at least one node.", nameof(nodes));

        bool hasAnchor = false;
        for (int i = 0; i < nodes.Length; i++)
        {
            BlueprintNode node = nodes[i];
            hasAnchor |= node.IsAnchor;
            if (!IsFinite(node.LocalTransform.Position) ||
                !IsFinite(node.LocalTransform.Scale) ||
                !float.IsFinite(node.MaxHp) || node.MaxHp <= 0f ||
                !float.IsFinite(node.Mass) || node.Mass <= 0f ||
                node.Size.X <= 0f || node.Size.Y <= 0f || node.Size.Z <= 0f ||
                node.MaterialId == 0)
                throw new ArgumentOutOfRangeException(nameof(nodes), $"Blueprint node {i} contains invalid dimensions or properties.");
        }

        if (!hasAnchor)
            throw new ArgumentException("An entity blueprint must contain at least one structural anchor.", nameof(nodes));

        var adjacency = new List<int>[nodes.Length];
        for (int i = 0; i < adjacency.Length; i++)
            adjacency[i] = new List<int>(4);

        foreach (BlueprintLink link in links)
        {
            if ((uint)link.NodeA >= (uint)nodes.Length ||
                (uint)link.NodeB >= (uint)nodes.Length ||
                link.NodeA == link.NodeB)
                throw new ArgumentOutOfRangeException(nameof(links), "Blueprint links must connect two different valid nodes.");

            adjacency[link.NodeA].Add(link.NodeB);
            adjacency[link.NodeB].Add(link.NodeA);
        }

        Name = name;
        IsUnit = isUnit;
        Nodes = nodes;
        Links = links;
        Neighbours = new int[adjacency.Length][];
        for (int i = 0; i < adjacency.Length; i++)
            Neighbours[i] = adjacency[i].ToArray();
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
