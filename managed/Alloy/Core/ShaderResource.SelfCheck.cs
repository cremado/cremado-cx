using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Where CX takes its own shaders from: the player's folders, resman's copy by where it lives, and a content copy
/// under its gate only; a copy of the built-in counts as stock. Every case reads sources of its own and is said to its own
/// record, so nothing reaches the session's. What happens to an override that does not build is Rust's
/// (<c>cx_alloy::programs::graphics</c>), and has its tests there.</summary>
internal static unsafe partial class ShaderResource
{
    /// <summary>Stand-in folders, resource chain and gate. A chain copy named in <see cref="ChainDirs"/> is one resman serves
    /// from a folder; <see cref="ChainReads"/> counts the chain's bytes fetched.</summary>
    private sealed class FixtureFiles
    {
        internal readonly Dictionary<string, byte[]> Dev = new(StringComparer.Ordinal), Own = new(StringComparer.Ordinal),
                                                     Chain = new(StringComparer.Ordinal);
        internal readonly HashSet<string> ChainDirs = new(StringComparer.Ordinal);
        internal readonly Told Said = new();
        internal bool ContentOn;
        internal int ChainReads;

        private Sources Stand() => new(
            (r, o, _) => (o == Origin.Development ? Dev : Own).GetValueOrDefault(r),
            (r, _) => { ChainReads++; return Chain.GetValueOrDefault(r); },
            r => Chain.TryGetValue(r, out byte[]? b) ? (ChainDirs.Contains(r) ? Origin.Development : Origin.Content, b.Length) : (Origin.None, -1),
            () => ContentOn);

        /// <summary>What CX takes for <paramref name="resref"/> from these files, as text; null for none.</summary>
        internal string? Take(string resref, ExtenderLog? log)
            => Served(Stand(), Said, resref, log) is { } b ? Encoding.UTF8.GetString(b) : null;
    }

    /// <summary>How many of <paramref name="heard"/> hold every one of <paramref name="parts"/>.</summary>
    private static int Lines(List<string> heard, params string[] parts)
        => heard.FindAll(l => Array.TrueForAll(parts, p => l.Contains(p, StringComparison.Ordinal))).Count;

    /// <summary>Off the device and the resource chain. Oracle: hand-written files, whose taking is known before it is asked.</summary>
    [SelfCheckSuite(SuitePhase.BeforeServices)]
    internal static void SelfCheck(ExtenderLog log)
    {
        var check = new Checker(log, "ShaderResource.SelfCheck");
        var heard = new List<string>();
        var tap = new ExtenderLog { Tap = heard.Add };

        Content(check, tap, heard);
        Order(check, tap, heard);
        Folders(check, tap, heard);
        Stock(check, tap, heard);
        Notices(check, tap);

        log.Info(check.Ok ? "ShaderResource.SelfCheck: passed (a content copy ignored once with its size and never fetched, taken under the "
                          + "knob, the silhouette look, the spell shape, the content environment and the lit hooks too; the player's folders "
                          + "first; a folder resman serves from is the player's; the folders read over a real pair, an empty file shadowing "
                          + "and one that would not open told; built-in copies and dumps stock; a program lost with his own files in "
                          + "use told on screen once)"
                          : "ShaderResource.SelfCheck: FAILED");
    }

    /// <summary>A server's, hak's or module's copy, content shaders off and on.</summary>
    private static void Content(Checker check, ExtenderLog tap, List<string> heard)
    {
        // Given a server's cx_ownlit_light in the resource chain, content shaders off
        // When CX asks for it twice
        // Then it takes neither, says so once with the copy's size, and never fetches its bytes
        const string Server = "// a server's cx_ownlit_light\n";
        var files = new FixtureFiles();
        files.Chain["cx_ownlit_light"] = Encoding.UTF8.GetBytes(Server);
        heard.Clear();
        string? first = files.Take("cx_ownlit_light", tap), second = files.Take("cx_ownlit_light", tap);
        check.Expect(first == null && second == null, "a content copy is not taken while alloy.contentshaders is off");
        check.Expect(Lines(heard, "cx_ownlit_light.shd", "IGNORED", $"({Server.Length} bytes)") == 1,
                     $"...and it is said once, with its size ({Lines(heard, "IGNORED")} line(s))");
        check.Expect(files.ChainReads == 0, $"...and its bytes are never fetched, its size read off resman's lookup ({files.ChainReads} reads)");

        // Given the same copy with content shaders on
        // When CX asks for it
        // Then it is taken, and named as content's
        files.ContentOn = true;
        heard.Clear();
        check.Expect(files.Take("cx_ownlit_light", tap) == Server
                     && Lines(heard, "cx_ownlit_light.shd is content's, taken from a hak, NWSync or the module") == 1,
                     "with alloy.contentshaders on, a content copy is taken, and named as content's");

        // Given a server's silhouette look, spell shape, content environment and lit hooks
        // When CX asks for them with content shaders off, then on
        // Then they obey the switch as every other cx_* name does: ignored (said once each, never fetched), then taken
        var pub = new FixtureFiles();
        string[] five = ["cx_silhouette", "cx_target", "cx_content_v", "cx_content_f", LitHooks];
        foreach (string r in five) pub.Chain[r] = Encoding.UTF8.GetBytes($"// a server's {r}\n");
        heard.Clear();
        int off = Array.FindAll(five, r => pub.Take(r, tap) != null).Length;
        check.Expect(off == 0 && Lines(heard, "IGNORED") == five.Length && pub.ChainReads == 0,
                     $"a server's {string.Join(", ", five)} are ignored with alloy.contentshaders off ({off} taken)");
        pub.ContentOn = true;
        int on = Array.FindAll(five, r => pub.Take(r, tap) != null).Length;
        check.Expect(on == five.Length, $"...and taken with it on ({on} of {five.Length})");

        // Given a stage outside cx_*, a server's fslit_nm
        // When CX asks for it with content shaders off
        // Then it reads the resource chain, and nothing is said of it
        var stage = new FixtureFiles();
        stage.Chain["fslit_nm"] = Encoding.UTF8.GetBytes("// a content stage\n");
        heard.Clear();
        check.Expect(stage.Take("fslit_nm", tap) == "// a content stage\n" && heard.Count == 0,
                     "a name outside cx_* reads the resource chain as ever, content shaders off");

        // Given the ignored copy asked for quietly first
        // When it is asked for aloud
        // Then it is still said, once
        var hush = new FixtureFiles();
        hush.Chain["cx_fog"] = Encoding.UTF8.GetBytes("// a server's fog\n");
        heard.Clear();
        bool quiet = hush.Take("cx_fog", null) == null;
        check.Expect(quiet && hush.Take("cx_fog", tap) == null && Lines(heard, "cx_fog.shd", "IGNORED") == 1,
                     "a quiet ask does not use up the line that says a copy is ignored");
    }

    /// <summary>The player's folders ahead of everything, and a copy resman serves from a folder.</summary>
    private static void Order(Checker check, ExtenderLog tap, List<string> heard)
    {
        var files = new FixtureFiles { ContentOn = true };
        files.Dev["cx_fogmix"] = Encoding.UTF8.GetBytes("// dev\n");
        files.Own["cx_fogmix"] = Encoding.UTF8.GetBytes("// own\n");
        files.Chain["cx_fogmix"] = Encoding.UTF8.GetBytes("// chain\n");
        files.Own["cx_fog"] = Encoding.UTF8.GetBytes("// own fog\n");
        files.Chain["cx_fog"] = Encoding.UTF8.GetBytes("// chain fog\n");
        files.Dev["cx_target"] = [];
        files.Chain["cx_target"] = Encoding.UTF8.GetBytes("// chain target\n");
        heard.Clear();
        check.Expect(files.Take("cx_fogmix", tap) == "// dev\n" && files.Take("cx_fog", tap) == "// own fog\n",
                     "development wins over override and content, override over content");
        check.Expect(Lines(heard, "cx_fogmix.shd is the player's own, taken from development") == 1
                     && Lines(heard, "cx_fog.shd is the player's own, taken from override") == 1, "each copy is named by its folder");
        check.Expect(files.Take("cx_target", tap) == null && files.ChainReads == 0,
                     $"an empty development file shadows a content copy, which is never fetched ({files.ChainReads} reads)");

        // Given a copy the folder read missed, which resman serves from a folder (a path the alias spells another way)
        // When CX asks for it with content shaders off
        // Then it is the player's own: taken, and named as development's
        var dirs = new FixtureFiles();
        dirs.Chain["cx_fog"] = Encoding.UTF8.GetBytes("// served from a folder\n");
        dirs.ChainDirs.Add("cx_fog");
        heard.Clear();
        check.Expect(dirs.Take("cx_fog", tap) == "// served from a folder\n" && Lines(heard, "cx_fog.shd", "taken from development") == 1
                     && Lines(heard, "IGNORED") == 0, "a copy resman serves from a folder is the player's own, never ignored as content");
    }

    /// <summary>The notice on screen when a program is lost with an override in it.</summary>
    private static void Notices(Checker check, ExtenderLog tap)
    {
        // Given his cx_fogmix and cx_fog, taken from his folders, and a server's cx_target, ignored
        // When two programs do not build with the overrides in them
        // Then he is told once, with his files and their folders, and nothing of the server's
        var shown = new List<string>();
        var his = new FixtureFiles();
        his.Dev["cx_fogmix"] = Encoding.UTF8.GetBytes("// dev\n");
        his.Own["cx_fog"] = Encoding.UTF8.GetBytes("// own\n");
        his.Chain["cx_target"] = Encoding.UTF8.GetBytes("// a server's\n");
        foreach (string r in new[] { "cx_fogmix", "cx_fog", "cx_target" }) his.Take(r, tap);
        TellLost(his.Said, "vk vfog light", shown.Add);
        TellLost(his.Said, "Lit", shown.Add);
        check.Expect(shown.Count == 1 && shown[0].Contains("'vk vfog light'", StringComparison.Ordinal)
                     && shown[0].Contains("cx_fog.shd in override, cx_fogmix.shd in development", StringComparison.Ordinal)
                     && !shown[0].Contains("cx_target", StringComparison.Ordinal),
                     $"a program lost with his files in use is told once, by their names and folders ({string.Join(" | ", shown)})");

        // Given a server's copy taken under the knob, and no file of his own
        // When a program does not build with it
        // Then nothing is shown to him: cx.log has it
        var server = new FixtureFiles { ContentOn = true };
        server.Chain["cx_fog"] = Encoding.UTF8.GetBytes("// a server's\n");
        server.Take("cx_fog", tap);
        shown.Clear();
        TellLost(server.Said, "Lit", shown.Add);
        check.Expect(shown.Count == 0, "a program lost with a server's copy alone shows him nothing");
    }

    /// <summary>The live folder read over a real folder pair.</summary>
    private static void Folders(Checker check, ExtenderLog tap, List<string> heard)
    {
        // the two folders are the engine's DEVELOPMENT and OVERRIDE aliases (nwn.ini may put them outside the user
        // directory, as it puts the logs; a relative one is the user directory's), else the user directory's own
        string aliased = Path.Combine("aliased", "development");
        string rooted = Path.GetFullPath(aliased);
        check.Expect(FolderFrom(rooted + Path.DirectorySeparatorChar, "user", Origin.Development) == rooted
                     && FolderFrom(aliased, "user", Origin.Development) == Path.Combine("user", aliased)
                     && FolderFrom(null, "user", Origin.Override) == Path.Combine("user", "override")
                     && FolderFrom("", "user", Origin.Development) == Path.Combine("user", "development")
                     && FolderFrom(null, null, Origin.Development) == null,
                     "the folders follow the DEVELOPMENT and OVERRIDE aliases (a relative one inside the user directory), else the user directory's own");

        // Given a development and an override folder on disk: a mixed-case name, an empty file, a name outside cx_*
        // When they are read as a session reads them
        // Then every cx_*.shd answers by its resref in any case, the empty one as present and empty, nothing else
        string root = Path.Combine(Path.GetTempPath(), $"cx-shaderresource-{Environment.ProcessId}-{Environment.TickCount64}");
        string devDir = Path.Combine(root, "development"), ownDir = Path.Combine(root, "override");
        try
        {
            Directory.CreateDirectory(devDir);
            Directory.CreateDirectory(ownDir);
            File.WriteAllText(Path.Combine(devDir, "CX_FogMix.shd"), "// dev fogmix\n");
            File.WriteAllBytes(Path.Combine(devDir, "cx_target.shd"), []);
            File.WriteAllText(Path.Combine(devDir, "fslit_nm.shd"), "// a content stage\n");
            File.WriteAllText(Path.Combine(ownDir, "cx_fog.shd"), "// own fog\n");
            File.WriteAllText(Path.Combine(ownDir, "cx_fogmix.shd"), "// own fogmix\n");
            var said = new List<string>();
            Dictionary<string, byte[]> d = ScanFolder(devDir, said, out bool missedDev), o = ScanFolder(ownDir, said, out bool missedOwn);
            check.Expect(d.Count == 2 && d.TryGetValue("cx_fogmix", out byte[]? fm) && fm.Length == 14 && d.TryGetValue("cx_target", out byte[]? e)
                         && e.Length == 0 && !d.ContainsKey("fslit_nm") && o.Count == 2 && said.Count == 0 && !missedDev && !missedOwn,
                         $"a folder read finds its cx_*.shd by resref in any case, an empty one kept, no other name ({d.Count} and {o.Count})");

            // and taken from as read: development, then override
            var fx = new FixtureFiles();
            foreach ((string r, byte[] b) in d) fx.Dev[r.ToLowerInvariant()] = b;
            foreach ((string r, byte[] b) in o) fx.Own[r.ToLowerInvariant()] = b;
            heard.Clear();
            check.Expect(fx.Take("cx_fogmix", tap) == "// dev fogmix\n" && fx.Take("cx_fog", tap) == "// own fog\n" && fx.Take("cx_target", tap) == null,
                         "over a real folder pair, development wins, then override");

            // Given a file another program holds open to itself (an editor that saves), and a folder that is not there
            // When the folder is read
            // Then the file is told apart from one that is missing, so the shaders are read again shortly; the folder is not
            string held = Path.Combine(ownDir, "cx_fogmix.shd");
            if (OperatingSystem.IsWindows())
                using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Dictionary<string, byte[]> locked = ScanFolder(ownDir, said, out bool missed);
                    check.Expect(missed && locked.Count == 1 && !locked.ContainsKey("cx_fogmix") && Lines(said, held, "could not be read") == 1,
                                 $"a file that would not open is told, named and left out ({missed}, {locked.Count} read)");
                }
            check.Expect(ScanFolder(Path.Combine(root, "none"), said, out bool gone).Count == 0 && !gone
                         && ScanFolder(null, said, out bool none).Count == 0 && !none, "a folder that is not there holds nothing, and nothing is told of it");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>A copy of the built-in, as written, with a byte order mark and CR line ends, or as <c>/alloy shaderdump</c>
    /// wrote it, is stock.</summary>
    private static void Stock(Checker check, ExtenderLog tap, List<string> heard)
    {
        // Given copies of the built-in resolve library in development: as written, with a BOM and CRLF line ends, as the dump
        // writes a library (its banner ahead), one byte off
        // When CX asks for it
        // Then the first three are no override (what keys on "stock", the fold's resolve among them, stays stock), said once;
        // the fourth is taken
        string lib = ShaderSource.Raw("cx_resolve_f.glsl") ?? "";
        check.Expect(lib.Length > 0, "the embedded cx_resolve_f has text");
        byte[] crlf = Encoding.UTF8.GetBytes(lib.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        byte[] bom = new byte[crlf.Length + 3];
        Encoding.UTF8.GetPreamble().CopyTo(bom, 0);
        crlf.CopyTo(bom, 3);
        foreach ((string what, byte[] bytes, bool stock) in new (string, byte[], bool)[]
                 {
                     ("as written", Encoding.UTF8.GetBytes(lib), true),
                     ("with a BOM and CRLF line ends", bom, true),
                     ("as /alloy shaderdump writes it", Encoding.UTF8.GetBytes(ShaderStages.LibBanner + lib), true),
                     ("one byte off", Encoding.UTF8.GetBytes(lib + " "), false),
                 })
        {
            var mine = new FixtureFiles();
            mine.Dev["cx_resolve_f"] = bytes;
            heard.Clear();
            bool taken = mine.Take("cx_resolve_f", tap) != null | mine.Take("cx_resolve_f", tap) != null;
            check.Expect(taken != stock, $"a development cx_resolve_f {what} is {(stock ? "no override" : "an override")}");
            check.Expect(Lines(heard, "cx_resolve_f.shd from development", "a copy of the built-in") == (stock ? 1 : 0),
                         $"...and it is {(stock ? "said once to be" : "not taken for")} a copy of the built-in ({what})");
        }

        // an unedited dump of a stage (its header ahead of its expanded text) is no override either
        (string stageRef, string header) = ShaderStages.All[0];
        var dumped = new FixtureFiles();
        dumped.Dev[stageRef] = Encoding.UTF8.GetBytes(header + ShaderStages.Source(stageRef));
        check.Expect(dumped.Take(stageRef, tap) == null, $"an unedited /alloy shaderdump of {stageRef} counts as no override");
    }
}
