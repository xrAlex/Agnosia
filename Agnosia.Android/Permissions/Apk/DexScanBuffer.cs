namespace Agnosia.Android.Permissions.Apk;

/// <summary>One reusable array for the serial scanner. Large outliers never enter the idle pool.</summary>
internal sealed class DexScanBuffer : IDisposable
{
    private const int Capacity = 16 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Timer Trim = new(_ => ReleaseIdle());
    private static byte[]? _idle;
    private static long _expires;
    private byte[]? _bytes;
    private int _used;

    public byte[] Get(int length)
    {
        if (length > Capacity) return new byte[length];
        if (_bytes is null)
        {
            lock (Gate)
            {
                _bytes = _idle;
                _idle = null;
            }
            _bytes ??= GC.AllocateUninitializedArray<byte>(Capacity);
        }
        _used = Math.Max(_used, length);
        return _bytes;
    }

    public void Dispose()
    {
        if (_bytes is null) return;
        Array.Clear(_bytes, 0, _used);
        lock (Gate)
        {
            _idle = _bytes;
            _bytes = null;
            _expires = Environment.TickCount64 + 3000;
            Trim.Change(3000, Timeout.Infinite);
        }
    }

    private static void ReleaseIdle()
    {
        lock (Gate)
        {
            var remaining = _expires - Environment.TickCount64;
            if (remaining <= 0) _idle = null;
            else Trim.Change((int)remaining, Timeout.Infinite);
        }
    }
}
