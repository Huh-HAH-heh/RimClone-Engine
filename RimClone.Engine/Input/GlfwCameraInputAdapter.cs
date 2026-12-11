using System.Numerics;

using Brutal.GlfwApi;
using RimClone.Camera.Core;
using CameraMouseButton = RimClone.Camera.Core.CameraMouseButton;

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

    private bool _enabled = true;
    private bool _dragAllowed;
    private bool _hasCursor;
    private double _cursorX;
    private double _cursorY;

    private Vector2 _orbitDelta;
    private Vector2 _panDelta;
    private float _zoomSteps;
    private float _speedSteps;

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
        {
            _dragAllowed = false;
            _hasCursor = false;
            ClearPendingInput();
        }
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

        if (TryMapKey(key, out CameraKey mapped))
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
            _dragAllowed = _enabled;
        else if (!_leftMouseDown && !_rightMouseDown && !_middleMouseDown)
            _dragAllowed = false;

        _hasCursor = false;
    }

    public void OnCursor(double x, double y, CameraBindings bindings)
    {
        if (_enabled && _dragAllowed && _hasCursor)
        {
            float deltaX = (float)(x - _cursorX);
            float deltaY = (float)(y - _cursorY);

            if (MatchesMouseChord(bindings.OrbitButton, bindings.OrbitModifier))
            {
                _orbitDelta.X += deltaX;
                _orbitDelta.Y += deltaY;
            }
            else if (!IsSpeedChordDown(bindings) &&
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
        if (!_enabled || !float.IsFinite(steps))
            return;

        if (IsSpeedChordDown(bindings))
            _speedSteps += steps;
        else
            _zoomSteps += steps;
    }

    public bool IsCameraDragging(CameraBindings bindings) =>
        _enabled &&
        (MatchesMouseChord(bindings.OrbitButton, bindings.OrbitModifier) ||
         MatchesMouseChord(bindings.PanButton, bindings.PanModifier));

    public CameraInput Consume(CameraBindings bindings, float viewportHeight, bool autoRotate)
    {
        Vector2 movement = Vector2.Zero;
        if (_enabled)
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
            _enabled && autoRotate && !IsCameraDragging(bindings));

        ClearPendingInput();
        return input;
    }

    private bool IsKeyDown(CameraKey key) => _keys[(int)key];

    private bool MatchesMouseChord(CameraMouseButton button, CameraModifier modifier) =>
        IsMouseDown(button) && IsModifierDown(modifier);

    private bool IsSpeedChordDown(CameraBindings bindings) =>
        IsMouseDown(bindings.SpeedPrimaryButton) &&
        IsMouseDown(bindings.SpeedSecondaryButton);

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

    private void ClearPendingInput()
    {
        _orbitDelta = Vector2.Zero;
        _panDelta = Vector2.Zero;
        _zoomSteps = 0f;
        _speedSteps = 0f;
    }

    private static bool TryMapKey(GlfwKey key, out CameraKey mapped)
    {
        switch (key)
        {
            case GlfwKey.W: mapped = CameraKey.W; return true;
            case GlfwKey.A: mapped = CameraKey.A; return true;
            case GlfwKey.S: mapped = CameraKey.S; return true;
            case GlfwKey.D: mapped = CameraKey.D; return true;
            case GlfwKey.Up: mapped = CameraKey.Up; return true;
            case GlfwKey.Down: mapped = CameraKey.Down; return true;
            case GlfwKey.Left: mapped = CameraKey.Left; return true;
            case GlfwKey.Right: mapped = CameraKey.Right; return true;
            default:
                mapped = default;
                return false;
        }
    }
}
