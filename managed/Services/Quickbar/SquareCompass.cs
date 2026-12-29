using System;

namespace CX.Services.Quickbar;

/// <summary>The square compass's face, engine-free: the four letters, and a dot between each two, on a ring squared off to the box
/// they turn in, and the word for where the camera looks. Headings are radians clockwise from north; what it looks at is
/// straight up, as on the game's own compass.</summary>
internal static class SquareCompass
{
    /// <summary>The eight winds clockwise from north, the marks of the ring: the even ones are its letters.</summary>
    public static readonly string[] Winds = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
    public const int Marks = 8;
    private const float Step = MathF.Tau / Marks;
    /// <summary>The ring is |x/a|^n + |y/b|^n = 1: an ellipse at 2, squarer the higher.</summary>
    private const float Squareness = 6f;
    /// <summary>How far past the middle between two winds the word changes: a heading that trembles there does not flicker it.</summary>
    private const float Linger = 2f * MathF.PI / 180f;

    /// <summary>Where mark <paramref name="i"/> stands, px from the box's middle, y down, on a ring <paramref name="halfW"/> by
    /// <paramref name="halfH"/> (both above 0), with the camera looking along <paramref name="heading"/>.</summary>
    public static void Mark(int i, float heading, float halfW, float halfH, out float x, out float y)
    {
        float a = i * Step - heading, across = MathF.Sin(a), down = -MathF.Cos(a);
        float t = MathF.Pow(MathF.Pow(MathF.Abs(across / halfW), Squareness) + MathF.Pow(MathF.Abs(down / halfH), Squareness), -1f / Squareness);
        x = across * t; y = down * t;
    }

    /// <summary>The wind nearest <paramref name="heading"/>; <paramref name="was"/>, the last answer (-1 none), a little past its own edge.</summary>
    public static int WindOf(float heading, int was = -1)
    {
        if (was >= 0)
        {
            float off = heading - was * Step;
            if (MathF.Abs(off - MathF.Tau * MathF.Round(off / MathF.Tau)) <= Step / 2f + Linger) return was;
        }
        return (int)MathF.Round(heading / Step) & (Marks - 1);
    }

    /// <summary>A heading in degrees, 0 up to 360.</summary>
    public static float Degrees(float heading)
    {
        float d = heading * 180f / MathF.PI % 360f;
        if (d < 0f) d += 360f;
        return d < 360f ? d : 0f;
    }
}
