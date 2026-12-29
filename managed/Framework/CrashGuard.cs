using System;
using System.IO;

namespace CX.Framework;

/// <summary>Keeps a crash from coming back at every launch: a small file beside <c>cx.cfg</c> exists while something risky is
/// under way, so a launch that finds it follows a game that died there, and the feature stays off until the player asks again.
/// Cold, a file touched twice per risk; a folder that refuses writes only costs the guard.</summary>
internal sealed class CrashGuard(string fileName)
{
    private ExtenderLog? _log;
    private string _path = "";
    private bool _inside;

    /// <summary>The last game to enter never left, and the player has not asked again since.</summary>
    public bool Tripped { get; private set; }

    /// <summary>Read what the last launch left, in <paramref name="folder"/> or beside <c>cx.cfg</c>.</summary>
    public void Attach(ExtenderLog log, string? folder = null)
    {
        _log = log;
        _path = folder == null ? EngineLink.ConfigPath(fileName) : Path.Combine(folder, fileName);
        _inside = false;
        Tripped = File.Exists(_path);
        if (Tripped) log.Always($"CrashGuard: {fileName} was left behind -- the last game ended inside what it guards, which stays off");
    }

    /// <summary>Something risky begins; <paramref name="what"/> goes in the file, for whoever reads it after a crash.</summary>
    public void Enter(string what)
    {
        if (_path.Length == 0 || _inside) return;
        try { File.WriteAllText(_path, $"{DateTime.Now:s} {what}\n"); _inside = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.Info($"CrashGuard: {fileName} cannot be written ({e.Message}); going on without it"); }
    }

    /// <summary>It ended well.</summary>
    public void Leave()
    {
        if (!_inside) return;
        _inside = false;
        Remove();
    }

    /// <summary>The player asked again after a trip.</summary>
    public void Forgive()
    {
        if (!Tripped) return;
        Tripped = false;
        Remove();
    }

    private void Remove()
    {
        try { File.Delete(_path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.Info($"CrashGuard: {fileName} cannot be removed ({e.Message})"); }
    }
}
