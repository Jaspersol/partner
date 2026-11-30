using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Partner.Desktop.Input;

internal enum MediaMethod : byte { None, Shortcut, Smtc, Uia, Dom, Win32, PageShortcut, VirtualHid, ExternalHardware }

internal readonly record struct MethodKey(ulong A, ulong B, ulong C, ulong D)
{
    public static MethodKey? Create(string app, MediaAction action, string context)
    {
        if (app.Length is 0 or > 1024 || context.Length is 0 or > 512) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{app.Length}:{app}:{(int)action}:{context}"));
        return new(BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(0, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(24, 8)));
    }
}

// Each slot contains the complete record and its LRU metadata, with no references or separate index.
internal sealed class SuccessfulMethods : IDisposable
{
    internal const int EntryLimit = 256;
    internal const int ByteLimit = 256 * 1024;
    private const int RecordUpperBound = 128;
    private const int StorageOverheadUpperBound = 256;
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private Slot[] _slots = new Slot[Math.Min(EntryLimit, (ByteLimit - StorageOverheadUpperBound) / RecordUpperBound)];
    private long _sequence;

    private readonly record struct Slot(MethodKey Key, MediaMethod Method, DateTimeOffset Verified, long LastUse,
        DateTimeOffset LastAccess);

    internal (int Count, int Bytes) Usage
    {
        get
        {
            lock (_gate)
            {
                return (_slots.Count(slot => slot.Method != MediaMethod.None),
                    _slots.Length == 0 ? 0 : StorageOverheadUpperBound + _slots.Length * RecordUpperBound);
            }
        }
    }

    public MediaMethod Get(MethodKey key, DateTimeOffset now)
    {
        lock (_gate)
        {
            var index = Find(key, now);
            if (index < 0) return MediaMethod.None;
            var slot = _slots[index];
            _slots[index] = slot with { LastUse = ++_sequence, LastAccess = now };
            return slot.Method;
        }
    }

    public void Put(MethodKey key, MediaMethod method, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_slots.Length == 0 || method == MediaMethod.None) return;
            var index = Find(key, now);
            if (index < 0) index = Array.FindIndex(_slots, slot => slot.Method == MediaMethod.None);
            if (index < 0)
            {
                index = 0;
                for (var i = 1; i < _slots.Length; i++)
                    if (_slots[i].LastUse < _slots[index].LastUse) index = i;
            }
            _slots[index] = new Slot(key, method, now, ++_sequence, now);
        }
    }

    public void Remove(MethodKey key, MediaMethod method)
    {
        lock (_gate)
        {
            for (var i = 0; i < _slots.Length; i++)
                if (_slots[i].Key == key && _slots[i].Method == method) _slots[i] = default;
        }
    }

    private int Find(MethodKey key, DateTimeOffset now)
    {
        var found = -1;
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Method == MediaMethod.None) continue;
            if (now - slot.LastAccess >= IdleLimit) _slots[i] = default;
            else if (slot.Key == key) found = i;
        }
        return found;
    }

    public void Dispose()
    {
        lock (_gate) _slots = [];
    }
}
