using System.Numerics;

using Brutal.GlfwApi;

namespace RimClone.Engine.Input;

internal sealed class TerrainEditorInput
{
    public Vector2 CursorPosition { get; private set; }
    public bool HasCursor { get; private set; }
    public bool PrimaryDown { get; private set; }

    public void OnCursor(double x, double y)
    {
        CursorPosition = new Vector2((float)x, (float)y);
        HasCursor = true;
    }

    public void OnMouseButton(GlfwMouseButton button, bool down)
    {
        if (button == GlfwMouseButton.Left)
            PrimaryDown = down;
    }

    public void Reset()
    {
        PrimaryDown = false;
        HasCursor = false;
    }
}
