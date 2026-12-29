using System;
using System.Numerics;

namespace CX.Alloy.Db;

/// <summary>The game's own overhead bubbles (speech, and the hover and name plate the same panel shows) eased between the
/// places the engine puts them. The engine snaps a bubble's anchor to whole pixels before the UI scale and moves it at
/// its own pace, so at a UI scale above 1 the bubble jumps a few pixels at a time while the world turns smoothly.
/// With the game's text-only bubbles the words have no panel: they are texts of the one in-game layer, each eased by itself.</summary>
internal static partial class BubbleGlide
{
    // #497 (12-22): at UI scale 2.4 the steps run 3, 2, 2, 3 px at 4K, held up to 14 frames, and in a fast
    // slide a 21-33 px jump every fourth frame. Each frame is drawn crisp (the font is point-sampled at whole
    // pixels); the jumps are what an eye following the bubble sums into a smear. The glide spreads each jump over
    // the frames the old place was held (at most MaxEaseFrames), in whole pixels, and lands exactly on the game's
    // place, so a bubble at rest draws where it always did.

    /// <summary>The most frames one jump is spread over: about 33 ms at 120 fps, the lag the glide may add.</summary>
    internal const int MaxEaseFrames = 4;
    /// <summary>A bubble not drawn for this long starts over where the game puts it.</summary>
    internal const uint GapMs = 250;
    /// <summary>A move larger than this share of the view's height is a new place, taken at once.</summary>
    internal const float JumpShare = 0.25f;
    /// <summary>Moves of the game's place this small are float noise, not a move.</summary>
    internal const float Still = 1f / 64f;

    /// <summary>One bubble's ease: where the current one runs from and to, the frame it began and its length.</summary>
    internal struct Glide
    {
        public bool Live;
        public Vector2 From, To;
        public int Start, Span, Last;
        public uint SeenMs;
    }

    /// <summary>Texts of the in-game layer whose glides are kept at once; past them the one longest unseen gives way.</summary>
    internal const int MaxWords = 64;

    /// <summary>Per GUI scene index, the glide and the scene handle it belongs to, and the in-game layer's by text.</summary>
    internal sealed class GlideTable
    {
        public readonly Glide[] G = new Glide[SceneDb.MaxScenes];
        public readonly uint[] Id = new uint[SceneDb.MaxScenes];
        public readonly Glide[] Words = new Glide[MaxWords];
        public readonly uint[] WordId = new uint[MaxWords];
        public int Frame;
        public long Draws, Eased;
    }

    private static readonly GlideTable _t = new();

    /// <summary>Once a frame, from <see cref="DbGui.NewFrame"/>: the clock every glide counts in.</summary>
    internal static void NewFrame() => _t.Frame++;

    /// <summary>Is this the scene of one of the game's own bubbles (<c>sceneGUI_PNL_BUBBLE&lt;w&gt;_&lt;h&gt;</c>),
    /// case-insensitive as the engine's own scene-name tests are? The tooltip shares the prefix; the caller excludes it.</summary>
    internal static bool IsBubble(ReadOnlySpan<byte> name)
    {
        ReadOnlySpan<byte> want = "scenegui_pnl_bubble"u8;
        if (name.Length < want.Length) return false;
        for (int i = 0; i < want.Length; i++)
        {
            byte x = name[i];
            if (x >= 'A' && x <= 'Z') x += 32;
            if (x != want[i]) return false;
        }
        return true;
    }

    /// <summary>Is this the layer the game's text-only speech and its floating texts are drawn in?</summary>
    internal static bool IsWords(ReadOnlySpan<byte> name) => name.SequenceEqual("sceneGUI_InGame"u8);

    /// <summary>Advance <paramref name="g"/> to the game's place <paramref name="at"/> (pixels) in frame
    /// <paramref name="frame"/>, and return the whole-pixel offset to draw at from that place. Zero at rest.</summary>
    internal static Vector2 Step(ref Glide g, Vector2 at, int frame, uint nowMs, float jumpPx)
    {
        Vector2 d = at - g.To;
        if (!g.Live || nowMs - g.SeenMs > GapMs || MathF.Abs(d.X) > jumpPx || MathF.Abs(d.Y) > jumpPx)
        {
            g = new Glide { Live = true, From = at, To = at, Start = frame, Span = 1, Last = frame, SeenMs = nowMs };
            return Vector2.Zero;
        }
        if (MathF.Abs(d.X) > Still || MathF.Abs(d.Y) > Still)
        {
            // the new ease starts from where this frame would have drawn, so a jump landing mid-ease does not snap
            Vector2 cur = Eased(in g, frame);
            g.Span = Math.Clamp(frame - g.Last, 1, MaxEaseFrames);
            g.From = cur; g.To = at; g.Start = frame; g.Last = frame;
        }
        g.SeenMs = nowMs;
        Vector2 o = Eased(in g, frame) - at;
        return new Vector2(MathF.Floor(o.X + 0.5f), MathF.Floor(o.Y + 0.5f));
    }

    /// <summary>Where the ease stands this frame: it counts the frame it began in, so a game that moves the bubble
    /// every frame is drawn where the game put it, with no lag.</summary>
    private static Vector2 Eased(in Glide g, int frame)
    {
        float f = Math.Clamp((frame - g.Start + 1) / (float)Math.Max(g.Span, 1), 0f, 1f);
        return g.From + (g.To - g.From) * f;
    }

    /// <summary><paramref name="viewProj"/> moved by <paramref name="px"/> whole pixels of a
    /// <paramref name="w"/> x <paramref name="h"/> view, in the same y-up pixel space <see cref="TextQuads.SnapOrtho"/>
    /// reads. Only an ortho view (w = 1) moves; any other is returned as it came.</summary>
    internal static Matrix4x4 Shift(in Matrix4x4 viewProj, Vector2 px, int w, int h)
    {
        if (px == Vector2.Zero || w <= 0 || h <= 0) return viewProj;
        if (viewProj.M14 != 0f || viewProj.M24 != 0f || viewProj.M34 != 0f || MathF.Abs(viewProj.M44 - 1f) >= 1e-5f)
            return viewProj;
        return viewProj * Matrix4x4.CreateTranslation(2f * px.X / w, 2f * px.Y / h, 0f);
    }

    /// <summary>The draw transform for bubble scene <paramref name="scene"/> this frame: <paramref name="viewProj"/>
    /// moved by the glide of the point <paramref name="anchor"/> (a member's world position). Off, it comes back as
    /// it was and the scene's glide is forgotten.</summary>
    internal static Matrix4x4 Follow(DbId scene, Vector3 anchor, in RenderSnapshot.ViewRec v, in Matrix4x4 viewProj,
                                     uint nowMs, bool on)
    {
        int s = scene.Index;
        if ((uint)s >= SceneDb.MaxScenes) return viewProj;
        GlideTable t = _t;
        if (t.Id[s] != scene.Value) { t.Id[s] = scene.Value; t.G[s].Live = false; }
        return Moved(t, ref t.G[s], anchor, in v, in viewProj, nowMs, on);
    }

    /// <summary><see cref="Follow"/> for one text <paramref name="words"/> of the in-game layer (<see cref="IsWords"/>).</summary>
    internal static Matrix4x4 FollowWords(DbId words, Vector3 anchor, in RenderSnapshot.ViewRec v, in Matrix4x4 viewProj,
                                          uint nowMs, bool on)
        => FollowWords(_t, words.Value, anchor, in v, in viewProj, nowMs, on);

    internal static Matrix4x4 FollowWords(GlideTable t, uint words, Vector3 anchor, in RenderSnapshot.ViewRec v, in Matrix4x4 viewProj,
                                          uint nowMs, bool on)
    {
        int i = Array.IndexOf(t.WordId, words);
        if (i < 0)
        {
            i = 0;
            for (int k = 1; k < MaxWords && t.Words[i].Live; k++)
                if (!t.Words[k].Live || nowMs - t.Words[k].SeenMs > nowMs - t.Words[i].SeenMs) i = k;
            t.WordId[i] = words;
            t.Words[i].Live = false;
        }
        return Moved(t, ref t.Words[i], anchor, in v, in viewProj, nowMs, on);
    }

    private static Matrix4x4 Moved(GlideTable t, ref Glide g, Vector3 anchor, in RenderSnapshot.ViewRec v, in Matrix4x4 viewProj,
                                   uint nowMs, bool on)
    {
        if (!on || v.W <= 0 || v.H <= 0) { g.Live = false; return viewProj; }
        Vector4 c = Vector4.Transform(new Vector4(anchor, 1f), viewProj);
        if (!(c.W > 0f) || !float.IsFinite(c.X + c.Y + c.W)) { g.Live = false; return viewProj; }
        var at = new Vector2((c.X / c.W * 0.5f + 0.5f) * v.W, (c.Y / c.W * 0.5f + 0.5f) * v.H);
        Vector2 o = Step(ref g, at, t.Frame, nowMs, JumpShare * v.H);
        t.Draws++;
        if (o == Vector2.Zero) return viewProj;
        t.Eased++;
        return Shift(in viewProj, o, v.W, v.H);
    }

    /// <summary>The <c>/alloy</c> fragment: bubble draws and how many of them were eased.</summary>
    internal static string Note(bool on)
        => on ? $" bubbleglide: {_t.Draws} bubble draw(s), {_t.Eased} eased" : " bubbleglide: off";
}
