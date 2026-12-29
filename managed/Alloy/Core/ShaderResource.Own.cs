using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using CX.Engine;
using CX.Framework;

namespace CX.Alloy;

/// <summary>Where CX takes its own <c>cx_*.shd</c> from: the player's development, then his override folder (nwn.ini names
/// both), read once a session off the frame (<see cref="StartFolders"/>), or any folder resman serves one from. A server's,
/// hak's or module's copy counts only under <c>alloy.contentshaders</c>, the silhouette look and the content pairs'
/// environment included. Rust keeps the answers until the next module or content edge.</summary>
internal static unsafe partial class ShaderResource
{
    /// <summary>The prefix of CX's own resrefs: only these are asked of the player's folders and held back from content.</summary>
    internal const string CxPrefix = "cx_";

    /// <summary>The one of CX's own names a plain region splices, so Rust asks for it as it asks for a stock file.</summary>
    private const string LitHooks = "cx_lit_hooks";

    /// <summary>Whose copy of a file it is: the player's, by the folder it lies in, or a hak's, NWSync's or the module's.</summary>
    internal enum Origin { None, Development, Override, Content }

    /// <summary>What an override is read from: the player's folders (an empty array: a file there, empty), the resource chain's
    /// bytes, where the chain's copy lives and its size without reading it (<see cref="Origin.None"/>: no copy), and the gate
    /// for content copies. The live ones read the folder scan, resman and cx.cfg; a self-check's its own.</summary>
    internal sealed record Sources(Func<string, Origin, ExtenderLog?, byte[]?> Folder, Func<string, ExtenderLog?, byte[]?> Chain,
                                   Func<string, (Origin Where, int Size)> Locate, Func<bool> ContentOn);

    private static readonly Sources Live = new(FolderFile, static (r, log) => Blob(r, ResTypeShd, log), LiveLocate,
                                               static () => Renderer.ContentShaders.Boot);

    /// <summary>What has been said once a session, by resref: the content copies ignored and the copies of the built-in met. And
    /// the copies of the player's own in use, by the folder each is from, for the one time a program is lost with an override.</summary>
    internal sealed class Told
    {
        internal readonly ConcurrentDictionary<string, byte> Ignored = new(StringComparer.Ordinal), Same = new(StringComparer.Ordinal);
        internal readonly ConcurrentDictionary<string, Origin> Own = new(StringComparer.Ordinal);
        internal bool Lost;
    }

    private static readonly Told _told = new();

    /// <summary>The bytes CX takes for <paramref name="resref"/>.shd, from the live sources.</summary>
    private static byte[]? Served(string resref, ExtenderLog? log) => Served(Live, _told, resref, log);

    /// <summary><paramref name="resref"/>'s bytes: the development folder's, then the override folder's (an empty file there
    /// shadows what lies below), then resman's copy: the player's own when it lives in a folder, else content, which counts
    /// only under its gate and is said once and never read without it. Null for none and for a copy of the built-in.</summary>
    internal static byte[]? Served(Sources src, Told told, string resref, ExtenderLog? log)
    {
        // a name that is not CX's own reads the resource chain as ever
        if (!resref.StartsWith(CxPrefix, StringComparison.Ordinal)) return src.Chain(resref, log);
        Origin from = Origin.Development;
        byte[]? b = src.Folder(resref, from, log) ?? src.Folder(resref, from = Origin.Override, log);
        if (b == null)
        {
            (from, int size) = src.Locate(resref);
            if (from == Origin.None) return null;
            if (from == Origin.Content && !src.ContentOn())
            {
                if (log != null && told.Ignored.TryAdd(resref, 0))
                    log.Always($"shader override: {resref}.shd from {Where(from)} ({size} bytes) IGNORED -- CX takes its own shaders only "
                             + "from the player's development and override folders (alloy.contentshaders=1 in cx.cfg takes content copies too)");
                return null;
            }
            b = src.Chain(resref, log);
        }
        if (b is not { Length: > 0 }) return null;
        if (IsBuiltIn(resref, b))
        {
            if (log != null && told.Same.TryAdd(resref, 0))
                log.Info($"shader override: {resref}.shd from {Where(from)} ({b.Length} bytes) is a copy of the built-in -- it counts as no override");
            return null;
        }
        if (from != Origin.Content) told.Own[resref] = from;
        log?.Info($"shader override: {resref}.shd is {(from == Origin.Content ? "content's" : "the player's own")}, taken from {Where(from)}");
        return b;
    }

    /// <summary>A program did not build with an override in it, so it runs the shipped one: Rust has said which and why in cx.log.
    /// The player is told on screen too, once until his folders are read again, while copies of his own are in use. The game's
    /// thread.</summary>
    internal static void TellLost(string program)
    {
        // a self-check that stands in for the loose files loses programs on purpose
        if (FreshLooseOverride == null) TellLost(_told, program, static text => Notice.Show(RustHost.BridgeLog, text));
    }

    internal static void TellLost(Told told, string program, Action<string> show)
    {
        if (told.Lost || told.Own.IsEmpty) return;
        told.Lost = true;
        var own = new List<string>();
        foreach ((string r, Origin from) in told.Own) own.Add($"{r}.shd in {Where(from)}");
        own.Sort(StringComparer.Ordinal);
        show($"CX could not build its shader '{program}' with the changed files it found, so it uses its own there. Yours: "
             + $"{string.Join(", ", own)}. cx.log says why.");
    }

    /// <summary>The lit hooks, taken as an override is. With none to take, the answer says the disk had the last word: the region
    /// then compiles its stub, and the engine is not asked for a copy that was held back.</summary>
    private static uint ReadHooks(ExtenderLog? log, out byte[]? bytes)
    {
        bytes = Served(LitHooks, log);
        return bytes == null ? RustHost.ShdSaysOnDisk : 0;
    }

    /// <summary>Whether resman holds <paramref name="resref"/>.shd, its size, and where its copy lives: in a folder it is the
    /// player's own, whatever the folder scan missed (a path its alias spells another way, a folder it does not name); in a
    /// hak, the module or NWSync it is content. No data is read. Main thread, cold.</summary>
    private static (Origin Where, int Size) LiveLocate(string resref)
    {
        if (_resManSym == IntPtr.Zero || EngineFn.ResManExists == null || resref.Length > ResRefBytes) return (Origin.None, -1);
        IntPtr resMan = *(IntPtr*)_resManSym;
        if (resMan == IntPtr.Zero) return (Origin.None, -1);
        ResRef name = ResRef.Of(resref);
        uint size = 0;
        if (EngineFn.ResManExists(resMan, &name, ResTypeShd, &size) == 0) return (Origin.None, -1);
        return (KeyTableOrigin(&name), (int)size);
    }

    /// <summary>The origin the key table resman answers <paramref name="name"/> from says: a folder (a loose key table)
    /// is the player's, the override folder by its alias and any other the development folder; anything else, or a lookup
    /// that cannot be made, is content.</summary>
    private static Origin KeyTableOrigin(ResRef* name)
    {
        if (!ResLocate.Attach(out _) || !ResLocate.Find(name, ResTypeShd, out IntPtr table, out IntPtr entry)) return Origin.Content;
        if ((byte)new CKeyTableEntry(entry).ResId[0] != TexLoadRead.KindLoose) return Origin.Content;
        byte* alias = (byte*)new CExoKeyTable(table).Name;
        int n = 0;
        while (alias != null && n < 64 && alias[n] != 0) n++;
        string a = alias == null ? "" : Encoding.UTF8.GetString(alias, n);
        return a.StartsWith("OVERRIDE", StringComparison.OrdinalIgnoreCase) ? Origin.Override : Origin.Development;
    }

    /// <summary>The player's two folders, settled once from the engine's aliases and listed once, off the frame thread:
    /// every <c>cx_*.shd</c> in each, by name in any case, its bytes. A session's.</summary>
    private sealed class FolderScan
    {
        /// <summary>The thread reading them, started once.</summary>
        internal Thread? Reader;
        /// <summary>What it read, published whole when it is done; null until then.</summary>
        internal volatile FolderFiles? Files;
        internal bool Told, Slow;
        /// <summary>Bumped by each read again (<see cref="Reread"/>): a read it overtook publishes nothing.</summary>
        internal int Gen;
    }

    /// <summary>Both folders' <c>cx_*.shd</c> by resref, what reading them had to say, and whether a file would not open.</summary>
    private sealed record FolderFiles(Dictionary<string, byte[]> Dev, Dictionary<string, byte[]> Own, List<string> Said, bool Unread);

    /// <summary>How long the first build waits for the folders' read before it goes on without the player's own copies.</summary>
    private const int FolderWaitMs = 10_000;

    private static readonly FolderScan _folders = new();

    /// <summary>The folders' read is still to come or under way: an answer given now is not one to keep.</summary>
    private static bool FoldersPending => _folders.Files == null;

    /// <summary>Settle the player's development and override folders from the engine's DEVELOPMENT and OVERRIDE aliases
    /// (nwn.ini's <c>[Alias]</c> may put them outside the user directory, as it puts the logs), else the user directory's
    /// own, and read their <c>cx_*.shd</c> files on a thread of their own. MAIN THREAD: from AlloyDevice ahead of the device,
    /// or the first ask if that came first. False while the engine names neither folder yet; true once the read started.</summary>
    internal static bool StartFolders(ExtenderLog? log)
    {
        FolderScan f = _folders;
        lock (f)
        {
            if (f.Reader != null) return true;
            string? dev = Native.AliasPath("DEVELOPMENT"), own = Native.AliasPath("OVERRIDE");
            // the aliases answer once the engine has read nwn.ini (ask again then); a build CX cannot ask them on takes the
            // user directory's folders, and a host with neither has none
            if (dev == null && own == null && EngineFn.AliasGetPath != null) return false;
            string? user = Native.UserDirectory();
            string? a = FolderFrom(dev, user, Origin.Development), b = FolderFrom(own, user, Origin.Override);
            int gen = f.Gen;
            f.Reader = new Thread(() =>
            {
                var said = new List<string>();
                FolderFiles read;
                try
                {
                    Dictionary<string, byte[]> d = ScanFolder(a, said, out bool missedDev), o = ScanFolder(b, said, out bool missedOwn);
                    read = new FolderFiles(d, o, said, missedDev || missedOwn);
                }
                catch (Exception e)
                {
                    said.Add($"shader override: the player's folders could not be read -- {e.Message}; no own copy is taken from them");
                    var none = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    read = new FolderFiles(none, none, said, Unread: true);
                }
                lock (f) if (f.Gen == gen) f.Files = read;
            }) { IsBackground = true, Name = "cx-shader-folders" };
            f.Reader.Start();
            log?.Info($"shader override: the player's folders are {a ?? "(none)"} and {b ?? "(none)"} -- their cx_*.shd files are "
                    + "read once, on a thread of their own");
            return true;
        }
    }

    /// <summary>A hot reload: the player's folders are read again, off the frame as at the start, so the programs it rebuilds
    /// take his edited files; a read still running is overtaken. Nothing when they were never read.</summary>
    private static void Reread()
    {
        FolderScan f = _folders;
        lock (f)
        {
            if (f.Reader == null) return;
            f.Gen++;
            f.Reader = null;
            f.Files = null;
            f.Told = f.Slow = false;
            _told.Own.Clear();
            _told.Lost = false;
        }
    }

    /// <summary>The folder <paramref name="alias"/> names (its trailing separator trimmed; a relative one inside the user
    /// directory), else <paramref name="user"/>'s own development or override folder, else null.</summary>
    internal static string? FolderFrom(string? alias, string? user, Origin which)
    {
        if (!string.IsNullOrEmpty(alias))
        {
            string a = Path.TrimEndingDirectorySeparator(alias);
            return Path.IsPathRooted(a) || user == null ? a : Path.Combine(user, a);
        }
        return user == null ? null : Path.Combine(user, which == Origin.Development ? "development" : "override");
    }

    /// <summary>Every <c>cx_*.shd</c> in <paramref name="dir"/>, by its resref in any case, its bytes as written: an empty file
    /// is kept, so it shadows what lies below it. One that would not open is named in <paramref name="said"/>, left out and
    /// tells <paramref name="unread"/>. Off the frame thread.</summary>
    internal static Dictionary<string, byte[]> ScanFolder(string? dir, List<string> said, out bool unread)
    {
        unread = false;
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return map;
        try
        {
            foreach (string path in Directory.EnumerateFiles(dir, "*.shd"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (name.Length > ResRefBytes || !name.StartsWith(CxPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    byte[] b = new byte[fs.Length];
                    fs.ReadExactly(b);
                    map[name] = b;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    unread = true;
                    said.Add($"shader override: {path} could not be read -- {e.Message}; the game is asked for it instead, and the folder is read again when the shaders reload");
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unread = true;
            said.Add($"shader override: {dir} could not be listed -- {e.Message}; nothing in it is taken");
        }
        return map;
    }

    /// <summary>The player's <paramref name="folder"/>'s <paramref name="resref"/>.shd from the session's scan (an empty
    /// array: the file is there and empty); null when there is none, or the engine has named neither folder yet. Waits for
    /// the scan when it is still running (it starts ahead of the device, so the first build seldom finds it so).</summary>
    private static byte[]? FolderFile(string resref, Origin folder, ExtenderLog? log)
    {
        if (!StartFolders(log)) return null;
        FolderScan f = _folders;
        FolderFiles? got = f.Files;
        for (long until = Environment.TickCount64 + FolderWaitMs; got == null && !f.Slow && Environment.TickCount64 < until;)
        {
            BlockingWait.Sleep(1, "startup only: the player's shader folders, read on their own thread from before the device, "
                                + "are awaited once by the first build that asks while a few small files are still being read");
            got = f.Files;
        }
        if (got == null)
        {
            if (!f.Slow) log?.Always("shader override: the player's folders are still being read after 10 s -- no own copy is taken until they are");
            f.Slow = true;
            return null;
        }
        if (!f.Told)
        {
            f.Told = true;
            foreach (string l in got.Said) log?.Always(l);
            // a file that would not open this moment is not one that is missing: a client with the Workshop on reloads the shaders shortly
            if (got.Unread) Volatile.Write(ref _fresh.TransientRetryNeeded, 1);
        }
        return (folder == Origin.Development ? got.Dev : got.Own).TryGetValue(resref, out byte[]? b) ? b : null;
    }

    /// <summary>Is <paramref name="bytes"/> the embedded <paramref name="resref"/> itself, a byte order mark and CR line ends
    /// aside, or an unedited <c>/alloy shaderdump</c> of it (a library's banner ahead of its own text, a stage's header ahead of
    /// its expanded text)? Such a copy is no override, so whatever keys on "stock" (the fold's resolve among them) stays stock.</summary>
    private static bool IsBuiltIn(string resref, byte[] bytes)
    {
        static string Lf(string s) => s.Replace("\r\n", "\n");
        if (ShaderSource.Raw(resref + ".glsl") is not { } raw) return false;
        string own = Lf(raw), t = Lf(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        if (string.Equals(own, t, StringComparison.Ordinal)) return true;
        foreach ((string r, string header) in ShaderStages.All)
            if (r == resref) return string.Equals(Lf(header) + Lf(ShaderStages.Source(r)), t, StringComparison.Ordinal);
        return string.Equals(Lf(ShaderStages.LibBanner) + own, t, StringComparison.Ordinal);
    }

    /// <summary><paramref name="from"/> as cx.log names it.</summary>
    private static string Where(Origin from) => from switch
    {
        Origin.Development => "development",
        Origin.Override => "override",
        _ => "a hak, NWSync or the module",
    };
}
