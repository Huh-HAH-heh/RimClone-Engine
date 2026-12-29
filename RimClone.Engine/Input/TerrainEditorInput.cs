using System.Numerics;

using Brutal.GlfwApi;

namespace RimClone.Engine.Input;

internal sealed class TerrainEditorInput
{
    public Vector2 CursorPosition { get; private set; }
    public bool HasCursor { get; private set; }
    public bool PrimaryDown { get; private set; }
    private bool _primaryPressed;

    public void OnCursor(double x, double y)
    {
        CursorPosition = new Vector2((float)x, (float)y);
        HasCursor = true;
    }

    public void OnMouseButton(GlfwMouseButton button, bool down)
    {
        if (button != GlfwMouseButton.Left)
            return;

        if (down && !PrimaryDown)
            _primaryPressed = true;
        PrimaryDown = down;
    }

    public bool ConsumePrimaryPress()
    {
        bool pressed = _primaryPressed;
        _primaryPressed = false;
        return pressed;
    }

    public void CancelPrimary()
    {
        PrimaryDown = false;
        _primaryPressed = false;
    }

    public void Reset()
    {
        PrimaryDown = false;
        _primaryPressed = false;
        HasCursor = false;
    }
}
