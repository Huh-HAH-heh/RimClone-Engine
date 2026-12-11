namespace RimClone.Camera.Core;

public enum CameraKey : byte
{
    A, B, C, D, F, G, H, I, J, K, L, M,
    N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    Number0, Number1, Number2, Number3, Number4,
    Number5, Number6, Number7, Number8, Number9,
    Up, Down, Left, Right,
    Space, Enter, Tab, Backspace, Insert, Delete,
    Home, End, PageUp, PageDown,
    F3, F4, F5, F6, F7, F8, F9, F10, F11, F12
}

public enum CameraMouseButton : byte
{
    Left,
    Right,
    Middle
}

public enum CameraModifier : byte
{
    None,
    Shift,
    Control,
    Alt
}

public sealed class CameraBindings
{
    public CameraKey MoveForward { get; set; } = CameraKey.W;
    public CameraKey MoveBackward { get; set; } = CameraKey.S;
    public CameraKey MoveLeft { get; set; } = CameraKey.A;
    public CameraKey MoveRight { get; set; } = CameraKey.D;

    public CameraMouseButton OrbitButton { get; set; } = CameraMouseButton.Right;
    public CameraModifier OrbitModifier { get; set; } = CameraModifier.Shift;

    public CameraMouseButton OrbitSecondaryButton { get; set; } = CameraMouseButton.Middle;
    public CameraModifier OrbitSecondaryModifier { get; set; } = CameraModifier.Shift;

    public CameraMouseButton PanButton { get; set; } = CameraMouseButton.Middle;
    public CameraModifier PanModifier { get; set; } = CameraModifier.None;

    // The wheel changes speed while this button is held; otherwise it zooms.
    public CameraMouseButton SpeedPrimaryButton { get; set; } = CameraMouseButton.Right;

    public void Normalize()
    {
        if (!Enum.IsDefined(MoveForward) ||
            !Enum.IsDefined(MoveBackward) ||
            !Enum.IsDefined(MoveLeft) ||
            !Enum.IsDefined(MoveRight) ||
            MoveForward == MoveBackward ||
            MoveForward == MoveLeft ||
            MoveForward == MoveRight ||
            MoveBackward == MoveLeft ||
            MoveBackward == MoveRight ||
            MoveLeft == MoveRight)
        {
            MoveForward = CameraKey.W;
            MoveBackward = CameraKey.S;
            MoveLeft = CameraKey.A;
            MoveRight = CameraKey.D;
        }

        if (!Enum.IsDefined(OrbitButton))
            OrbitButton = CameraMouseButton.Middle;
        if (!Enum.IsDefined(OrbitSecondaryButton))
            OrbitSecondaryButton = CameraMouseButton.Middle;
        if (!Enum.IsDefined(PanButton))
            PanButton = CameraMouseButton.Middle;
        if (!Enum.IsDefined(SpeedPrimaryButton))
            SpeedPrimaryButton = CameraMouseButton.Right;
        if (!Enum.IsDefined(OrbitModifier))
            OrbitModifier = CameraModifier.Shift;
        if (!Enum.IsDefined(OrbitSecondaryModifier))
            OrbitSecondaryModifier = CameraModifier.Shift;
        if (!Enum.IsDefined(PanModifier))
            PanModifier = CameraModifier.None;

        if (OrbitButton == OrbitSecondaryButton &&
            OrbitModifier == OrbitSecondaryModifier)
        {
            OrbitSecondaryButton = OrbitButton == CameraMouseButton.Middle
                ? CameraMouseButton.Right
                : CameraMouseButton.Middle;
        }

        if ((OrbitButton == PanButton && OrbitModifier == PanModifier) ||
            (OrbitSecondaryButton == PanButton && OrbitSecondaryModifier == PanModifier))
        {
            PanModifier = CameraModifier.None;
            if ((OrbitButton == PanButton && OrbitModifier == PanModifier) ||
                (OrbitSecondaryButton == PanButton && OrbitSecondaryModifier == PanModifier))
            {
                PanModifier = CameraModifier.Shift;
            }
        }
    }

    public static CameraBindings CreateDefault() => new();
}
