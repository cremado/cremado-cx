using System;
using System.Numerics;
using CX.Framework;

namespace CX.Alloy.Db;

internal static partial class BubbleGlide
{
    // #497 (12-22). The replayed rows are a bubble's measured places in a clip of play: the
    // white line registered frame by frame against its still frame, clip px x 1.5 = 4K px, one row per clip
    // frame (two game frames at 120 fps). Slow: clip frames 164-212; fast: 256-275.
    private static readonly int[] SlowRows =
    [
        207, 204, 202, 200, 197, 195, 192, 192, 190, 190, 188, 188, 185, 183, 183, 180, 180, 178,
        176, 176, 176, 176, 176, 176, 176, 173, 173, 173, 173, 173, 173, 173,
        171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 171, 168,
    ];

    private static readonly int[] FastRows =
    [
        168, 144, 144, 123, 123, 96, 96, 63, 63, 65, 32, 32, 32, 32, 32, 32, 0, 0, 0, 0,
    ];

    /// <summary>The glide's rule and its draw transform, off-device. Oracle: an ease worked out by hand, the measured
    /// places of the bubble in the clip, and a GUI point's pixel at UI scale 2.4 worked out by hand.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "BubbleGlide.SelfCheck");
        const float Jump = 516f;   // a quarter of a 2064-row view

        // 1. At rest the bubble is drawn exactly where the game puts it, fractional place and all.
        var g = new Glide();
        bool rest = true;
        for (int f = 0; f < 30; f++)
            rest &= Step(ref g, new Vector2(1234.4f, 980.8f), f, (uint)(1000 + f * 8), Jump) == Vector2.Zero;
        check.Expect(rest, "a bubble at rest is moved from the game's place");

        // 2. A game that moves the bubble every frame is followed with no lag.
        g = default;
        bool every = true;
        for (int f = 0; f < 20; f++)
            every &= Step(ref g, new Vector2(1000f, 500f + 3f * f), f, (uint)(1000 + f * 8), Jump) == Vector2.Zero;
        check.Expect(every, "a bubble the game moves every frame lags behind it");

        // 3. A 3 px jump after six held frames: spread over the four-frame cap, a quarter a frame, rounded to whole
        //    pixels (0.75, 1.5, 2.25, 3 -> 1, 2, 2, 3 px along), then where the game put it.
        g = default;
        for (int f = 0; f < 6; f++) Step(ref g, new Vector2(100f, 0f), f, (uint)(1000 + f * 8), Jump);
        int[] want = [1, 2, 2, 3, 3, 3];
        bool eased = true;
        for (int k = 0; k < want.Length; k++)
        {
            Vector2 o = Step(ref g, new Vector2(100f, 3f), 6 + k, (uint)(1048 + k * 8), Jump);
            eased &= o.X == 0f && 3f + o.Y == want[k];
        }
        check.Expect(eased, "a 3 px jump after a hold is not drawn 1, 2, 2, 3 px along over four frames");

        // 4. A move past the jump limit, and a bubble back after a quarter second unseen, are taken at once.
        g = default;
        Step(ref g, new Vector2(500f, 500f), 0, 1000, Jump);
        check.Expect(Step(ref g, new Vector2(500f, 1100f), 1, 1008, Jump) == Vector2.Zero,
                     "a move of 600 px (a new place) is eased instead of taken");
        Step(ref g, new Vector2(500f, 1100f), 2, 1016, Jump);
        check.Expect(Step(ref g, new Vector2(500f, 1103f), 3, 1316, Jump) == Vector2.Zero,
                     "a bubble unseen for 300 ms eases from where it was last drawn");

        // 5. The clip: each stretch ends exactly on the game's place, never runs against the slide, and spreads the
        //    fast slide's 21-33 px jumps to under two thirds of the largest.
        Replay(check, SlowRows, "slow drift", Jump, 0f, out int slowToday, out int slowGlide, out int slowMovesT, out int slowMovesG);
        Replay(check, FastRows, "fast slide", Jump, 2f, out int fastToday, out int fastGlide, out int fastMovesT, out int fastMovesG);
        check.Expect(slowGlide <= slowToday && slowMovesG > slowMovesT,
                     $"slow drift: the glide's largest move {slowGlide} px over {slowMovesG} frames vs the game's {slowToday} px over {slowMovesT}");
        check.Expect(fastGlide * 3 < fastToday * 2 && fastMovesG > fastMovesT,
                     $"fast slide: the glide's largest move {fastGlide} px over {fastMovesG} frames vs the game's {fastToday} px over {fastMovesT}");

        // 6. The transform: a GUI point (5, 3) in a full-screen bubble view at UI scale 2.4 (an ortho 38.4 x 20.64 units
        //    on 3840 x 2064 px, the model scaled 2.4) is pixel (1200, 720); moved (2, -3) it is (1202, 717).
        var proj = new Matrix4x4(2f / 38.4f, 0f, 0f, 0f, 0f, 2f / 20.64f, 0f, 0f, 0f, 0f, -1f, 0f, -1f, -1f, 0f, 1f);
        Matrix4x4 vp = Matrix4x4.CreateScale(2.4f, 2.4f, 1f) * proj;
        Matrix4x4 moved = Shift(in vp, new Vector2(2f, -3f), 3840, 2064);
        Vector2 p0 = Pixel(vp, new Vector3(5f, 3f, 0f), 3840, 2064), p1 = Pixel(moved, new Vector3(5f, 3f, 0f), 3840, 2064);
        check.Expect(Near(p0, new Vector2(1200f, 720f)) && Near(p1, new Vector2(1202f, 717f)),
                     $"the shift moves the GUI point (5, 3) from ({p0.X:F3}, {p0.Y:F3}) to ({p1.X:F3}, {p1.Y:F3}), not (1200, 720) to (1202, 717)");
        Matrix4x4 run = Matrix4x4.CreateTranslation(5.004f, 3.007f, 0f);
        Matrix4x4 a = TextQuads.SnapOrtho(run * vp, 3840, 2064), b = TextQuads.SnapOrtho(run * moved, 3840, 2064);
        float dx = (b.M41 - a.M41) * 0.5f * 3840f, dy = (b.M42 - a.M42) * 0.5f * 2064f;
        check.Expect(MathF.Abs(dx - 2f) < 1e-2f && MathF.Abs(dy + 3f) < 1e-2f,
                     $"a snapped text run moves ({dx:F3}, {dy:F3}) px under a (2, -3) shift: the glide broke the text's pixel grid");
        var persp = new Matrix4x4(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, -1f, -1f, 0f, 0f, -0.2f, 0f);
        check.Expect(Shift(in persp, new Vector2(2f, 2f), 3840, 2064) == persp, "a perspective view was shifted");

        // 7. Which scenes glide: the game's bubbles by name, any case, and nothing else.
        check.Expect(IsBubble("sceneGUI_PNL_BUBBLE2_100"u8) && IsBubble("SCENEGUI_pnl_bubble32_300"u8),
                     "a game bubble's scene is not taken for one");
        check.Expect(!IsBubble("sceneGUI_PNL_INV"u8) && !IsBubble("sceneGUI_PNL_BUBBL"u8) && !IsBubble(""u8),
                     "a scene that is not a bubble glides");

        // 8. The knob: alloy.bubbleglide, on, chat only, live.
        check.Expect(Renderer.BubbleGlide.Default && Renderer.BubbleGlide.Key == "alloy.bubbleglide"
                     && Renderer.BubbleGlide.Tier == Tier.ChatOnly && Renderer.BubbleGlide.Effect == Effect.Live,
                     "alloy.bubbleglide is not a live chat-only switch that defaults on");

        // 9. The words over heads without a bubble. Two of them in the view of 6: one jumps 3 px up after six still frames, the
        //    other stands, and each is drawn by its own glide. A text past the table takes the place of the one longest unseen.
        check.Expect(IsWords("sceneGUI_InGame"u8) && !IsWords("sceneGUI_InGame2"u8) && !IsWords("sceneGUI_Overlay"u8), "the in-game layer is not told by its name");
        var t = new GlideTable();
        var view = new RenderSnapshot.ViewRec { W = 3840, H = 2064 };
        Vector3 hail = new(5f, 3f, 0f), aye = new(8f, 3f, 0f), hailNext = new(5f, 3.0125f, 0f);
        for (t.Frame = 0; t.Frame < 6; t.Frame++)
            foreach ((uint id, Vector3 at) in ((uint, Vector3)[])[(7, hail), (9, aye)]) FollowWords(t, id, at, in view, in vp, (uint)(1000 + t.Frame * 8), true);
        Matrix4x4 up = FollowWords(t, 7, hailNext, in view, in vp, 1048, true), still = FollowWords(t, 9, aye, in view, in vp, 1048, true);
        Vector2 drawn = Pixel(up, hailNext, 3840, 2064);
        check.Expect(Near(drawn, new Vector2(1200f, 721f)) && still == vp, $"words that jump 3 px are drawn at ({drawn.X:F2}, {drawn.Y:F2}), not 1 px along at (1200, 721), or moved others");
        check.Expect(FollowWords(t, 7, hailNext, in view, in vp, 1048, false) == vp, "alloy.bubbleglide off moves words");
        for (uint id = 100; id < 100 + MaxWords; id++) FollowWords(t, id, aye, in view, in vp, 1056 + id, true);
        check.Expect(Array.IndexOf(t.WordId, 9u) < 0 && Array.IndexOf(t.WordId, 100u) >= 0 && Array.IndexOf(t.WordId, 99u + MaxWords) >= 0,
                     "a full table does not let the text longest unseen go");

        log.Info(check.Ok ? "BubbleGlide.SelfCheck: passed" : "BubbleGlide.SelfCheck: FAILED");
    }

    /// <summary>Replay measured places, two game frames a row, and give the largest move and the frames that moved,
    /// the game's and the glide's. The glide must come to rest on the game's place and never rise more than
    /// <paramref name="rise"/> px against the slide.</summary>
    private static void Replay(Checker check, int[] rows, string what, float jump, float rise,
                               out int todayMax, out int glideMax, out int todayMoves, out int glideMoves)
    {
        var g = new Glide();
        todayMax = glideMax = todayMoves = glideMoves = 0;
        float prevAt = rows[0], prevDrawn = rows[0];
        bool forward = true;
        int f = 0;
        foreach (int row in rows)
        {
            for (int k = 0; k < 2; k++, f++)
            {
                float drawn = row + Step(ref g, new Vector2(1280f, row), f, (uint)(5000 + f * 8), jump).Y;
                int moveT = (int)MathF.Abs(row - prevAt), moveG = (int)MathF.Abs(drawn - prevDrawn);
                if (moveT > 0) todayMoves++;
                if (moveG > 0) glideMoves++;
                todayMax = Math.Max(todayMax, moveT);
                glideMax = Math.Max(glideMax, moveG);
                forward &= drawn <= prevDrawn + rise;
                prevAt = row; prevDrawn = drawn;
            }
        }
        float restY = 1f;
        for (int k = 0; k < MaxEaseFrames; k++, f++)
            restY = Step(ref g, new Vector2(1280f, rows[^1]), f, (uint)(5000 + f * 8), jump).Y;
        check.Expect(restY == 0f, $"{what}: the glide does not come to rest on the game's place");
        check.Expect(forward, $"{what}: the glide ran against the slide");
    }

    private static Vector2 Pixel(in Matrix4x4 m, Vector3 p, int w, int h)
    {
        Vector4 c = Vector4.Transform(new Vector4(p, 1f), m);
        return new Vector2((c.X / c.W * 0.5f + 0.5f) * w, (c.Y / c.W * 0.5f + 0.5f) * h);
    }

    private static bool Near(Vector2 a, Vector2 b) => MathF.Abs(a.X - b.X) < 1e-2f && MathF.Abs(a.Y - b.Y) < 1e-2f;
}
