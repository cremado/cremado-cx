using System;
using CX.Framework;

namespace CX.Services.Quickbar;

/// <summary>Off-device: where the square compass's letters stand and what its middle says, against a compass read by hand: looking
/// east, E is at the top, N at the left and S at the right.</summary>
internal static class SquareCompassCheck
{
    [SelfCheckSuite(SuitePhase.AfterServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "SquareCompass.SelfCheck");
        const float w = 35f, h = 26f, quarter = MathF.PI / 2f;
        (float X, float Y) At(int mark, float heading) { SquareCompass.Mark(mark, heading, w, h, out float x, out float y); return (x, y); }
        static bool Near((float X, float Y) p, float x, float y) => MathF.Abs(p.X - x) < 0.01f && MathF.Abs(p.Y - y) < 0.01f;

        const int n = 0, e = 2, s = 4, west = 6;
        check.Expect(Near(At(n, 0f), 0f, -h) && Near(At(e, 0f), w, 0f) && Near(At(s, 0f), 0f, h) && Near(At(west, 0f), -w, 0f), "looking north: N at the top, E right, S at the bottom, W left");
        check.Expect(Near(At(e, quarter), 0f, -h) && Near(At(n, quarter), -w, 0f) && Near(At(s, quarter), w, 0f), "looking east: E at the top, N left, S right");
        check.Expect(Near(At(west, -quarter), 0f, -h) && Near(At(n, -quarter), w, 0f), "looking west: W at the top, N right");
        (float X, float Y) up = At(n, 0.02f);
        check.Expect(up.X < 0f && MathF.Abs(up.Y + h) < 0.1f, $"a small turn to the right slides N a little to the left along the top edge ({up.X},{up.Y})");

        // The whole way round: every mark inside the box, out at its edge, and never jumping
        bool inside = true, edge = true, smooth = true;
        (float X, float Y) was = At(n, 0f);
        for (int k = 1; k <= 1440; k++)
        {
            (float X, float Y) p = At(n, k * MathF.Tau / 1440f);
            inside &= MathF.Abs(p.X) <= w + 0.01f && MathF.Abs(p.Y) <= h + 0.01f;
            edge &= MathF.Max(MathF.Abs(p.X) / w, MathF.Abs(p.Y) / h) > 0.85f;
            smooth &= MathF.Abs(p.X - was.X) < 0.5f && MathF.Abs(p.Y - was.Y) < 0.5f;
            was = p;
        }
        check.Expect(inside && edge && smooth && Near(was, 0f, -h), $"a full turn keeps N on the box's edge, without a jump, and ends where it began (inside {inside}, edge {edge}, smooth {smooth})");

        string Word(float degrees, int before = -1) => SquareCompass.Winds[SquareCompass.WindOf(degrees * MathF.PI / 180f, before)];
        check.Expect(Word(0f) == "N" && Word(22f) == "N" && Word(23f) == "NE" && Word(90f) == "E" && Word(180f) == "S" && Word(-180f) == "S" && Word(-90f) == "W" && Word(270f) == "W" && Word(-44f) == "NW" && Word(350f) == "N",
                     "the word is the nearest wind, whichever way the heading is counted");
        check.Expect(Word(24f, 0) == "N" && Word(25f, 0) == "NE" && Word(21f, 1) == "NE" && Word(20f, 1) == "N" && Word(-24f, 0) == "N" && Word(336f, 0) == "N" && Word(200f, 0) == "S",
                     "a word holds a little past its edge, so a heading that trembles there does not flicker it");

        check.Expect(MathF.Abs(SquareCompass.Degrees(-quarter) - 270f) < 0.001f && SquareCompass.Degrees(0f) == 0f && MathF.Abs(SquareCompass.Degrees(quarter) - 90f) < 0.001f
                     && SquareCompass.Degrees(-1e-9f) is >= 0f and < 360f && SquareCompass.Degrees(MathF.Tau) < 360f, "degrees run from 0 up to 360");
        if (check.Ok) log.Info("SquareCompass.SelfCheck: passed");
    }
}
