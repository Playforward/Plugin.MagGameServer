using System.Numerics;
using Plugin.MagGameServer.Protocol;

namespace Plugin.MagGameServer.Battle;

/// <summary>
/// Conversions between MAG's space and the bot brain's.
/// <para>MAG: Y is up, the ground plane is X, Z. The brain: z is up, the
/// ground plane is x, y, with x = MAG X and y = MAG Z.</para>
/// <para>Yaw. MAG's character yaw is 1024ths of a turn, 0 facing +Z and
/// growing toward +X: read from 17,174 logged position steps of sprinting
/// players (2026-11-03 on), whose direction of travel atan2(dz, dx) plus
/// the yaw came to 89.3 degrees with a concentration of 0.94 [live data].
/// The brain's yaw is atan2(y, x), so brain = 90 degrees - MAG.</para>
/// <para>Pitch. The byte is 128 for level and <see cref="CharacterSpawn.PitchStep"/>
/// radians a step. That more is up is a [guess]: nothing recorded tells
/// the two apart.</para>
/// </summary>
public static class BotMath
{
    public static Vector3 ToBrain(Vector3 mag) => new(mag.X, mag.Z, mag.Y);

    public static Vector3 ToMag(Vector2 ground, float height) => new(ground.X, height, ground.Y);

    /// <summary>The brain's yaw (radians, 0 along +x, counter-clockwise) for a MAG yaw field.</summary>
    public static float BrainYaw(ushort magYaw) => Wrap(MathF.PI / 2 - magYaw * (2 * MathF.PI / CharacterSpawn.YawSteps));

    /// <summary>The MAG yaw field for a brain yaw.</summary>
    public static ushort MagYaw(float brainYaw)
    {
        int steps = (int)MathF.Round((MathF.PI / 2 - brainYaw) / (2 * MathF.PI) * CharacterSpawn.YawSteps) % CharacterSpawn.YawSteps;
        return (ushort)(steps < 0 ? steps + CharacterSpawn.YawSteps : steps);
    }

    public static float BrainPitch(byte magPitch) => (magPitch - 128) * CharacterSpawn.PitchStep;

    public static byte MagPitch(float brainPitch) => (byte)Math.Clamp(MathF.Round(128 + brainPitch / CharacterSpawn.PitchStep), 0, 255);

    public static float Wrap(float angle)
    {
        while (angle > MathF.PI)
            angle -= 2 * MathF.PI;
        while (angle < -MathF.PI)
            angle += 2 * MathF.PI;
        return angle;
    }

    /// <summary>Turn rate, as a share of the fastest, for a stick deflection: nothing inside the dead zone, then a curve.</summary>
    public static float StickCurve(float stick, float deadzone, float exponent)
    {
        float a = MathF.Abs(stick);
        if (a <= deadzone)
            return 0;
        return MathF.Sign(stick) * MathF.Pow(MathF.Min(1f, (a - deadzone) / (1f - deadzone)), exponent);
    }
}
