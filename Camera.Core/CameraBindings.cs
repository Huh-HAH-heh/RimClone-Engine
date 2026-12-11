namespace RimClone.Camera.Core;

public enum CameraKey : byte
{
    W,
    A,
    S,
    D,
    Up,
    Down,
    Left,
    Right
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

    public CameraMouseButton OrbitButton { get; set; } = CameraMouseButton.Middle;
    public CameraModifier OrbitModifier { get; set; } = CameraModifier.Shift;

    public CameraMouseButton PanButton { get; set; } = CameraMouseButton.Middle;
    public CameraModifier PanModifier { get; set; } = CameraModifier.None;

    public CameraMouseButton SpeedPrimaryButton { get; set; } = CameraMouseButton.Right;
    public CameraMouseButton SpeedSecondaryButton { get; set; } = CameraMouseButton.Middle;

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
        if (!Enum.IsDefined(PanButton))
            PanButton = CameraMouseButton.Middle;
        if (!Enum.IsDefined(SpeedPrimaryButton))
            SpeedPrimaryButton = CameraMouseButton.Right;
        if (!Enum.IsDefined(SpeedSecondaryButton))
            SpeedSecondaryButton = CameraMouseButton.Middle;
        if (!Enum.IsDefined(OrbitModifier))
            OrbitModifier = CameraModifier.Shift;
        if (!Enum.IsDefined(PanModifier))
            PanModifier = CameraModifier.None;

        if (SpeedPrimaryButton == SpeedSecondaryButton)
        {
            SpeedPrimaryButton = CameraMouseButton.Right;
            SpeedSecondaryButton = CameraMouseButton.Middle;
        }

        if (OrbitButton == PanButton && OrbitModifier == PanModifier)
            PanModifier = OrbitModifier == CameraModifier.None
                ? CameraModifier.Shift
                : CameraModifier.None;
    }

    public static CameraBindings CreateDefault() => new();
}
