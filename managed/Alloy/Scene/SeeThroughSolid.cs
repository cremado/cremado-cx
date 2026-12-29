using System;
using System.Diagnostics;
using CX.Alloy.Db;
using CX.Engine;
using CX.Services.Camera;

namespace CX.Alloy;

/// <summary><c>alloy.seethrough</c> off: a creature the game's fade machine holds half see-through
/// (<see cref="Unseen.EngineAlpha"/>, as for one the player character hears but does not see) draws solid, and its fades
/// into and out of that half stay smooth. The player's own creature keeps the game's look, so hiding still shows on it.
/// The cases: <see cref="Step"/>.</summary>
internal static unsafe partial class SeeThroughSolid
{
    /// <summary>The game's fade rate in alpha per second: <c>FadeObject</c> steps the alpha by <c>dt_ms / 2000</c>.</summary>
    internal const float FadeRate = 0.5f;

    /// <summary>How close to <see cref="Unseen.EngineAlpha"/> an alpha reads as the game's half.</summary>
    internal const float HalfEps = 1e-4f;

    /// <summary>The longest gap one call's step covers, in seconds: past a pause the ease goes on from where it was,
    /// never jumping to solid.</summary>
    internal const float MaxStepSeconds = 0.1f;

    /// <summary>One creature's record: the alpha the game last sent it, whether it has been at the half since it was last
    /// whole, the clock of that call, and the handle the record belongs to (a recycled slot starts fresh).</summary>
    internal struct Track
    {
        internal float In;
        internal bool Half;
        internal long At;
        internal uint Of;
    }

    private static readonly Track[] _tracks = new Track[SceneDb.MaxObjects];

    /// <summary>The alpha <paramref name="id"/>'s colour shift writes in place of the game's <paramref name="alpha"/>.</summary>
    internal static float Alpha(DbId id, nint shell, float alpha)
    {
        ref Track t = ref _tracks[id.Index];
        // a record the game never sent an alpha starts from what it drew, so a first fall toward the half reads as one
        if (t.Of != id.Value) t = new Track { In = alpha > Unseen.EngineAlpha ? SceneDb.ObjTint[id.Index].W : alpha, Of = id.Value };
        long now = Stopwatch.GetTimestamp();
        float seconds = t.At == 0 ? 0f : MathF.Min(MaxStepSeconds, (float)((now - t.At) / (double)Stopwatch.Frequency));
        t.At = now;
        nint obj = Taken(id, shell, alpha);
        bool fadingOut = obj != 0 && new CNWCObject(obj).FadeTarget == 0;
        return Step(ref t, alpha, obj != 0, fadingOut, SceneDb.ObjTint[id.Index].W, seconds);
    }

    /// <summary>The game object of a creature whose see-through this takes over, or 0: the switch is on, the alpha is
    /// whole or gone, the record is no creature's body, or it is the player's own.</summary>
    private static nint Taken(DbId id, nint shell, float alpha)
    {
        if (Renderer.SeeThrough.V || alpha <= 0f || alpha >= 1f || shell == 0) return 0;
        if ((SceneDb.ObjFlags[id.Index] & ObjFlag.Creature) == 0) return 0;
        nint obj = new Gob(shell).ExternalData;
        return obj == 0 || obj == CameraService.PlayerCreature() ? 0 : obj;
    }

    /// <summary>One call's alpha off the record: held at the half, or falling toward it while fading in, draws solid; after
    /// the half, rising to whole stays solid and a fade out runs down from solid; a fade in that lands on the half goes on
    /// to solid at <see cref="FadeRate"/>. Any other alpha is the game's. <paramref name="drawn"/> is what it drew last.</summary>
    internal static float Step(ref Track t, float alpha, bool taken, bool fadingOut, float drawn, float seconds)
    {
        float before = t.In;
        t.In = alpha;
        if (!taken) { t.Half = false; return alpha; }
        if (!fadingOut && (MathF.Abs(alpha - Unseen.EngineAlpha) <= HalfEps || alpha < before)) t.Half = true;
        if (!t.Half) return alpha;
        float solid = MathF.Min(1f, alpha / Unseen.EngineAlpha);
        return MathF.Min(solid, drawn + FadeRate * seconds);
    }
}
