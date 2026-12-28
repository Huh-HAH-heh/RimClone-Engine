using System.Numerics;

using Brutal.GlfwApi;
using RimClone.Camera.Core;
using RimClone.Engine.Diagnostics;

namespace RimClone.Engine.Input;

/// <summary>
/// Translates GLFW events into the portable CameraInput contract.
/// It owns device state only; camera math remains in Camera.Core.
/// </summary>
internal sealed class GlfwCameraInputAdapter
{
    private readonly bool[] _keys = new bool[Enum.GetValues<CameraKey>().Length];

    private bool _leftMouseDown;
    private bool _rightMouseDown;
    private bool _middleMouseDown;
    private bool _leftShiftDown;
    private bool _rightShiftDown;
    private bool _leftControlDown;
    private bool _rightControlDown;
    private bool _leftAltDown;
    private bool _rightAltDown;

    private bool _keyboardEnabled = true;
    private bool _mouseEnabled = true;
    private bool _dragAllowed;
    private bool _hasCursor;
    private double _cursorX;
    private double _cursorY;

    private Vector2 _orbitDelta;
    private Vector2 _panDelta;
    private float _zoomSteps;
    private float _speedSteps;

    public void SetKeyboardEnabled(bool enabled)
    {
        if (_keyboardEnabled == enabled)
            return;

        _keyboardEnabled = enabled;
        if (!enabled)
            Array.Clear(_keys);

        TerrainDiagnostics.Camera($"KEYBOARD_CAPTURE enabled={enabled}");
    }

    public void SetMouseEnabled(bool enabled)
    {
        if (_mouseEnabled == enabled)
            return;

        _mouseEnabled = enabled;
        _dragAllowed = enabled &&
            (_leftMouseDown || _rightMouseDown || _middleMouseDown);
        _hasCursor = false;
        ClearPendingMouseInput();

        TerrainDiagnostics.Camera(
            $"MOUSE_CAPTURE enabled={enabled} dragAllowed={_dragAllowed} " +
            $"left={_leftMouseDown} right={_rightMouseDown} middle={_middleMouseDown}");
    }

    public void OnKey(GlfwKey key, bool down)
    {
        switch (key)
        {
            case GlfwKey.LeftShift: _leftShiftDown = down; return;
            case GlfwKey.RightShift: _rightShiftDown = down; return;
            case GlfwKey.LeftControl: _leftControlDown = down; return;
            case GlfwKey.RightControl: _rightControlDown = down; return;
            case GlfwKey.LeftAlt: _leftAltDown = down; return;
            case GlfwKey.RightAlt: _rightAltDown = down; return;
        }

        if (_keyboardEnabled && TryMapKey(key, out CameraKey mapped))
            _keys[(int)mapped] = down;
    }

    public void OnMouseButton(GlfwMouseButton button, bool down)
    {
        switch (button)
        {
            case GlfwMouseButton.Left: _leftMouseDown = down; break;
            case GlfwMouseButton.Right: _rightMouseDown = down; break;
            case GlfwMouseButton.Middle: _middleMouseDown = down; break;
            default: return;
        }

        if (down)
            _dragAllowed = _mouseEnabled;
        else if (!_leftMouseDown && !_rightMouseDown && !_middleMouseDown)
            _dragAllowed = false;

        _hasCursor = false;

        if (button == GlfwMouseButton.Middle)
            TerrainDiagnostics.Camera(
                $"MMB {(down ? "DOWN" : "UP")} enabled={_mouseEnabled} dragAllowed={_dragAllowed} " +
                $"left={_leftMouseDown} right={_rightMouseDown} middle={_middleMouseDown} " +
                $"shift={_leftShiftDown || _rightShiftDown}");
    }

    public void OnCursor(double x, double y, CameraBindings bindings)
    {
        if (_mouseEnabled && _dragAllowed && _hasCursor)
        {
            float deltaX = (float)(x - _cursorX);
            float deltaY = (float)(y - _cursorY);

            if (IsOrbitChordDown(bindings))
            {
                _orbitDelta.X += deltaX;
                _orbitDelta.Y += deltaY;
            }
            else if (!IsMouseDown(bindings.SpeedPrimaryButton) &&
                     MatchesMouseChord(bindings.PanButton, bindings.PanModifier))
            {
                _panDelta.X += deltaX;
                _panDelta.Y += deltaY;
            }
        }

        _cursorX = x;
        _cursorY = y;
        _hasCursor = true;
    }

    public void OnScroll(float steps, CameraBindings bindings)
    {
        if (!_mouseEnabled || !float.IsFinite(steps))
            return;

        if (IsMouseDown(bindings.SpeedPrimaryButton))
            _speedSteps += steps;
        else
            _zoomSteps += steps;
    }

    public bool IsCameraDragging(CameraBindings bindings) =>
        _mouseEnabled &&
        (IsOrbitChordDown(bindings) ||
         MatchesMouseChord(bindings.PanButton, bindings.PanModifier));

    public CameraInput Consume(CameraBindings bindings, float viewportHeight, bool autoRotate)
    {
        Vector2 movement = Vector2.Zero;
        if (_keyboardEnabled)
        {
            movement.X =
                (IsKeyDown(bindings.MoveRight) ? 1f : 0f) -
                (IsKeyDown(bindings.MoveLeft) ? 1f : 0f);
            movement.Y =
                (IsKeyDown(bindings.MoveBackward) ? 1f : 0f) -
                (IsKeyDown(bindings.MoveForward) ? 1f : 0f);
        }

        var input = new CameraInput(
            movement,
            _orbitDelta,
            _panDelta,
            _zoomSteps,
            _speedSteps,
            viewportHeight,
            (_keyboardEnabled || _mouseEnabled) && autoRotate && !IsCameraDragging(bindings));

        ClearPendingInput();
        return input;
    }

    private bool IsKeyDown(CameraKey key) => _keys[(int)key];

    private bool MatchesMouseChord(CameraMouseButton button, CameraModifier modifier) =>
        IsMouseDown(button) && IsModifierDown(modifier);

    private bool IsOrbitChordDown(CameraBindings bindings) =>
        MatchesMouseChord(bindings.OrbitButton, bindings.OrbitModifier) ||
        MatchesMouseChord(bindings.OrbitSecondaryButton, bindings.OrbitSecondaryModifier);

    private bool IsMouseDown(CameraMouseButton button) => button switch
    {
        CameraMouseButton.Left => _leftMouseDown,
        CameraMouseButton.Right => _rightMouseDown,
        CameraMouseButton.Middle => _middleMouseDown,
        _ => false
    };

    private bool IsModifierDown(CameraModifier modifier) => modifier switch
    {
        CameraModifier.None => true,
        CameraModifier.Shift => _leftShiftDown || _rightShiftDown,
        CameraModifier.Control => _leftControlDown || _rightControlDown,
        CameraModifier.Alt => _leftAltDown || _rightAltDown,
        _ => false
    };

    private void ClearPendingMouseInput()
    {
        _orbitDelta = Vector2.Zero;
        _panDelta = Vector2.Zero;
        _zoomSteps = 0f;
        _speedSteps = 0f;
    }

    private void ClearPendingInput()
    {
        ClearPendingMouseInput();
    }

    public static bool TryMapKey(GlfwKey key, out CameraKey mapped)
    {
        switch (key)
        {
            case GlfwKey.A: mapped = CameraKey.A; return true;
            case GlfwKey.B: mapped = CameraKey.B; return true;
            case GlfwKey.C: mapped = CameraKey.C; return true;
            case GlfwKey.D: mapped = CameraKey.D; return true;
            case GlfwKey.F: mapped = CameraKey.F; return true;
            case GlfwKey.G: mapped = CameraKey.G; return true;
            case GlfwKey.H: mapped = CameraKey.H; return true;
            case GlfwKey.I: mapped = CameraKey.I; return true;
            case GlfwKey.J: mapped = CameraKey.J; return true;
            case GlfwKey.K: mapped = CameraKey.K; return true;
            case GlfwKey.L: mapped = CameraKey.L; return true;
            case GlfwKey.M: mapped = CameraKey.M; return true;
            case GlfwKey.N: mapped = CameraKey.N; return true;
            case GlfwKey.O: mapped = CameraKey.O; return true;
            case GlfwKey.P: mapped = CameraKey.P; return true;
            case GlfwKey.Q: mapped = CameraKey.Q; return true;
            case GlfwKey.R: mapped = CameraKey.R; return true;
            case GlfwKey.S: mapped = CameraKey.S; return true;
            case GlfwKey.T: mapped = CameraKey.T; return true;
            case GlfwKey.U: mapped = CameraKey.U; return true;
            case GlfwKey.V: mapped = CameraKey.V; return true;
            case GlfwKey.W: mapped = CameraKey.W; return true;
            case GlfwKey.X: mapped = CameraKey.X; return true;
            case GlfwKey.Y: mapped = CameraKey.Y; return true;
            case GlfwKey.Z: mapped = CameraKey.Z; return true;
            case GlfwKey.Number0: mapped = CameraKey.Number0; return true;
            case GlfwKey.Number1: mapped = CameraKey.Number1; return true;
            case GlfwKey.Number2: mapped = CameraKey.Number2; return true;
            case GlfwKey.Number3: mapped = CameraKey.Number3; return true;
            case GlfwKey.Number4: mapped = CameraKey.Number4; return true;
            case GlfwKey.Number5: mapped = CameraKey.Number5; return true;
            case GlfwKey.Number6: mapped = CameraKey.Number6; return true;
            case GlfwKey.Number7: mapped = CameraKey.Number7; return true;
            case GlfwKey.Number8: mapped = CameraKey.Number8; return true;
            case GlfwKey.Number9: mapped = CameraKey.Number9; return true;
            case GlfwKey.Up: mapped = CameraKey.Up; return true;
            case GlfwKey.Down: mapped = CameraKey.Down; return true;
            case GlfwKey.Left: mapped = CameraKey.Left; return true;
            case GlfwKey.Right: mapped = CameraKey.Right; return true;
            case GlfwKey.Space: mapped = CameraKey.Space; return true;
            case GlfwKey.Enter: mapped = CameraKey.Enter; return true;
            case GlfwKey.Tab: mapped = CameraKey.Tab; return true;
            case GlfwKey.Backspace: mapped = CameraKey.Backspace; return true;
            case GlfwKey.Insert: mapped = CameraKey.Insert; return true;
            case GlfwKey.Delete: mapped = CameraKey.Delete; return true;
            case GlfwKey.Home: mapped = CameraKey.Home; return true;
            case GlfwKey.End: mapped = CameraKey.End; return true;
            case GlfwKey.PageUp: mapped = CameraKey.PageUp; return true;
            case GlfwKey.PageDown: mapped = CameraKey.PageDown; return true;
            case GlfwKey.F3: mapped = CameraKey.F3; return true;
            case GlfwKey.F4: mapped = CameraKey.F4; return true;
            case GlfwKey.F5: mapped = CameraKey.F5; return true;
            case GlfwKey.F6: mapped = CameraKey.F6; return true;
            case GlfwKey.F7: mapped = CameraKey.F7; return true;
            case GlfwKey.F8: mapped = CameraKey.F8; return true;
            case GlfwKey.F9: mapped = CameraKey.F9; return true;
            case GlfwKey.F10: mapped = CameraKey.F10; return true;
            case GlfwKey.F11: mapped = CameraKey.F11; return true;
            case GlfwKey.F12: mapped = CameraKey.F12; return true;
            default:
                mapped = default;
                return false;
        }
    }
}
