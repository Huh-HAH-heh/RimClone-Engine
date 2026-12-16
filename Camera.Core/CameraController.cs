using System.Numerics;

namespace RimClone.Camera.Core;

/// <summary>
/// Engine-independent orbit camera. It consumes semantic input and owns all
/// camera motion, acceleration, limits and damping. It has no window or GPU API.
/// </summary>
public sealed class CameraController
{
    private CameraState _state;
    private CameraState _target;
    private float _yawVelocity;
    private float _pitchVelocity;
    private float _distanceVelocity;
    private Vector3 _targetVelocity;

    public CameraState State => _state;

    public CameraState Target
    {
        get => _target;
        set => _target = Clamp(value);
    }

    public float MoveSpeed { get; set; } = 60f;

    public float MinPitch { get; set; } = 0.35f;
    public float MaxPitch { get; set; } = 1.48f;
    public float MinDistance { get; set; } = 18f;
    public float MaxDistance { get; set; } = 9000f;

    public Vector3 MinTarget { get; set; } = new(-1_000_000f);
    public Vector3 MaxTarget { get; set; } = new(1_000_000f);

    public float OrbitYawSensitivity { get; set; } = 0.003f;
    public float OrbitPitchSensitivity { get; set; } = 0.0025f;
    public float ZoomFactorPerStep { get; set; } = 0.88f;
    public float SpeedFactorPerStep { get; set; } = 1.20f;
    public float AutoRotateSpeed { get; set; } = 0.10f;

    public float YawSmoothTime { get; set; } = 0.16f;
    public float PitchSmoothTime { get; set; } = 0.24f;
    public float PanSmoothTime { get; set; } = 0.24f;
    public float ZoomSmoothTime { get; set; } = 0.20f;

    public CameraController(CameraState initialState)
    {
        _state = initialState;
        _target = initialState;
        _state = Clamp(_state);
        _target = _state;
    }

    public void SetImmediate(CameraState state)
    {
        _state = Clamp(state);
        _target = _state;
        _yawVelocity = 0f;
        _pitchVelocity = 0f;
        _distanceVelocity = 0f;
        _targetVelocity = Vector3.Zero;
    }

    public void Update(in CameraInput input, float deltaTime)
    {
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f)
            return;

        float dt = Math.Clamp(deltaTime, 0f, 0.1f);
        CameraState target = _target;

        Vector2 movement = input.Movement;
        if (movement.LengthSquared() > 1f)
            movement = Vector2.Normalize(movement);

        if (movement != Vector2.Zero)
        {
            Vector3 right = new(MathF.Cos(target.Yaw), 0f, MathF.Sin(target.Yaw));
            Vector3 screenUp = new(MathF.Sin(target.Yaw), 0f, -MathF.Cos(target.Yaw));
            target = target with
            {
                // Input Y is negative for W/forward. Keep keyboard travel
                // independent from the screen-up vector used by mouse panning.
                Target = target.Target +
                         (right * movement.X - screenUp * movement.Y) *
                         (Math.Clamp(MoveSpeed, 1f, 2000f) * dt)
            };
        }

        if (input.OrbitDeltaPixels != Vector2.Zero)
        {
            target = target with
            {
                Yaw = MathF.IEEERemainder(
                    target.Yaw + input.OrbitDeltaPixels.X * OrbitYawSensitivity,
                    MathF.Tau),
                Pitch = target.Pitch + input.OrbitDeltaPixels.Y * OrbitPitchSensitivity
            };
        }

        if (input.PanDeltaPixels != Vector2.Zero && input.ViewportHeight > 0f)
        {
            float worldPerPixel = 2f * target.Distance / (2.25f * input.ViewportHeight);
            Vector3 right = new(MathF.Cos(target.Yaw), 0f, MathF.Sin(target.Yaw));
            Vector3 screenUp = new(MathF.Sin(target.Yaw), 0f, -MathF.Cos(target.Yaw));
            float pitchFactor = Math.Max(0.35f, MathF.Sin(target.Pitch));

            target = target with
            {
                Target = target.Target -
                         right * (input.PanDeltaPixels.X * worldPerPixel) +
                         screenUp * (input.PanDeltaPixels.Y * worldPerPixel / pitchFactor)
            };
        }

        if (float.IsFinite(input.ZoomSteps) && input.ZoomSteps != 0f)
        {
            target = target with
            {
                Distance = target.Distance *
                           MathF.Pow(ZoomFactorPerStep, input.ZoomSteps)
            };
        }

        if (float.IsFinite(input.SpeedSteps) && input.SpeedSteps != 0f)
        {
            MoveSpeed = Math.Clamp(
                MoveSpeed * MathF.Pow(SpeedFactorPerStep, input.SpeedSteps),
                1f,
                2000f);
        }

        if (input.AutoRotate)
        {
            target = target with
            {
                Yaw = MathF.IEEERemainder(
                    target.Yaw + AutoRotateSpeed * dt,
                    MathF.Tau)
            };
        }

        _target = Clamp(target);

        _state = new CameraState(
            SmoothDampAngle(_state.Yaw, _target.Yaw, ref _yawVelocity, YawSmoothTime, dt),
            SmoothDamp(_state.Pitch, _target.Pitch, ref _pitchVelocity, PitchSmoothTime, dt),
            SmoothDamp(_state.Distance, _target.Distance, ref _distanceVelocity, ZoomSmoothTime, dt),
            SmoothDamp(_state.Target, _target.Target, ref _targetVelocity, PanSmoothTime, dt));
    }

    private CameraState Clamp(CameraState state)
    {
        return state with
        {
            Pitch = Math.Clamp(state.Pitch, MinPitch, MaxPitch),
            Distance = Math.Clamp(state.Distance, MinDistance, MaxDistance),
            Target = Vector3.Clamp(state.Target, MinTarget, MaxTarget)
        };
    }

    private static float SmoothDampAngle(
        float current,
        float target,
        ref float velocity,
        float smoothTime,
        float deltaTime)
    {
        float shortestDelta = MathF.IEEERemainder(target - current, MathF.Tau);
        float result = SmoothDamp(
            current,
            current + shortestDelta,
            ref velocity,
            smoothTime,
            deltaTime);
        return MathF.IEEERemainder(result, MathF.Tau);
    }

    private static float SmoothDamp(
        float current,
        float target,
        ref float velocity,
        float smoothTime,
        float deltaTime)
    {
        float omega = 2f / Math.Max(0.0001f, smoothTime);
        float x = omega * deltaTime;
        float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        float change = current - target;
        float temp = (velocity + omega * change) * deltaTime;

        velocity = (velocity - omega * temp) * decay;
        float result = target + (change + temp) * decay;

        if ((target > current && result > target) ||
            (target < current && result < target))
        {
            result = target;
            velocity = 0f;
        }

        return result;
    }

    private static Vector3 SmoothDamp(
        Vector3 current,
        Vector3 target,
        ref Vector3 velocity,
        float smoothTime,
        float deltaTime)
    {
        float omega = 2f / Math.Max(0.0001f, smoothTime);
        float x = omega * deltaTime;
        float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
        Vector3 change = current - target;
        Vector3 temp = (velocity + omega * change) * deltaTime;

        velocity = (velocity - omega * temp) * decay;
        Vector3 result = target + (change + temp) * decay;

        if (Vector3.Dot(target - current, result - target) > 0f)
        {
            result = target;
            velocity = Vector3.Zero;
        }

        return result;
    }
}
