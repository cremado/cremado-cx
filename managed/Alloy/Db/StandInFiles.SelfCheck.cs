using System;
using System.Collections.Generic;
using System.Text;

namespace CX.Alloy.Db;

/// <summary>A self-check's resource tables: files by name and restype, answering every read while it lives, with
/// the material feed reading through them as it reads the engine's. Dispose puts back the session's readers.</summary>
internal sealed class StandInFiles : IDisposable
{
    /// <summary>The <c>.mtr</c> and <c>.txi</c> restypes, as <see cref="MtrFeed"/> and <c>TexSeam</c> ask for them.</summary>
    internal const ushort Mtr = 2072, Txi = 2022;   // not-an-offset: resource type ids

    private readonly Dictionary<(string, ushort), byte[]> _files = new();
    private readonly Func<string, byte[]?>? _bytes = MtrDef.Bytes;
    private readonly Func<string, bool>? _answered = MtrDef.Answered;
    private readonly Func<string, bool>? _reread = MtrDef.Reread;
    private readonly Action<string>? _warm = MtrDef.Warm;
    private readonly HashSet<(string, ushort)> _locked = new();
    private readonly Dictionary<(string, ushort), int> _reads = new();
    private readonly TexRegistry.StandInRead? _read = TexRegistry.ResourceStandIn;
    private readonly bool _feed;
    /// <summary>Files the engine holds resident (the container read refuses them, the engine's own read answers),
    /// how often that read answered each, and the engine read this stand-in replaced.</summary>
    private readonly HashSet<(string, ushort)> _resident = new();
    private readonly Dictionary<string, int> _engineReads = new();
    private readonly Func<string, byte[]?>? _engine;

    internal StandInFiles()
    {
        MtrDef.Forget();
        TexRegistry.ResourceStandIn = Read;
        _feed = MtrFeed.ArmForCheck(true);
        _engine = MtrFeed.EngineReadForCheck(EngineRead);
    }

    /// <summary>Put file <paramref name="name"/> of <paramref name="type"/> in the tables, replacing any.</summary>
    internal void Put(string name, ushort type, string text) => _files[(name.ToLowerInvariant(), type)] = Encoding.ASCII.GetBytes(text);

    /// <summary>Take file <paramref name="name"/> of <paramref name="type"/> out of the tables.</summary>
    internal void Remove(string name, ushort type) => _files.Remove((name.ToLowerInvariant(), type));

    /// <summary>Make file <paramref name="name"/> of <paramref name="type"/> exist but fail to read, or read again.</summary>
    internal void Lock(string name, ushort type, bool locked)
    {
        if (locked) _locked.Add((name.ToLowerInvariant(), type));
        else _locked.Remove((name.ToLowerInvariant(), type));
    }

    /// <summary>Make file <paramref name="name"/> of <paramref name="type"/> one the engine holds resident, or not: the container
    /// read refuses it as the engine's tables do such a file, and only the engine's own read of a material answers it.</summary>
    internal void Resident(string name, ushort type, bool resident)
    {
        if (resident) _resident.Add((name.ToLowerInvariant(), type));
        else _resident.Remove((name.ToLowerInvariant(), type));
    }

    /// <summary>How many times the engine's own read answered material <paramref name="name"/>.</summary>
    internal int EngineReads(string name) => _engineReads.TryGetValue(name.ToLowerInvariant(), out int n) ? n : 0;

    /// <summary>How many times file <paramref name="name"/> of <paramref name="type"/> has been asked for, readable or not.</summary>
    internal int Reads(string name, ushort type) => _reads.TryGetValue((name.ToLowerInvariant(), type), out int n) ? n : 0;

    private byte[]? Read(string name, ushort type, out string? why)
    {
        var key = (name.ToLowerInvariant(), type);
        _reads[key] = Reads(name, type) + 1;
        why = _locked.Contains(key) ? "the self-check holds it locked" : _resident.Contains(key) ? "the engine holds it resident" : null;
        return why == null && _files.TryGetValue(key, out byte[]? b) ? b : null;
    }

    /// <summary>The engine's own read of a material: a resident file answers, nothing else does (a locked one stays unread).</summary>
    private byte[]? EngineRead(string name)
    {
        var key = (name.ToLowerInvariant(), Mtr);
        if (!_resident.Contains(key) || _locked.Contains(key) || !_files.TryGetValue(key, out byte[]? b)) return null;
        _engineReads[key.Item1] = EngineReads(name) + 1;
        return b;
    }

    public void Dispose()
    {
        MtrFeed.EngineReadForCheck(_engine);
        MtrFeed.ArmForCheck(_feed);
        MtrDef.Bytes = _bytes;
        MtrDef.Answered = _answered;
        MtrDef.Reread = _reread;
        MtrDef.Warm = _warm;
        TexRegistry.ResourceStandIn = _read;
        MtrDef.Forget();
    }
}
